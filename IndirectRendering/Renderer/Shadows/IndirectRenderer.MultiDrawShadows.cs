using System.Collections.Generic;
using IndirectRendering.Extensions;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace IndirectRendering;

// The shadow passes' native multi-draws. Every view has a row of multi-draw
// arguments, laid out like the indirect arguments: draw
// v * multiDrawCasters.BatchCount + s is slot s of the caster batches in view
// v, and each caster group draws its slots. PrepareMultiDrawArguments fills a
// view's row from its cull: for the cascades in their shadow pass, for the
// local shadow lights right after the view cull.
public sealed partial class IndirectRenderer
{
	private static readonly int MultiDrawBatchesId = Shader.PropertyToID("_MultiDrawBatches");
	private static readonly int MultiDrawArgumentsId = Shader.PropertyToID("_MultiDrawArguments");
	private static readonly int MultiDrawCountsId = Shader.PropertyToID("_MultiDrawCounts");
	private static readonly int MultiDrawBatchCountId = Shader.PropertyToID("_MultiDrawBatchCount");
	private static readonly int MultiDrawGroupCountId = Shader.PropertyToID("_MultiDrawGroupCount");
	private static readonly int MultiDrawFirstViewId = Shader.PropertyToID("_MultiDrawFirstView");
	private static readonly int CasterVerticesId = Shader.PropertyToID("_VPOCasterVertices");
	private static readonly int CasterTexcoordsId = Shader.PropertyToID("_VPOCasterTexcoords");
	private static readonly int CasterBatchParametersId = Shader.PropertyToID("_VPOCasterBatchParameters");

	// What one recorded view's multi-draws need: the plugin parameters and
	// material properties of its draws.
	private sealed class MultiDrawPass
	{
		internal readonly MultiDraw.ParamsBlock Params = new();
		internal readonly MaterialPropertyBlock Properties = new();
		// Per caster group: last frame's count from UpdateMultiDrawMaxCounts.
		internal int[] PreviousCountByGroup = [];
	}

	private readonly MultiDrawCasterSet multiDrawCasters;
	private bool multiDrawOverflowLogged;
	private readonly MultiDrawPass[] cascadeMultiDrawPasses = CreateMultiDrawPasses(MaxDirectionalCascades);

	private GraphicsBuffer multiDrawArgumentsBuffer;
	private GraphicsBuffer multiDrawCountsBuffer;
	// What the buffers were made for: a different caster batch buffer means
	// new groups and slots.
	private GraphicsBuffer multiDrawBuffersCasterBatches;
	private int multiDrawBuffersViewCapacity;
	// The parameters of Vulkan's barriers between PrepareMultiDrawArguments'
	// writes and the multi-draws' reads of the arguments and counts.
	private readonly MultiDraw.ParamsBlock multiDrawPrepareParams = new();
	private int[] multiDrawCountByGroupScratch = [];

	private static MultiDrawPass[] CreateMultiDrawPasses(int count)
	{
		var passes = new MultiDrawPass[count];
		for (var index = 0; index < count; index += 1)
		{
			passes[index] = new MultiDrawPass();
		}

		return passes;
	}

	// Whether this frame's shadows draw their multi-draw batches through native
	// multi-draw; the batch cull and the shadow recordings follow it.
	private bool multiDrawActive;

	private void SetMultiDrawActive(bool active)
	{
		if (multiDrawActive == active) { return; }

		multiDrawActive = active;
		InvalidateShadowRecordings();
	}

