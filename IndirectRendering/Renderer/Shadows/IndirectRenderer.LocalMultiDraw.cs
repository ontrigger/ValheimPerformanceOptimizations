using IndirectRendering.Extensions;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace IndirectRendering;

// The local shadow lights' multi-draws, prepared on the GPU.
// Recordings change only with the layout: when the rows or a
// group's capacity grow, or the caster set changes.
public sealed partial class IndirectRenderer
{
	private static readonly int MultiDrawSlotByBatchId = Shader.PropertyToID("_MultiDrawSlotByBatch");
	private static readonly int MultiDrawMappedBatchCountId = Shader.PropertyToID("_MultiDrawMappedBatchCount");
	private static readonly int LocalMultiDrawGroupsId = Shader.PropertyToID("_LocalMultiDrawGroups");
	private static readonly int LocalMultiDrawGroupCountId = Shader.PropertyToID("_LocalMultiDrawGroupCount");
	private static readonly int LocalMultiDrawRowStrideId = Shader.PropertyToID("_LocalMultiDrawRowStride");
	private static readonly int LocalMultiDrawAppendCountsId = Shader.PropertyToID("_LocalMultiDrawAppendCounts");
	private static readonly int LocalMultiDrawCountBaseId = Shader.PropertyToID("_LocalMultiDrawCountBase");
	private static readonly int LocalMultiDrawNextCountBaseId = Shader.PropertyToID("_LocalMultiDrawNextCountBase");
	private static readonly int LocalMultiDrawArgumentsId = Shader.PropertyToID("_LocalMultiDrawArguments");
	private static readonly int LocalMultiDrawDrawCountsId = Shader.PropertyToID("_LocalMultiDrawDrawCounts");
	private static readonly int LocalMultiDrawPeaksId = Shader.PropertyToID("_LocalMultiDrawPeaks");
	private static readonly int LocalMultiDrawRowCountId = Shader.PropertyToID("_LocalMultiDrawRowCount");
	private static readonly int LocalMultiDrawFirstViewId = Shader.PropertyToID("_LocalMultiDrawFirstView");

	private const int LocalMultiDrawInitialCapacity = 32;
	private const int LocalMultiDrawMinimumRowCapacity = 8;

	private bool localMultiDrawActive;
	// A different caster batch buffer means new groups and slots.
	private GraphicsBuffer layoutCasterBatches;
	private bool localMultiDrawLayoutDirty = true;
	private int localMultiDrawRowCapacity;
	private int localMultiDrawGroupCount;
	private int localMultiDrawRowStride;
	private int[] localMultiDrawCapacities = [];
	private int[] localMultiDrawOffsets = [];
	// used to ping-pong between the two sets of append counters so we can read and write to them alternately
	private bool localMultiDrawSecondCounters;

	private GraphicsBuffer localMultiDrawGroupsBuffer;
	private GraphicsBuffer localMultiDrawAppendCountsBuffer;
	private GraphicsBuffer localMultiDrawArgumentsBuffer;
	private GraphicsBuffer localMultiDrawDrawCountsBuffer;
	private GraphicsBuffer localMultiDrawPeaksBuffer;
	// Bound for ViewCull before there is a caster set.
	private GraphicsBuffer localMultiDrawEmptyBatches;
	private GraphicsBuffer localMultiDrawEmptySlots;

	private AsyncGPUReadbackRequest localMultiDrawPeakReadback;
	private bool localMultiDrawPeakReadbackPending;

	// The parameters of Vulkan's barriers between PrepareLocalMultiDraws'
	// writes and the multi-draws' reads of the arguments and draw counts.
	private readonly MultiDraw.ParamsBlock localMultiDrawPrepareParams = new();

	private void UpdateLocalMultiDrawLayout()
	{
		localMultiDrawActive = multiDrawActive && localShadowRows.End != 0;
		if (!localMultiDrawActive) { return; }

		var rowCapacity = Mathf.NextPowerOfTwo(Mathf.Max(LocalMultiDrawMinimumRowCapacity, localShadowRows.End));
		if (layoutCasterBatches != multiDrawCasters.BatchBuffer)
		{
			layoutCasterBatches = multiDrawCasters.BatchBuffer;
			// Groups are only added to, so each keeps the capacity it grew to.
			var groups = multiDrawCasters.Groups;
			var capacities = new int[groups.Count];
			for (var group = 0; group < groups.Count; group += 1)
			{
				var capacity = group < localMultiDrawCapacities.Length
					? localMultiDrawCapacities[group]
					: LocalMultiDrawInitialCapacity;
				capacities[group] = Mathf.Min(capacity, groups[group].Batches.Count);
			}

			localMultiDrawCapacities = capacities;

			localMultiDrawLayoutDirty = true;
		}

		if (localMultiDrawLayoutDirty || rowCapacity > localMultiDrawRowCapacity)
		{
			RebuildLocalMultiDrawBuffers(Mathf.Max(rowCapacity, localMultiDrawRowCapacity));
		}
	}

