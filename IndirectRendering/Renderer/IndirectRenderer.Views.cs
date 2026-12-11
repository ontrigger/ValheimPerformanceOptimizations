using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using IndirectRendering.Extensions;
using Debug = UnityEngine.Debug;

namespace IndirectRendering;

public sealed partial class IndirectRenderer
{
	private static readonly int ViewsId = Shader.PropertyToID("_Views");
	private static readonly int ViewCountId = Shader.PropertyToID("_ViewCount");
	private static readonly int FirstViewId = Shader.PropertyToID("_FirstView");
	private static readonly int VisibleStrideId = Shader.PropertyToID("_VisibleStride");
	private static readonly int ViewPositionId = Shader.PropertyToID("_VPOViewPosition");

	// PieceFrustumCull.compute's VIEW_*_FLAG defines.
	[Flags]
	private enum ViewFlags : uint
	{
		None = 0,
		ShadowCastersOnly = 1,
		ScreenSize = 4,
		Occlusion = 8,
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ViewData
	{
		internal Vector4 Plane0;
		internal Vector4 Plane1;
		internal Vector4 Plane2;
		internal Vector4 Plane3;
		internal Vector4 Plane4;
		internal Vector4 Plane5;
		internal Vector4 LodParameters;
		internal Vector4 Sphere;
		internal uint ViewIndex;
		internal ViewFlags Flags;
		internal uint CullingMask;
	}

	private struct QueuedView
	{
		internal IndirectView View;
		internal Action<int> Render;
	}

	// Requests run after this frame's culls; requests made while they run wait
	// for the next frame.
	private List<QueuedView> queuedViews = new();
	private List<QueuedView> runningViews = new();
	private bool viewsCollected;
	// The collected views: the shadowed lights' in view, then the queued ones,
	// and the row each is culled into.
	private readonly List<IndirectView> views = new();
	private readonly List<int> viewRows = new();
	private int queuedViewStart = FixedViewCount;
	private int viewRowCount = FixedViewCount;
	private int lastRenderedFrame = -1;

	private const int ViewPlaneCount = 6;

	private readonly Plane[] viewPlanes = new Plane[ViewPlaneCount];
	// The collected views' planes, six per view; a view without a frustum
	// has planes that pass everything.
	private Vector4[] viewFrustumPlanes = [];
	private ViewData[] viewData = [];
	private GraphicsBuffer viewDataBuffer;

	private readonly ReplacementMaterialCache replacementMaterials = new();
	private CommandBuffer replacementCommandBuffer;

	/// <summary>
	/// Culls the view with the next frame's culls, or this frame's if they have
	/// not run yet, then calls render with its view index once they have. The
	/// index is -1 when nothing was culled; the draw methods then draw nothing,
	/// so render still renders the rest of its view. While the renderer is
	/// disabled, render runs immediately with -1.
	/// </summary>
	public void QueueView(in IndirectView view, Action<int> render)
	{
		if (!Enabled)
		{
			render(-1);
			return;
		}

		queuedViews.Add(new QueuedView { View = view, Render = render });
	}

	/// <summary>
	/// Culls views at once, for a camera that renders before this frame's
	/// Render: view i is culled into view index first + i, for SubmitViewDraws,
	/// until the next CullViewsNow or Render. Returns first, or -1 when nothing
	/// was culled: while the renderer is disabled, or after this frame's
	/// Render, whose draws still need the view slots.
	/// </summary>
	public int CullViewsNow(ReadOnlySpan<IndirectView> requestedViews)
	{
		if (!Enabled || requestedViews.Length == 0 || lastRenderedFrame == Time.frameCount)
		{
			return -1;
		}

		Profiler.BeginSample("CullViewsNow");
		// The attached shadow command buffers would prepare the last Render's
		// views from these slots in the camera's shadow passes, and a relayout
		// releases buffers they hold. Render attaches them again.
		DetachShadowCommandBuffers();
		DetachOcclusionCommandBuffer();
		// Render repeats these and finds nothing left to do.
		ApplyMovedInstances();
		UploadInstanceChanges();

		// Render collects its own views over these.
		views.Clear();
		viewRows.Clear();
		foreach (var view in requestedViews)
		{
			viewRows.Add(FixedViewCount + views.Count);
			views.Add(view);
		}

		viewRowCount = FixedViewCount + views.Count;
		CalculateViewFrustumPlanes();
		EnsureViewCapacity();

		EnsureBatchLayout();
		var instanceCount = instanceSlots.LiveCount != 0 ? instanceSlots.HighWaterMark : 0;
		if (instanceCount != 0)
		{
			ScheduleBatchCull(true);
			CompleteBatchCull();
			DispatchViewCull(null, default, instanceCount);
		}

		Profiler.EndSample();
		return instanceCount != 0 ? FixedViewCount : -1;
	}