	/// <returns>Whether this frame's shadows draw their multi-draw batches through native multi-draw.</returns>
	private bool TryPrepareMultiDrawCasters()
	{
		if (!MultiDraw.Supported || !multiDrawCasters.HasResolver) { return false; }

		Profiler.BeginSample("MultiDrawCasterPreparation");
		var firstAdded = multiDrawCasters.Scan(runtimeBatches);
		if (firstAdded >= 0)
		{
			MarkBatchCullFlagsDirty(firstAdded);
		}

		// The recordings hold the index buffer and each group's draw range.
		if (multiDrawCasters.TryUpload())
		{
			InvalidateShadowRecordings();
		}

		// The plugin's identity buffer holds the instances' visible indices.
		var batchCount = multiDrawCasters.BatchCount;
		var usable = batchCount != 0 && visibleStride <= MultiDraw.MaxInstanceCount;
		if (!usable && batchCount != 0 && !multiDrawOverflowLogged)
		{
			multiDrawOverflowLogged = true;
			Debug.LogWarning(
				$"IndirectRendering: {visibleStride} visible instances per view exceed native multi-draw's " +
				$"{MultiDraw.MaxInstanceCount}; shadows draw each batch instead.");
		}

		Profiler.EndSample();
		return usable;
	}

	private void EnsureMultiDrawBuffers()
	{
		if (!multiDrawActive) { return; }

		if (multiDrawBuffersCasterBatches == multiDrawCasters.BatchBuffer &&
		    multiDrawBuffersViewCapacity == allocatedViewCapacity)
		{
			return;
		}

		ReleaseMultiDrawBuffers();
		multiDrawBuffersCasterBatches = multiDrawCasters.BatchBuffer;
		multiDrawBuffersViewCapacity = allocatedViewCapacity;
		var groupCount = multiDrawCasters.Groups.Count;
		multiDrawArgumentsBuffer = new GraphicsBuffer(
			GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments,
			allocatedViewCapacity * multiDrawCasters.BatchCount * IndirectArgumentWordCount,
			sizeof(uint));
		multiDrawCountsBuffer = new GraphicsBuffer(
			GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments,
			allocatedViewCapacity * groupCount,
			sizeof(uint));
		multiDrawPrepareParams.EnsureCapacity(2);
		multiDrawPrepareParams.WritePrepare(0, multiDrawArgumentsBuffer);
		multiDrawPrepareParams.WritePrepare(1, multiDrawCountsBuffer);

		// The recordings hold the buffers. Lights out of view keep theirs
		// attached, so they come off too; the ones in view attach and record
		// again this frame.
		foreach (var buffer in localShadowBuffers)
		{
			DetachLocalShadowBuffer(buffer);
		}

		InvalidateShadowRecordings();
	}

	// Prepares the local shadow lights' rows
	private void PrepareLocalMultiDraws()
	{
		if (!multiDrawActive || localShadowRows.End == 0) { return; }

		Profiler.BeginSample("LocalMultiDrawPrepare");
		var computeShader = shaders.FrustumCullShader;
		var kernel = shaders.PrepareMultiDrawArgumentsKernel;
		computeShader.SetBuffer(kernel, MultiDrawBatchesId, multiDrawCasters.BatchBuffer);
		computeShader.SetBuffer(kernel, MultiDrawArgumentsId, multiDrawArgumentsBuffer);
		computeShader.SetBuffer(kernel, MultiDrawCountsId, multiDrawCountsBuffer);
		computeShader.SetBuffer(kernel, IndirectArgumentsId, indirectArgumentsBuffer);
		computeShader.SetBuffer(kernel, BatchDataId, batchDataBuffer);
		computeShader.SetInt(MultiDrawBatchCountId, multiDrawCasters.BatchCount);
		computeShader.SetInt(MultiDrawGroupCountId, multiDrawCasters.Groups.Count);
		computeShader.SetInt(MultiDrawFirstViewId, FixedViewCount);
		computeShader.SetInt(BatchCountId, runtimeBatches.Count);
		computeShader.Dispatch(kernel, localShadowRows.End, 1, 1);
		Profiler.EndSample();
	}

