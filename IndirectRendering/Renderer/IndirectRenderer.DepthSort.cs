using UnityEngine;
using UnityEngine.Rendering;

namespace IndirectRendering;

// Depth-sorts cull results front to back for GPU performance: early-z and less overdraw.
public sealed partial class IndirectRenderer
{
	private static readonly int DepthSortScratchId = Shader.PropertyToID("_DepthSortScratch");
	private static readonly int DepthSortCameraPositionId = Shader.PropertyToID("_DepthSortCameraPosition");
	private static readonly int DepthSortBucketScaleId = Shader.PropertyToID("_DepthSortBucketScale");

	// DepthSort.compute's DEPTH_SORT_BUCKET_COUNT.
	private const int DepthSortBucketCount = 32;
	// Bucket 0 of the camera sort holds everything nearer than this.
	private const float DepthSortNearDistance = 1f;

	private GraphicsBuffer depthSortScratchBuffer;

	private void DispatchDepthSortCameraView(Camera camera)
	{
		var batchCount = runtimeBatches.Count;
		if (batchCount == 0) { return; }

		var far = Mathf.Max(camera.farClipPlane, DepthSortNearDistance * 2f);
		var bucketScale = new Vector2(
			Mathf.Log(DepthSortNearDistance, 2f),
			DepthSortBucketCount / Mathf.Log(far / DepthSortNearDistance, 2f));

		var computeShader = shaders.DepthSortShader;
		var kernel = shaders.DepthSortCameraViewKernel;
		computeShader.SetInt(BatchCountId, batchCount);
		computeShader.SetVector(DepthSortCameraPositionId, camera.transform.position);
		computeShader.SetVector(DepthSortBucketScaleId, bucketScale);
		computeShader.SetBuffer(kernel, ShadowInputInstancesId, gpuInstances.Buffer);
		computeShader.SetBuffer(kernel, BatchDataId, batchDataBuffer);
		computeShader.SetBuffer(kernel, IndirectArgumentsId, indirectArgumentsBuffer);
		computeShader.SetBuffer(kernel, CullVisibleInstanceIndicesId, visibleInstanceIndicesBuffer);
		computeShader.SetBuffer(kernel, DepthSortScratchId, depthSortScratchBuffer);
		ComputeDispatch.GetDimensions(batchCount, out var dispatchX, out var dispatchY);
		computeShader.Dispatch(kernel, dispatchX, dispatchY, 1);
	}

	private void RecordDepthSortShadowCascades(CommandBuffer commandBuffer)
	{
		var batchCount = runtimeBatches.Count;
		if (batchCount == 0) { return; }

		commandBuffer.BeginSample("VPO Shadow Depth Sort");
		var computeShader = shaders.DepthSortShader;
		var kernel = shaders.DepthSortShadowCascadesKernel;
		commandBuffer.SetComputeIntParam(computeShader, BatchCountId, batchCount);
		commandBuffer.SetComputeIntParam(computeShader, VisibleStrideId, visibleStride);
		commandBuffer.SetComputeIntParam(computeShader, ShadowCascadeCountId, shadowCascadeCount);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, ShadowInputInstancesId, gpuInstances.Buffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, BatchDataId, batchDataBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, IndirectArgumentsId, indirectArgumentsBuffer);
		commandBuffer.SetComputeBufferParam(
			computeShader, kernel, CullVisibleInstanceIndicesId, visibleInstanceIndicesBuffer);
		commandBuffer.SetComputeBufferParam(computeShader, kernel, DepthSortScratchId, depthSortScratchBuffer);
		shadowReceiverMap.Bind(commandBuffer, computeShader, kernel);
		ComputeDispatch.GetDimensions(batchCount * shadowCascadeCount, out var dispatchX, out var dispatchY);
		commandBuffer.DispatchCompute(computeShader, kernel, dispatchX, dispatchY, 1);
		commandBuffer.EndSample("VPO Shadow Depth Sort");
	}

	// the merged bounds ends up being huge which usually makes unity
	// put the draw in the middle of the sort which fucks up foliage performance as it ends up 
	// rendering super early and not getting early-z by terrain and co
	// this returns a tiny box in front of the camera at the distance of bounds' nearest point,
	// so the draw sorts by its nearest instances.
	private static Bounds GetNearestPointSortBounds(Bounds bounds, Camera camera)
	{
		var transform = camera.transform;
		var distance = Mathf.Max(Mathf.Sqrt(bounds.SqrDistance(transform.position)), camera.nearClipPlane + 0.1f);
		return new Bounds(transform.position + transform.forward * distance, Vector3.one * 0.01f);
	}
}