	private void RebuildLocalMultiDrawBuffers(int rowCapacity)
	{
		ReleaseLocalMultiDrawBuffers();
		localMultiDrawLayoutDirty = false;
		localMultiDrawRowCapacity = rowCapacity;
		localMultiDrawGroupCount = rowCapacity == 0 ? 0 : localMultiDrawCapacities.Length;
		localMultiDrawOffsets = new int[localMultiDrawGroupCount];
		var groupLayout = new uint[Mathf.Max(1, localMultiDrawGroupCount) * 2];
		localMultiDrawRowStride = 0;
		for (var group = 0; group < localMultiDrawGroupCount; group += 1)
		{
			localMultiDrawOffsets[group] = localMultiDrawRowStride;
			groupLayout[group * 2] = (uint)localMultiDrawRowStride;
			groupLayout[group * 2 + 1] = (uint)localMultiDrawCapacities[group];
			localMultiDrawRowStride += localMultiDrawCapacities[group];
		}

		var entryCount = Mathf.Max(1, rowCapacity * localMultiDrawRowStride);
		var counterCount = Mathf.Max(1, rowCapacity * localMultiDrawGroupCount);
		localMultiDrawGroupsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, groupLayout.Length / 2, sizeof(uint) * 2);
		localMultiDrawGroupsBuffer.SetData(groupLayout);
		localMultiDrawAppendCountsBuffer = CreateZeroedBuffer(GraphicsBuffer.Target.Structured, counterCount * 2);
		localMultiDrawArgumentsBuffer = CreateZeroedBuffer(
			GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments,
			entryCount * IndirectArgumentWordCount);
		localMultiDrawDrawCountsBuffer = CreateZeroedBuffer(
			GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments,
			counterCount);
		localMultiDrawPeaksBuffer = CreateZeroedBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, localMultiDrawGroupCount));
		localMultiDrawSecondCounters = false;
		localMultiDrawPeakReadbackPending = false;

		// The lights' recordings point at these; see RecordLocalMultiDrawBarriers.
		localMultiDrawPrepareParams.EnsureCapacity(2);
		localMultiDrawPrepareParams.WritePrepare(0, localMultiDrawArgumentsBuffer);
		localMultiDrawPrepareParams.WritePrepare(1, localMultiDrawDrawCountsBuffer);

		// The recordings hold the buffers and their ranges. Lights out of view
		// keep theirs attached, so they come off too; the ones in view attach
		// and record again this frame.
		foreach (var buffer in localShadowBuffers)
		{
			DetachLocalShadowBuffer(buffer);
		}

		InvalidateLocalShadowRecordings();
	#if DEBUG
		Debug.Log(
			$"IndirectRenderer local multi-draw layout: rows={rowCapacity}, " +
			$"capacities=[{string.Join(",", localMultiDrawCapacities)}], entries={entryCount}.");
	#endif
	}

	private static GraphicsBuffer CreateZeroedBuffer(GraphicsBuffer.Target target, int count)
	{
		var buffer = new GraphicsBuffer(target, count, sizeof(uint));
		buffer.SetData(new uint[count]);
		return buffer;
	}

	// ViewCull reads them whether local multi-draw runs or not.
	private void EnsureLocalMultiDrawBuffers()
	{
		if (localMultiDrawGroupsBuffer != null) { return; }

		RebuildLocalMultiDrawBuffers(0);
	}

	private void BindLocalMultiDrawCull(ComputeShader computeShader, int kernel)
	{
		EnsureLocalMultiDrawBuffers();
		var slotByBatch = multiDrawCasters.SlotByBatchBuffer;
		var batches = multiDrawCasters.BatchBuffer;
		if (slotByBatch == null || batches == null)
		{
			localMultiDrawEmptySlots ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint));
			localMultiDrawEmptyBatches ??= new GraphicsBuffer(
				GraphicsBuffer.Target.Structured,
				1,
				System.Runtime.InteropServices.Marshal.SizeOf<MultiDrawCasterSet.Batch>());
			slotByBatch = localMultiDrawEmptySlots;
			batches = localMultiDrawEmptyBatches;
		}

		computeShader.SetBuffer(kernel, MultiDrawSlotByBatchId, slotByBatch);
		computeShader.SetBuffer(kernel, MultiDrawBatchesId, batches);
		computeShader.SetBuffer(kernel, LocalMultiDrawGroupsId, localMultiDrawGroupsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawAppendCountsId, localMultiDrawAppendCountsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawArgumentsId, localMultiDrawArgumentsBuffer);
		computeShader.SetInt(MultiDrawMappedBatchCountId, localMultiDrawActive ? multiDrawCasters.MappedBatchCount : 0);
		computeShader.SetInt(LocalMultiDrawGroupCountId, localMultiDrawGroupCount);
		computeShader.SetInt(LocalMultiDrawRowStrideId, localMultiDrawRowStride);
		computeShader.SetInt(LocalMultiDrawCountBaseId, GetLocalMultiDrawCountBase(localMultiDrawSecondCounters));
	}

	private int GetLocalMultiDrawCountBase(bool secondCounters)
	{
		return secondCounters ? localMultiDrawRowCapacity * localMultiDrawGroupCount : 0;
	}

	// Run after ViewCull: fills every row's arguments and draw counts, which the
	// lights' recordings draw later this frame.
	private void DispatchLocalMultiDrawPrepare()
	{
		if (!localMultiDrawActive) { return; }

		var rowCount = localShadowRows.End;
		var entryCount = rowCount * localMultiDrawRowStride;
		if (entryCount == 0) { return; }

		Profiler.BeginSample("LocalMultiDrawPrepare");
		var computeShader = shaders.FrustumCullShader;
		var kernel = shaders.PrepareLocalMultiDrawsKernel;
		computeShader.SetBuffer(kernel, MultiDrawBatchesId, multiDrawCasters.BatchBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawGroupsId, localMultiDrawGroupsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawAppendCountsId, localMultiDrawAppendCountsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawArgumentsId, localMultiDrawArgumentsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawDrawCountsId, localMultiDrawDrawCountsBuffer);
		computeShader.SetBuffer(kernel, LocalMultiDrawPeaksId, localMultiDrawPeaksBuffer);
		computeShader.SetBuffer(kernel, IndirectArgumentsId, indirectArgumentsBuffer);
		computeShader.SetBuffer(kernel, BatchDataId, batchDataBuffer);
		computeShader.SetInt(BatchCountId, runtimeBatches.Count);
		computeShader.SetInt(LocalMultiDrawGroupCountId, localMultiDrawGroupCount);
		computeShader.SetInt(LocalMultiDrawRowStrideId, localMultiDrawRowStride);
		computeShader.SetInt(LocalMultiDrawRowCountId, rowCount);
		computeShader.SetInt(LocalMultiDrawFirstViewId, FixedViewCount);
		computeShader.SetInt(LocalMultiDrawCountBaseId, GetLocalMultiDrawCountBase(localMultiDrawSecondCounters));
		computeShader.SetInt(LocalMultiDrawNextCountBaseId, GetLocalMultiDrawCountBase(!localMultiDrawSecondCounters));
		ComputeDispatch.GetDimensions(
			ComputeDispatch.GetThreadGroupCount(entryCount, shaders.PrepareLocalMultiDrawsGroupSize),
			out var dispatchX, out var dispatchY);
		computeShader.Dispatch(kernel, dispatchX, dispatchY, 1);
		localMultiDrawSecondCounters = !localMultiDrawSecondCounters;
		PollLocalMultiDrawPeaks();
		Profiler.EndSample();
	}

	// Grows a group whose rows appended more than its capacity; the grown
	// layout re-records the lights next frame. Until then the overflow is not
	// drawn.
	private void PollLocalMultiDrawPeaks()
	{
		if (localMultiDrawPeakReadbackPending && localMultiDrawPeakReadback.done)
		{
			localMultiDrawPeakReadbackPending = false;
			if (!localMultiDrawPeakReadback.hasError)
			{
				var peaks = localMultiDrawPeakReadback.GetData<uint>();
				var groups = multiDrawCasters.Groups;
				for (var group = 0; group < localMultiDrawGroupCount; group += 1)
				{
					var peak = (int)peaks[group];
					if (peak <= localMultiDrawCapacities[group]) { continue; }

					localMultiDrawCapacities[group] = Mathf.Min(
						groups[group].Batches.Count,
						Mathf.NextPowerOfTwo(peak + peak / 4));
					localMultiDrawLayoutDirty = true;
				}
			}
		}

		if (!localMultiDrawPeakReadbackPending && !localMultiDrawLayoutDirty)
		{
			localMultiDrawPeakReadback = AsyncGPUReadback.Request(localMultiDrawPeaksBuffer);
			localMultiDrawPeakReadbackPending = true;
		}
	}

	// Makes PrepareLocalMultiDraws' writes to the arguments and draw counts
	// visible to the multi-draws. Only Vulkan records a barrier; D3D does
	// nothing. Recorded into each light's buffer, outside its render passes,
	// instead of a buffer executed after the prepare dispatch, because
	// executing a buffer makes Unity complete its particle updates early.
	private void RecordLocalMultiDrawBarriers(CommandBuffer commandBuffer)
	{
		MultiDraw.RecordPrepare(commandBuffer, localMultiDrawPrepareParams.ParamsAt(0));
		MultiDraw.RecordPrepare(commandBuffer, localMultiDrawPrepareParams.ParamsAt(1));
	}

	// Records the view's multi-draws: one per caster group over the view's
	// fixed range, as many draws as PrepareLocalMultiDraws counted.
	// lightOrigin is a point light face's _VPOShadowLightOrigin, or zero.
	private void RecordLocalMultiDraws(
		CommandBuffer commandBuffer,
		MultiDrawPass pass,
		int viewIndex,
		Vector4 lightOrigin)
	{
		var row = viewIndex - FixedViewCount;
		var groups = multiDrawCasters.Groups;
		var geometry = multiDrawCasters.GeometryBuffer;
		var properties = pass.Properties;
		properties.SetBuffer(CasterVerticesId, geometry.VertexBuffer);
		properties.SetBuffer(CasterBatchParametersId, multiDrawCasters.BatchParameterBuffer);
		properties.SetBuffer(InstanceDataId, gpuInstances.Buffer);
		properties.SetBuffer(VisibleInstanceIndicesId, visibleInstanceIndicesBuffer);
		// SetInt stores a float, which loses view bases past 2^24.
		properties.SetInteger(VisibleViewBaseId, viewIndex * visibleStride);
		properties.SetVector(ShadowLightOriginId, lightOrigin);
		pass.Params.EnsureCapacity(Mathf.Max(1, localMultiDrawGroupCount));
		for (var group = 0; group < localMultiDrawGroupCount; group += 1)
		{
			var parameters = pass.Params.WriteCounted(
				group,
				localMultiDrawArgumentsBuffer,
				row * localMultiDrawRowStride + localMultiDrawOffsets[group],
				localMultiDrawCapacities[group],
				geometry.IndexBuffer,
				localMultiDrawDrawCountsBuffer,
				(row * localMultiDrawGroupCount + group) * sizeof(uint));
			MultiDraw.Record(commandBuffer, parameters, geometry.IndexBuffer, groups[group].Material, 0, properties);
		}
	}

	private void ReleaseLocalMultiDrawBuffers()
	{
		GraphicsBufferX.Release(ref localMultiDrawGroupsBuffer);
		GraphicsBufferX.Release(ref localMultiDrawAppendCountsBuffer);
		GraphicsBufferX.Release(ref localMultiDrawArgumentsBuffer);
		GraphicsBufferX.Release(ref localMultiDrawDrawCountsBuffer);
		GraphicsBufferX.Release(ref localMultiDrawPeaksBuffer);
		localMultiDrawRowCapacity = 0;
	}

	private void DisposeLocalMultiDraw()
	{
		ReleaseLocalMultiDrawBuffers();
		GraphicsBufferX.Release(ref localMultiDrawEmptyBatches);
		GraphicsBufferX.Release(ref localMultiDrawEmptySlots);
		localMultiDrawPrepareParams.Dispose();
		layoutCasterBatches = null;
		localMultiDrawLayoutDirty = true;
	}
}