	// Records the dispatch that prepares the cascades' rows, then the barriers
	// before their multi-draws. It runs outside a render pass, so a shadow map
	// pass splits where it is recorded.
	private void RecordCascadeMultiDrawPrepare(CommandBuffer commandBuffer)
	{
		var computeShader = shaders.FrustumCullShader;
		var kernel = shaders.PrepareMultiDrawArgumentsKernel;
		commandBuffer.BeginSample("VPO Prepare Multi-Draw Arguments");
		commandBuffer.SetComputeBufferParam(computeShader, kernel, MultiDrawBatchesId, multiDrawCasters.BatchBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, MultiDrawArgumentsId, multiDrawArgumentsBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, MultiDrawCountsId, multiDrawCountsBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, IndirectArgumentsId, indirectArgumentsBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, BatchDataId, batchDataBuffer);
		// These are fixed for a recording; a caster set, batch count or cascade
		// count change re-records.
		commandBuffer.SetComputeIntParam(computeShader, MultiDrawBatchCountId, multiDrawCasters.BatchCount);
		commandBuffer.SetComputeIntParam(computeShader, MultiDrawGroupCountId, multiDrawCasters.Groups.Count);
		commandBuffer.SetComputeIntParam(computeShader, MultiDrawFirstViewId, 1);
		commandBuffer.SetComputeIntParam(computeShader, BatchCountId, runtimeBatches.Count);
		commandBuffer.DispatchCompute(computeShader, kernel, shadowCascadeCount, 1, 1);
		RecordMultiDrawBarriers(commandBuffer);
		commandBuffer.EndSample("VPO Prepare Multi-Draw Arguments");
	}

	// Makes PrepareMultiDrawArguments' writes to the arguments and counts
	// visible to the multi-draws. Only Vulkan records a barrier; D3D does
	// nothing. A local light's buffer records it outside its render passes,
	// instead of a buffer executed after the prepare dispatch, because
	// executing a buffer makes Unity complete its particle updates early.
	private void RecordMultiDrawBarriers(CommandBuffer commandBuffer)
	{
		MultiDraw.RecordPrepare(commandBuffer, multiDrawPrepareParams.ParamsAt(0));
		MultiDraw.RecordPrepare(commandBuffer, multiDrawPrepareParams.ParamsAt(1));
	}

	// Records the view's multi-draws: one per caster group in drawKeys (as
	// ~group), in draw order, over the group's draws in the view's row, as
	// many as PrepareMultiDrawArguments counted. lightOrigin is a point light
	// face's _VPOShadowLightOrigin, or zero.
	private void RecordMultiDraws(
		CommandBuffer commandBuffer,
		MultiDrawPass pass,
		int viewIndex,
		List<int> drawKeys,
		Vector4 lightOrigin)
	{
		var groups = multiDrawCasters.Groups;
		var geometry = multiDrawCasters.GeometryBuffer;
		var properties = pass.Properties;
		BindMultiDrawProperties(properties);
		// SetInt stores a float, which loses view bases past 2^24.
		properties.SetInteger(VisibleViewBaseId, viewIndex * visibleStride);
		properties.SetVector(ShadowLightOriginId, lightOrigin);
		pass.Params.EnsureCapacity(Mathf.Max(1, groups.Count));
		var rowStart = viewIndex * multiDrawCasters.BatchCount;
		foreach (var groupIndex in multiDrawCasters.DrawOrder)
		{
			if (drawKeys.BinarySearch(~groupIndex) < 0) { continue; }

			var group = groups[groupIndex];
			var parameters = pass.Params.WriteCounted(
				groupIndex,
				multiDrawArgumentsBuffer,
				rowStart + group.FirstBatch,
				group.Batches.Count,
				geometry.IndexBuffer,
				multiDrawCountsBuffer,
				(viewIndex * groups.Count + groupIndex) * sizeof(uint));
			MultiDraw.Record(commandBuffer, parameters, geometry.IndexBuffer, group.Material, 0, properties);
		}
	}

	// Limits the cascades' multi-draws to the directional row's counts; see
	// UpdateMultiDrawMaxCounts. Call after the cascades are recorded.
	private void UpdateCascadeMultiDrawCounts()
	{
		var countByGroup = GetMultiDrawCountScratch();
		FillRowGroupCounts(DirectionalShadowCullRow, countByGroup);
		for (var cascadeIndex = 0; cascadeIndex < shadowCascadeCount; cascadeIndex += 1)
		{
			UpdateMultiDrawMaxCounts(cascadeMultiDrawPasses[cascadeIndex], countByGroup);
		}
	}