	/// <summary>
	/// Draws a culled view into camera with each batch's own material, through
	/// Unity's renderer so the camera's lighting and shadows apply. Call before
	/// rendering the camera. A ShadowCastersOnly view draws into the camera's
	/// shadow maps only. Returns the number of draws submitted.
	/// </summary>
	public int SubmitViewDraws(int viewIndex, Camera camera)
	{
		if (viewIndex < 0) { return 0; }

		var viewSlot = viewRows.IndexOf(viewIndex);
		var shadowsOnly = viewSlot >= 0 && views[viewSlot].ShadowCastersOnly;
		// The batch cull left only shadow casters in a shadowsOnly view.
		var drawCount = CopyViewDraws(viewIndex, ref viewDrawsScratch);
		var draws = viewDrawsScratch;
		var drawStart = viewIndex * runtimeBatches.Count;
		var cameraTransform = camera.transform;
		var cameraPosition = cameraTransform.position;
		var cameraForward = cameraTransform.forward;
		var minSortDistance = camera.nearClipPlane + 0.1f;
		var submittedCount = 0;
		for (var index = 0; index < drawCount; index += 1)
		{
			var batchIndex = draws[index].BatchIndex;
			var runtimeBatch = runtimeBatches[batchIndex];
			var renderParams = shadowsOnly ? runtimeBatch.ShadowRenderParams : runtimeBatch.CameraRenderParams;
			renderParams.worldBounds = viewIndex == 0
				? GetNearestPointSortBounds(draws[index].Bounds, cameraPosition, cameraForward, minSortDistance)
				: draws[index].Bounds;
			renderParams.camera = camera;
			renderParams.matProps = GetViewMaterialProperties(runtimeBatch, viewIndex);
			Graphics.RenderMeshIndirect(
				renderParams,
				runtimeBatch.Mesh,
				indirectArgumentsBuffer,
				1,
				drawStart + batchIndex);
			submittedCount += 1;
		}

		return submittedCount;
	}

	/// <summary>
	/// The indirect counterpart of camera.RenderWithShader: draws a culled
	/// view into camera's target with pass 0 of shader, on copies of each
	/// batch's material, for batches on the camera's culling mask. Call after
	/// rendering the camera. shader reads the camera position as
	/// _VPOViewPosition.
	/// </summary>
	public void RenderViewWithShader(int viewIndex, Camera camera, Shader shader)
	{
		if (viewIndex < 0) { return; }

		replacementCommandBuffer ??= new CommandBuffer { name = "Indirect Replacement Shader View" };
		var commandBuffer = replacementCommandBuffer;
		commandBuffer.Clear();
		commandBuffer.SetRenderTarget(camera.targetTexture
			? new RenderTargetIdentifier(camera.targetTexture)
			: new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget));
		commandBuffer.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
		commandBuffer.SetGlobalVector(ViewPositionId, camera.transform.position);
		RecordViewDraws(viewIndex, commandBuffer, shader, camera.cullingMask);
		Graphics.ExecuteCommandBuffer(commandBuffer);
	}

	// Records a culled view's draws into commandBuffer with pass 0 of shader,
	// on copies of each batch's material, for batches on cullingMask's layers.
	private void RecordViewDraws(int viewIndex, CommandBuffer commandBuffer, Shader shader, int cullingMask)
	{
		var drawCount = CopyViewDraws(viewIndex, ref viewDrawsScratch);
		var draws = viewDrawsScratch;
		for (var index = 0; index < drawCount; index += 1)
		{
			var batchIndex = draws[index].BatchIndex;
			var runtimeBatch = runtimeBatches[batchIndex];
			var renderParams = runtimeBatch.CameraRenderParams;
			if ((cullingMask & (1 << renderParams.layer)) == 0)
			{
				continue;
			}

			commandBuffer.DrawMeshInstancedIndirect(
				runtimeBatch.Mesh,
				runtimeBatch.SubMeshIndex,
				replacementMaterials.Get(renderParams.material, shader),
				0,
				indirectArgumentsBuffer,
				(viewIndex * runtimeBatches.Count + batchIndex) * GraphicsBuffer.IndirectDrawIndexedArgs.size,
				GetViewMaterialProperties(runtimeBatch, viewIndex));
		}
	}

