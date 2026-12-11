using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using IndirectRendering.Extensions;

namespace IndirectRendering;

// 2-Pass occlusion culling
// 1. draws prev frame visible opaque instances into a depth prepass 
//	  via multi draw
// 2. builds a depth pyramid from it;
// 3. culls the camera's view against the pyramid, and depth-sorts it.
public sealed partial class IndirectRenderer
{
	private static readonly int DepthPyramidId = Shader.PropertyToID("_DepthPyramid");
	private static readonly int DepthPyramidOutputId = Shader.PropertyToID("_DepthPyramidOutput");
	private static readonly int DepthPyramidSourceId = Shader.PropertyToID("_DepthPyramidSource");
	private static readonly int DepthPyramidLevelsId = Shader.PropertyToID("_DepthPyramidLevels");
	private static readonly int DepthPyramidSizeId = Shader.PropertyToID("_DepthPyramidSize");
	private static readonly int DepthPyramidFirstLevelId = Shader.PropertyToID("_DepthPyramidFirstLevel");
	private static readonly int OcclusionViewProjectionId = Shader.PropertyToID("_OcclusionViewProjection");
	private static readonly int OccluderViewProjectionId = Shader.PropertyToID("_VPOOccluderViewProjection");
	// MultiDrawShadowCaster.shader's occluder pass.
	private const string OccluderDepthPassName = "VPOOccluderDepth";

	// VPODepthPyramid.cginc's DEPTH_PYRAMID_MAX_LEVELS.
	private const int DepthPyramidMaxLevels = 16;
	private const int DepthPyramidLevelsPerDispatch = 4;
	private const int DepthPyramidGroupSize = 8;

	private bool occlusionActive;
	// Whether row 0 holds a camera cull to draw the occluders from.
	private bool occlusionHistoryValid;

	private CommandBuffer occlusionCommandBuffer;
	private Camera occlusionCamera;

	private RenderTexture occluderDepthTexture;
	private GraphicsBuffer depthPyramidBuffer;
	private readonly Vector4[] depthPyramidLevels = new Vector4[DepthPyramidMaxLevels];
	// xy the screen size, z the level count.
	private Vector4 depthPyramidSize;

	private readonly MultiDrawPass occluderMultiDrawPass = new();
	// The occluder multi-draws' parameters hold the multi-draw buffers; see
	// InvalidateShadowRecordings.
	private bool occluderParamsStale = true;
	// Per caster group: the camera draws of the last recording, which the next
	// one's occluders draw.
	private int[] occluderCountByGroup = [];

	public bool OcclusionCullingEnabled { get; private set; } = true;

	public void SetOcclusionCullingEnabled(bool enabled)
	{
		OcclusionCullingEnabled = enabled;
	}

	private static bool IsOccludable(Material material)
	{
		return material && material.renderQueue < (int)RenderQueue.Overlay;
	}

	private void UpdateOcclusion(Camera camera, int instanceCount)
	{
		occlusionActive = OcclusionCullingEnabled && instanceCount != 0 && multiDrawActive &&
			camera.actualRenderingPath == RenderingPath.DeferredShading && SystemInfo.usesReversedZBuffer;
		if (!occlusionActive)
		{
			DetachOcclusionCommandBuffer();
			return;
		}

		if (occlusionCamera != camera)
		{
			DetachOcclusionCommandBuffer();
			occlusionCommandBuffer ??= new CommandBuffer { name = "VPO Occlusion Culling" };
			camera.AddCommandBuffer(CameraEvent.BeforeGBuffer, occlusionCommandBuffer);
			occlusionCamera = camera;
		}

		EnsureDepthPyramid(camera.pixelWidth, camera.pixelHeight);
	}