	// Limits a local shadow light's multi-draws to its rows' counts; see
	// UpdateMultiDrawMaxCounts. Call after the light is recorded.
	private void UpdateLocalMultiDrawCounts(LocalShadowBuffer buffer)
	{
		var countByGroup = GetMultiDrawCountScratch();
		for (var face = 0; face < buffer.ViewCount; face += 1)
		{
			FillRowGroupCounts(buffer.FirstRow + face, countByGroup);
			UpdateMultiDrawMaxCounts(buffer.Views[face].MultiDraw, countByGroup);
		}
	}

	// Limits each group's multi-draw to as many draws as the batch cull found
	// batches of it. PrepareMultiDrawArguments packs a group's draws with
	// instances first, and D3D11, or Vulkan without drawIndirectCount, draws
	// every draw up to this limit whatever the GPU count says. The GPU cull only
	// narrows the batch cull's padded views and LOD ranges. The render thread
	// may still be drawing last frame, so the limit also covers last frame's
	// count.
	private void UpdateMultiDrawMaxCounts(MultiDrawPass pass, int[] countByGroup)
	{
		var groups = multiDrawCasters.Groups;
		if (pass.PreviousCountByGroup.Length != groups.Count)
		{
			pass.PreviousCountByGroup = new int[groups.Count];
			for (var group = 0; group < groups.Count; group += 1)
			{
				pass.PreviousCountByGroup[group] = groups[group].Batches.Count;
			}
		}

		for (var group = 0; group < groups.Count; group += 1)
		{
			var count = countByGroup[group];
			var maxDrawCount = Mathf.Min(groups[group].Batches.Count, Mathf.Max(count, pass.PreviousCountByGroup[group]));
			pass.PreviousCountByGroup[group] = count;
			pass.Params.SetMaxDrawCount(group, maxDrawCount);
		}
	}

	private int[] GetMultiDrawCountScratch()
	{
		var groupCount = multiDrawCasters.Groups.Count;
		if (multiDrawCountByGroupScratch.Length != groupCount)
		{
			multiDrawCountByGroupScratch = new int[groupCount];
		}

		return multiDrawCountByGroupScratch;
	}

	private void BindMultiDrawProperties(MaterialPropertyBlock properties)
	{
		var geometry = multiDrawCasters.GeometryBuffer;
		properties.SetBuffer(CasterVerticesId, geometry.VertexBuffer);
		properties.SetBuffer(CasterTexcoordsId, geometry.TexcoordBuffer);
		properties.SetBuffer(CasterBatchParametersId, multiDrawCasters.BatchParameterBuffer);
		properties.SetBuffer(InstanceDataId, gpuInstances.Buffer);
		properties.SetBuffer(InstanceOverridesId, overrideStore.Buffer);
		properties.SetBuffer(VisibleInstanceIndicesId, visibleInstanceIndicesBuffer);
	}

	private static void ReleaseMultiDrawPass(MultiDrawPass pass)
	{
		pass.Params.Dispose();
		pass.PreviousCountByGroup = [];
	}

	private void ReleaseMultiDrawBuffers()
	{
		GraphicsBufferX.Release(ref multiDrawArgumentsBuffer);
		GraphicsBufferX.Release(ref multiDrawCountsBuffer);
		multiDrawBuffersCasterBatches = null;
		multiDrawBuffersViewCapacity = 0;
	}

	private void ReleaseMultiDrawShadows()
	{
		multiDrawCasters.Release();
		ReleaseMultiDrawBuffers();
		multiDrawPrepareParams.Dispose();
		foreach (var pass in cascadeMultiDrawPasses)
		{
			ReleaseMultiDrawPass(pass);
		}
	}
}