	private MaterialPropertyBlock GetViewMaterialProperties(RuntimeBatch runtimeBatch, int viewIndex)
	{
		var viewProperties = runtimeBatch.ViewProperties;
		while (viewProperties.Count <= viewIndex)
		{
			viewProperties.Add(new BoundProperties());
		}

		return BindInstanceBuffers(
			viewProperties[viewIndex],
			visibleOffsetsBuffer,
			runtimeBatch.Index,
			viewIndex * visibleStride);
	}

	private void CollectViews(IReadOnlyList<Light> shadowedLightCandidates)
	{
		views.Clear();
		viewRows.Clear();
		(queuedViews, runningViews) = (runningViews, queuedViews);
		viewsCollected = true;
		CollectShadowedLights(shadowedLightCandidates);
		queuedViewStart = FixedViewCount + localShadowRows.End;
		foreach (var queuedView in runningViews)
		{
			viewRows.Add(queuedViewStart + views.Count - shadowedLightViewMasks.Count);
			views.Add(queuedView.View);
		}

		viewRowCount = queuedViewStart + runningViews.Count;
		CalculateViewFrustumPlanes();
		EnsureViewCapacity();
	}

	private void EnsureViewCapacity()
	{
		if (viewRowCount > viewCapacity)
		{
			viewCapacity = FixedViewCount + Mathf.NextPowerOfTwo(viewRowCount - FixedViewCount);
			layoutDirty = true;
		}
	}

	private void CalculateViewFrustumPlanes()
	{
		if (viewFrustumPlanes.Length < views.Count * ViewPlaneCount)
		{
			viewFrustumPlanes = new Vector4[Mathf.NextPowerOfTwo(views.Count) * ViewPlaneCount];
		}

		for (var index = 0; index < views.Count; index += 1)
		{
			var view = views[index];
			var start = index * ViewPlaneCount;
			if (!view.HasFrustum)
			{
				for (var plane = 0; plane < ViewPlaneCount; plane += 1)
				{
					viewFrustumPlanes[start + plane] = new Vector4(0f, 0f, 0f, 1f);
				}

				continue;
			}

			GeometryUtility.CalculateFrustumPlanes(view.CullingMatrix, viewPlanes);
			for (var plane = 0; plane < ViewPlaneCount; plane += 1)
			{
				viewFrustumPlanes[start + plane] = viewPlanes[plane].ToVector4();
			}
		}
	}