	private void EnsureDepthPyramid(int screenWidth, int screenHeight)
	{
		screenWidth = Mathf.Max(1, screenWidth);
		screenHeight = Mathf.Max(1, screenHeight);
		if (depthPyramidBuffer != null && depthPyramidSize.x == screenWidth && depthPyramidSize.y == screenHeight)
		{
			return;
		}

		var width = (screenWidth + 1) / 2;
		var height = (screenHeight + 1) / 2;
		var elementCount = 0;
		var levelCount = 0;
		while (levelCount < DepthPyramidMaxLevels)
		{
			depthPyramidLevels[levelCount] = new Vector4(elementCount, width, height, 0f);
			elementCount += width * height;
			levelCount += 1;
			if (width == 1 && height == 1) { break; }

			width = (width + 1) / 2;
			height = (height + 1) / 2;
		}

		depthPyramidSize = new Vector4(screenWidth, screenHeight, levelCount, 0f);
		GraphicsBufferX.Release(ref depthPyramidBuffer);
		depthPyramidBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, elementCount, sizeof(float));
		ReleaseOccluderDepthTexture();
		occluderDepthTexture = new RenderTexture(screenWidth, screenHeight, 32, RenderTextureFormat.Depth)
		{
			name = "VPO Occluder Depth", hideFlags = HideFlags.HideAndDontSave,
		};
		occluderDepthTexture.Create();
	}

	private GraphicsBuffer GetDepthPyramidBuffer()
	{
		if (depthPyramidBuffer == null)
		{
			EnsureDepthPyramid(1, 1);
		}

		return depthPyramidBuffer;
	}

	private void RecordOcclusionCommandBuffer(Camera camera, Matrix4x4 viewProjectionMatrix, int instanceCount)
	{
		if (!occlusionActive) { return; }

		Profiler.BeginSample("OcclusionRecording");
		var commandBuffer = occlusionCommandBuffer;
		commandBuffer.Clear();
		RecordOccluderDepth(commandBuffer, viewProjectionMatrix);
		RecordDepthPyramid(commandBuffer);

		commandBuffer.BeginSample("VPO Camera Cull");
		ClearInstanceCounts(commandBuffer, indirectArgumentsBuffer, 0, runtimeBatches.Count);
		var computeShader = shaders.FrustumCullShader;
		// The pyramid's rows run bottom to top, as the unflipped projection's.
		commandBuffer.SetComputeMatrixParam(
			computeShader,
			OcclusionViewProjectionId,
			GL.GetGPUProjectionMatrix(camera.projectionMatrix, false) * camera.worldToCameraMatrix);
		commandBuffer.SetComputeVectorArrayParam(computeShader, DepthPyramidLevelsId, depthPyramidLevels);
		commandBuffer.SetComputeVectorParam(computeShader, DepthPyramidSizeId, depthPyramidSize);
		// DispatchViewCull uploaded the camera's view to slot 0.
		DispatchViewSlots(commandBuffer, viewProjectionMatrix, instanceCount, 0, 1);
		commandBuffer.EndSample("VPO Camera Cull");

		commandBuffer.BeginSample("VPO Camera Depth Sort");
		DepthSortCameraView(commandBuffer, camera);
		commandBuffer.EndSample("VPO Camera Depth Sort");

		// The batch cull's camera draws bound the GPU cull's, which the next
		// recording's occluders draw.
		if (occluderCountByGroup.Length != multiDrawCasters.Groups.Count)
		{
			occluderCountByGroup = new int[multiDrawCasters.Groups.Count];
		}

		System.Array.Clear(occluderCountByGroup, 0, occluderCountByGroup.Length);
		var drawCount = CopyViewDraws(0, ref viewDrawsScratch);
		for (var index = 0; index < drawCount; index += 1)
		{
			var runtimeBatch = runtimeBatches[viewDrawsScratch[index].BatchIndex];
			if (runtimeBatch.MultiDrawCaster && runtimeBatch.MultiDrawGroup < occluderCountByGroup.Length)
			{
				occluderCountByGroup[runtimeBatch.MultiDrawGroup] += 1;
			}
		}

		occlusionHistoryValid = true;
		Profiler.EndSample();
	}

	// Without a camera cull to draw from, the depth stays clear and the pyramid
	// hides nothing.
	private void RecordOccluderDepth(CommandBuffer commandBuffer, Matrix4x4 viewProjectionMatrix)
	{
		var groups = multiDrawCasters.Groups;
		var occluderPass = groups.Count != 0 ? groups[0].Material.FindPass(OccluderDepthPassName) : -1;
		var drawOccluders = occlusionHistoryValid && occluderPass >= 0 && occluderCountByGroup.Length == groups.Count;
		if (drawOccluders)
		{
			RecordMultiDrawPrepare(commandBuffer, 0, 1);
		}

		commandBuffer.BeginSample("VPO Occluder Depth");
		commandBuffer.SetRenderTarget(occluderDepthTexture);
		commandBuffer.ClearRenderTarget(true, false, Color.clear, 1f);
		if (drawOccluders)
		{
			RecordOccluderDraws(commandBuffer, viewProjectionMatrix, occluderPass);
		}

		commandBuffer.EndSample("VPO Occluder Depth");
	}

	// The camera's row of multi-draws, view 0, for the opaque caster groups:
	// alpha-tested ones are too slow to be worth drawing.
	private void RecordOccluderDraws(CommandBuffer commandBuffer, Matrix4x4 viewProjectionMatrix, int occluderPass)
	{
		var groups = multiDrawCasters.Groups;
		var indexBuffer = multiDrawCasters.GeometryBuffer.IndexBuffer;
		var parameters = occluderMultiDrawPass.Params;
		// Rewritten only with the buffers they hold: the render thread may be
		// reading them for an earlier frame.
		if (occluderParamsStale)
		{
			occluderParamsStale = false;
			parameters.EnsureCapacity(Mathf.Max(1, groups.Count));
			for (var groupIndex = 0; groupIndex < groups.Count; groupIndex += 1)
			{
				var group = groups[groupIndex];
				parameters.WriteCounted(
					groupIndex,
					multiDrawArgumentsBuffer,
					group.FirstBatch,
					group.Batches.Count,
					indexBuffer,
					multiDrawCountsBuffer,
					groupIndex * sizeof(uint));
			}

			occluderMultiDrawPass.PreviousCountByGroup = [];
		}

		UpdateMultiDrawMaxCounts(occluderMultiDrawPass, occluderCountByGroup);
		var properties = occluderMultiDrawPass.Properties;
		BindMultiDrawProperties(properties);
		properties.SetInteger(VisibleViewBaseId, 0);
		properties.SetMatrix(OccluderViewProjectionId, viewProjectionMatrix);
		foreach (var groupIndex in multiDrawCasters.DrawOrder)
		{
			var material = groups[groupIndex].Material;
			if (material.renderQueue >= (int)RenderQueue.AlphaTest) { continue; }

			MultiDraw.Record(
				commandBuffer, parameters.ParamsAt(groupIndex), indexBuffer, material, occluderPass, properties);
		}
	}

	private void RecordDepthPyramid(CommandBuffer commandBuffer)
	{
		commandBuffer.BeginSample("VPO Depth Pyramid");
		var computeShader = shaders.DepthPyramidShader;
		var kernel = shaders.BuildDepthPyramidKernel;
		commandBuffer.SetComputeVectorArrayParam(computeShader, DepthPyramidLevelsId, depthPyramidLevels);
		commandBuffer.SetComputeVectorParam(computeShader, DepthPyramidSizeId, depthPyramidSize);
		commandBuffer.SetComputeTextureParam(
			computeShader, kernel, DepthPyramidSourceId, occluderDepthTexture, 0, RenderTextureSubElement.Depth);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, DepthPyramidOutputId, depthPyramidBuffer);
		for (var firstLevel = 0; firstLevel < depthPyramidSize.z; firstLevel += DepthPyramidLevelsPerDispatch)
		{
			var level = depthPyramidLevels[firstLevel];
			commandBuffer.SetComputeIntParam(computeShader, DepthPyramidFirstLevelId, firstLevel);
			commandBuffer.DispatchCompute(
				computeShader,
				kernel,
				ComputeDispatch.GetThreadGroupCount((int)level.y, DepthPyramidGroupSize),
				ComputeDispatch.GetThreadGroupCount((int)level.z, DepthPyramidGroupSize),
				1);
		}

		commandBuffer.EndSample("VPO Depth Pyramid");
	}

	private void DetachOcclusionCommandBuffer()
	{
		if (occlusionCamera)
		{
			occlusionCamera.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, occlusionCommandBuffer);
		}

		occlusionCamera = null;
	}

	private void ReleaseOccluderDepthTexture()
	{
		if (!occluderDepthTexture) { return; }

		occluderDepthTexture.Release();
		Object.Destroy(occluderDepthTexture);
		occluderDepthTexture = null;
	}

	private void ReleaseOcclusionResources()
	{
		DetachOcclusionCommandBuffer();
		occlusionActive = false;
		occlusionHistoryValid = false;
		ReleaseOccluderDepthTexture();
		GraphicsBufferX.Release(ref depthPyramidBuffer);
		ReleaseMultiDrawPass(occluderMultiDrawPass);
		occluderParamsStale = true;
		occluderCountByGroup = [];
	}

	private void DisposeOcclusion()
	{
		ReleaseOcclusionResources();
		occlusionCommandBuffer?.Release();
		occlusionCommandBuffer = null;
	}

	public string DescribeOcclusion()
	{
		if (!occlusionActive || indirectArgumentsBuffer == null)
		{
			return $"occlusion inactive (enabled={OcclusionCullingEnabled}, multiDraw={multiDrawActive})";
		}

		var batchCount = runtimeBatches.Count;
		var arguments = new uint[batchCount * IndirectArgumentWordCount];
		indirectArgumentsBuffer.GetData(arguments, 0, 0, arguments.Length);
		long cameraVisible = 0;
		for (var batchIndex = 0; batchIndex < batchCount; batchIndex += 1)
		{
			cameraVisible += arguments[batchIndex * IndirectArgumentWordCount + 1];
		}

		var occluderBatches = 0;
		foreach (var count in occluderCountByGroup)
		{
			occluderBatches += count;
		}

		return $"cameraVisible={cameraVisible} occluderBatches={occluderBatches} historyValid={occlusionHistoryValid} " +
			$"pyramid={depthPyramidSize.x}x{depthPyramidSize.y} levels={depthPyramidSize.z}";
	}
}