	/// <summary>
	/// Culls the camera (view 0) and the collected views in one pass, or
	/// without a camera, the collected views alone. While occlusion culling is
	/// active, the camera's view is left to its command buffer.
	/// </summary>
	private void DispatchViewCull(Camera camera, Matrix4x4 viewProjectionMatrix, int instanceCount)
	{
		var cullCamera = camera && !occlusionActive;
		var batchCount = runtimeBatches.Count;
		// The cascades' draws are reset too; the shadow pass resets them again
		// before culling them. The occluder depth reads the camera's.
		var clearStart = !camera ? FixedViewCount : cullCamera ? 0 : 1;
		ClearInstanceCounts(
			null,
			indirectArgumentsBuffer,
			clearStart * batchCount,
			(viewRowCount - clearStart) * batchCount);

		// Slot 0 is the camera's view, slot 1 + i views[i].
		var slotCount = 1 + views.Count;
		if (viewDataBuffer == null || viewDataBuffer.count < slotCount)
		{
			viewDataBuffer?.Release();
			viewDataBuffer = new GraphicsBuffer(
				GraphicsBuffer.Target.Structured,
				Mathf.NextPowerOfTwo(slotCount),
				Marshal.SizeOf<ViewData>());
			viewData = new ViewData[viewDataBuffer.count];
		}

		if (camera)
		{
			var cameraView = new ViewData
			{
				LodParameters = cameraLodParameters, ViewIndex = 0, CullingMask = (uint)camera.cullingMask,
				Flags = ViewFlags.ScreenSize | (occlusionActive ? ViewFlags.Occlusion : ViewFlags.None),
			};
			SetPlanes(ref cameraView, cameraFrustumPlanes);
			viewData[0] = cameraView;
		}

		for (var index = 0; index < views.Count; index += 1)
		{
			var view = views[index];
			var start = index * ViewPlaneCount;
			viewData[1 + index] = new ViewData
			{
				LodParameters = new Vector4(view.LodOrigin.x, view.LodOrigin.y, view.LodOrigin.z, view.LodScale),
				Sphere = view.Sphere, ViewIndex = (uint)viewRows[index],
				Flags = view.ShadowCastersOnly ? ViewFlags.ShadowCastersOnly : ViewFlags.None,
				CullingMask = camera && index < shadowedLightViewMasks.Count
					? (uint)shadowedLightViewMasks[index]
					: uint.MaxValue,
				Plane0 = viewFrustumPlanes[start], Plane1 = viewFrustumPlanes[start + 1],
				Plane2 = viewFrustumPlanes[start + 2], Plane3 = viewFrustumPlanes[start + 3],
				Plane4 = viewFrustumPlanes[start + 4], Plane5 = viewFrustumPlanes[start + 5],
			};
		}

		viewDataBuffer.SetData(viewData, 0, 0, slotCount);
		var firstSlot = cullCamera ? 0 : 1;
		DispatchViewSlots(null, viewProjectionMatrix, instanceCount, firstSlot, slotCount - firstSlot);
	}

	// Culls slotCount of the views DispatchViewCull uploaded from firstSlot,
	// into commandBuffer, or at once without one.
	private void DispatchViewSlots(
		CommandBuffer commandBuffer,
		Matrix4x4 viewProjectionMatrix,
		int instanceCount,
		int firstSlot,
		int slotCount)
	{
		if (slotCount == 0) { return; }

		var compute = new ComputeKernel(shaders.FrustumCullShader, shaders.ViewCullKernel, commandBuffer);
		compute.SetMatrix(ViewProjectionMatrixId, viewProjectionMatrix);
		compute.SetFloat(MinimumScreenPercentageId, minimumScreenFraction);
		compute.SetInt(InstanceCountId, instanceCount);
		compute.SetInt(BatchCountId, runtimeBatches.Count);
		compute.SetInt(FirstViewId, firstSlot);
		compute.SetInt(ViewCountId, slotCount);
		compute.SetInt(VisibleStrideId, visibleStride);
		compute.SetBuffer(ShadowInputInstancesId, gpuInstances.Buffer);
		compute.SetBuffer(BatchDataId, batchDataBuffer);
		compute.SetBuffer(CullVisibleInstanceIndicesId, visibleInstanceIndicesBuffer);
		compute.SetBuffer(IndirectArgumentsId, indirectArgumentsBuffer);
		compute.SetBuffer(ViewsId, viewDataBuffer);
		// Bound when unused too: the kernel declares it.
		compute.SetBuffer(DepthPyramidId, GetDepthPyramidBuffer());
		compute.DispatchThreads(instanceCount, shaders.ViewCullGroupSize);
	}

	private static void SetPlanes(ref ViewData data, Plane[] planes)
	{
		data.Plane0 = planes[0].ToVector4();
		data.Plane1 = planes[1].ToVector4();
		data.Plane2 = planes[2].ToVector4();
		data.Plane3 = planes[3].ToVector4();
		data.Plane4 = planes[4].ToVector4();
		data.Plane5 = planes[5].ToVector4();
	}

	private void RunQueuedViews(bool culled)
	{
		if (!viewsCollected)
		{
			(queuedViews, runningViews) = (runningViews, queuedViews);
		}

		viewsCollected = false;

		for (var index = 0; index < runningViews.Count; index += 1)
		{
			var render = runningViews[index].Render;
			try
			{
				render(culled ? queuedViewStart + index : -1);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
			}
		}

		runningViews.Clear();
	}
}