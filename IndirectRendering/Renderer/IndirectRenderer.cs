using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using IndirectRendering.Extensions;

namespace IndirectRendering;

public sealed partial class IndirectRenderer : IDisposable
{
	internal const int MaxDirectionalCascades = 4;
	// View 0 is the camera and views 1-4 are the directional shadow cascades.
	// The views queued or tracked this frame follow, see CollectViews.
	private const int FixedViewCount = 1 + MaxDirectionalCascades;

	private static readonly int BatchDataId = Shader.PropertyToID("_BatchData");
	private static readonly int BatchCountId = Shader.PropertyToID("_BatchCount");
	private static readonly int CullVisibleInstanceIndicesId = Shader.PropertyToID("_VisibleInstanceIndices");
	private static readonly int IndirectArgumentsId = Shader.PropertyToID("_IndirectArguments");
	private static readonly int InstanceCountId = Shader.PropertyToID("_InstanceCount");
	private static readonly int ShadowInputInstancesId = Shader.PropertyToID("_InputInstances");
	private static readonly int ShadowCascadeSpheresId = Shader.PropertyToID("_ShadowCascadeSpheres");
	private static readonly int IndirectArgumentWordCount = GraphicsBuffer.IndirectDrawIndexedArgs.size / sizeof(uint);

	// Indexed by batch id; see BatchDefinitions.
	private readonly List<RuntimeBatch> runtimeBatches = new();

	private readonly IndirectRendererShaders shaders;
	private readonly InstanceOverrideStore overrideStore;
	private float minimumScreenFraction;

	// Bumped when a buffer the draws' property blocks bind is replaced, or the
	// batch count moves their draw indices; see BindInstanceBuffers.
	private int materialBindingsVersion;
	// Bumped when anything the recorded directional or local shadow command
	// buffers capture changes, which includes every material bindings change.
	private int directionalShadowRecordingVersion;
	private int localShadowRecordingVersion;

	/// <param name="overrideStore">
	/// Holds the game's per-instance override struct, which its shaders read as
	/// _VPOInstanceOverrides.
	/// </param>
	/// <param name="settings">Null for the defaults.</param>
	public IndirectRenderer(InstanceOverrideStore overrideStore, IndirectRendererSettings settings = null)
	{
		settings ??= new IndirectRendererSettings();
		BurstLibrary.EnsureLoaded();
		MultiDraw.EnsureInitialized();
		shaders = settings.Shaders ?? IndirectRendererShaders.LoadEmbedded();
		this.overrideStore = overrideStore;
		minimumScreenFraction = settings.MinimumScreenFraction;
		gpuInstances = new GpuInstanceBuffer(shaders);
		shadowReceiverMap = new ShadowReceiverMap(shaders);
		multiDrawCasters = new MultiDrawCasterSet(settings.MultiDrawCasterResolver);
		batchCells = new BatchCellGrid(settings.BatchCellSize);
		ValidateShadowBufferStrides();
		Current = this;
	}

	public static IndirectRenderer Current { get; private set; }

	/// <summary>
	/// While false, Register returns invalid handles and Unregister and
	/// SetInstanceOverride do nothing. See CloseRegistrations.
	/// </summary>
	public bool AcceptsRegistrations { get; private set; } = true;

	/// <summary>
	/// Ignores registrations until the next ResetScene, for a host tearing its
	/// scene down: instances destroyed then would each unregister from a
	/// renderer that is about to drop them all.
	/// </summary>
	public void CloseRegistrations()
	{
		AcceptsRegistrations = false;
	}

	public bool Enabled { get; private set; } = true;

	/// <summary>
	/// While disabled, Render does nothing and queued views render at once
	/// with no culled view.
	/// </summary>
	public void SetEnabled(bool enabled)
	{
		if (Enabled == enabled) { return; }

		Enabled = enabled;
		if (enabled) { return; }

		DetachShadowCommandBuffers();
		DetachOcclusionCommandBuffer();
		layoutDirty = true;
		RunQueuedViews(false);
	}

	public void SetMinimumScreenFraction(float fraction)
	{
		minimumScreenFraction = fraction;
	}

	/// <summary>
	/// Culls and draws this frame for camera. shadowedLights are the point and
	/// spot lights with shadows, whose shadow maps get the indirect casters. A
	/// host that does not render this frame calls SkipFrame instead.
	/// </summary>
	public void Render(Camera camera, Light directionalLight, IReadOnlyList<Light> shadowedLights)
	{
		lastRenderedFrame = Time.frameCount;
		if (!Enabled || !camera || !directionalLight)
		{
			SkipFrame();
			return;
		}

		Profiler.BeginSample("CameraSetup");
		var gpuProjectionMatrix = GL.GetGPUProjectionMatrix(camera.projectionMatrix, true);
		var viewProjectionMatrix = gpuProjectionMatrix * camera.worldToCameraMatrix;
		GeometryUtility.CalculateFrustumPlanes(camera, cameraFrustumPlanes);
		UpdateCameraLodParameters(camera);

		directionalCullingMask = directionalLight.cullingMask;
		BuildShadowCullingPlanes(camera, directionalLight);
		Profiler.BeginSample("CollectViews");
		CollectViews(shadowedLights);
		Profiler.EndSample();
		Profiler.EndSample();

		Profiler.BeginSample("InstanceUpload");
		ApplyMovedInstances();
		UploadInstanceChanges();
		Profiler.EndSample();
		Profiler.BeginSample("ValidateBatches");
		ValidateBatchesPeriodically();
		Profiler.EndSample();

		Profiler.BeginSample("BatchLayout");
		EnsureBatchLayout();
		Profiler.EndSample();
		var instanceCount = instanceSlots.LiveCount != 0 ? instanceSlots.HighWaterMark : 0;
		var hasShadowWork = instanceCount != 0 && shadowCascadeCount != 0;
		// The batch cull leaves the multi-draw casters out of the shadow draws.
		Profiler.BeginSample("MultiDrawSetup");
		SetMultiDrawActive(hasShadowWork && TryPrepareMultiDrawCasters());
		EnsureMultiDrawBuffers();
		Profiler.EndSample();
		if (instanceCount != 0)
		{
			Profiler.BeginSample("BatchCullSchedule");
			ScheduleBatchCull();
			Profiler.EndSample();
		}

		Profiler.BeginSample("ShadowReceiverResources");
		if (hasShadowWork)
		{
			EnsureShadowFixedBuffers();
		}

		UpdateShadowReceiverResources(camera, directionalLight, hasShadowWork);
		Profiler.EndSample();

		Profiler.BeginSample("OcclusionSetup");
		UpdateOcclusion(camera, instanceCount);
		Profiler.EndSample();
		if (instanceCount != 0)
		{
			Profiler.BeginSample("ViewCulling");
			Profiler.BeginSample("DispatchViewCull");
			DispatchViewCull(camera, viewProjectionMatrix, instanceCount);
			Profiler.EndSample();
			if (!occlusionActive)
			{
				Profiler.BeginSample("DepthSortCameraView");
				DepthSortCameraView(null, camera);
				Profiler.EndSample();
			}

			Profiler.BeginSample("PrepareLocalMultiDraws");
			PrepareLocalMultiDraws();
			Profiler.EndSample();
			Profiler.EndSample();

			Profiler.BeginSample("BatchCullWait");
			CompleteBatchCull();
			Profiler.EndSample();

			SubmitCameraDraws(camera);
			RecordOcclusionCommandBuffer(camera, viewProjectionMatrix, instanceCount);
			Profiler.BeginSample("ValidateVisibleRanges");
			ValidateVisibleRangesPeriodically();
			Profiler.EndSample();
		}

		if (hasShadowWork)
		{
			Profiler.BeginSample("ShadowBufferUpload");
			UploadShadowBuffers(instanceCount);
			Profiler.EndSample();
		}

		Profiler.BeginSample("ShadowAttachments");
		UpdateShadowCommandBufferAttachments(directionalLight, hasShadowWork);
		Profiler.EndSample();
		if (hasShadowWork)
		{
			Profiler.BeginSample("ShadowPreparationRecording");
			RecordShadowPreparationCommandBuffers();
			if (multiDrawActive)
			{
				Profiler.BeginSample("CascadeMultiDrawCounts");
				UpdateCascadeMultiDrawCounts();
				Profiler.EndSample();
			}

			Profiler.EndSample();
			Profiler.BeginSample("DirectionalShadowPlaceholder");
			SubmitDirectionalShadowPlaceholder(camera);
			Profiler.EndSample();
		}

		Profiler.BeginSample("LocalShadowRecording");
		RecordLocalShadowCommandBuffers(hasShadowWork);
		Profiler.EndSample();
		if (hasShadowWork)
		{
			Profiler.BeginSample("LocalShadowPlaceholders");
			SubmitLocalShadowPlaceholders(camera);
			Profiler.EndSample();
		}

		Profiler.BeginSample("QueuedViews");
		RunQueuedViews(instanceCount != 0);
		Profiler.EndSample();
	}

	/// <summary>
	/// Detaches the shadow command buffers and renders the queued views with
	/// no culled view.
	/// </summary>
	public void SkipFrame()
	{
		// Moves are drained every frame, so a disabled renderer resumes with
		// current transforms.
		ApplyMovedInstances();
		if (gpuInstances.Flush(instanceSlots.HighWaterMark))
		{
			InvalidateMaterialBindings();
		}

		if (!Enabled) { return; }

		DetachShadowCommandBuffers();
		DetachOcclusionCommandBuffer();
		RunQueuedViews(false);
	}

	private void InvalidateMaterialBindings()
	{
		materialBindingsVersion += 1;
		InvalidateShadowRecordings();
	}

	private void InvalidateShadowRecordings()
	{
		InvalidateDirectionalShadowRecording();
		InvalidateLocalShadowRecordings();
		occluderParamsStale = true;
	}

	private void InvalidateDirectionalShadowRecording()
	{
		directionalShadowRecordingVersion += 1;
	}

	private void InvalidateLocalShadowRecordings()
	{
		localShadowRecordingVersion += 1;
	}

	private void UploadInstanceChanges()
	{
		var instanceBufferReplaced = gpuInstances.Flush(instanceSlots.HighWaterMark);
		var overrideBufferReplaced = overrideStore.TryUpload();
		if (instanceBufferReplaced || overrideBufferReplaced)
		{
			InvalidateMaterialBindings();
		}
	}

	private void DisposeGpuResources()
	{
		ReleaseBatchBuffers();
		GraphicsBufferX.Release(ref visibleInstanceIndicesBuffer);
		GraphicsBufferX.Release(ref depthSortScratchBuffer);
		GraphicsBufferX.Release(ref shadowCullParametersBuffer);
		GraphicsBufferX.Release(ref shadowCullingPlanesBuffer);
		GraphicsBufferX.Release(ref viewDataBuffer);
		replacementMaterials.Clear();
		GraphicsBufferX.Release(ref shadowDispatchArgumentsBuffer);
		shadowReceiverMap.Release();
		GraphicsBufferX.Release(ref shadowCascadeSpheresBuffer);
		GraphicsBufferX.Release(ref emptyShadowArgumentsBuffer);
		ReleaseMultiDrawShadows();
		ReleaseOcclusionResources();
		if (shadowCascadeCaptureMaterial)
		{
			UnityEngine.Object.Destroy(shadowCascadeCaptureMaterial);
		}
		shadowCascadeCaptureMaterial = null;

		batchData = Array.Empty<BatchData>();
		batchVisibleOffsets = Array.Empty<uint>();
		batchArguments = Array.Empty<uint>();
		batchCapacity = 0;
		visibleStride = 0;
		allocatedViewCapacity = 0;
		layoutBatchCount = 0;
		layoutDirty = true;
		InvalidateMaterialBindings();
	}

	/// <summary>
	/// Drops every registered instance and override and the GPU resources.
	/// Batch definitions stay; see BatchDefinitions.
	/// </summary>
	public void ResetScene()
	{
		DetachShadowCommandBuffers();
		CompleteBatchCull();
		culledBatchCount = 0;
		DisposeGpuResources();
		runtimeBatches.Clear();
		batchCells.Clear();
		ResetInstances();
		overrideStore.Reset();
		SyncRuntimeBatches();
		AcceptsRegistrations = true;
	}

	private RuntimeBatch GetRuntimeBatch(int batchId)
	{
		if (batchId >= runtimeBatches.Count)
		{
			SyncRuntimeBatches();
		}

		return runtimeBatches[batchId];
	}

	private static IndirectInstanceData PackInstance(
		RuntimeBatch runtimeBatch,
		Matrix4x4 objectToWorld,
		Vector4 lodRange,
		int overrideIndex)
	{
		var worldToObject = default(Matrix4x4);
		Matrix4x4.Inverse3DAffine(objectToWorld, ref worldToObject);
		// The bottom rows of affine matrices are (0, 0, 0, 1); the shaders
		// restore them. worldToObject's carries the override index and the
		// batch index plus one, so zeroed free slots match no batch.
		worldToObject.m30 = overrideIndex;
		worldToObject.m31 = runtimeBatch.Index + 1;
		// objectToWorld's carries the LOD range; see BatchedInstance.GetLodRange.
		objectToWorld.SetRow(3, lodRange);
		return new IndirectInstanceData { ObjectToWorld = objectToWorld, WorldToObject = worldToObject };
	}

	private void AddToBatch(RuntimeBatch runtimeBatch, Matrix4x4 objectToWorld, Vector4 lodRange)
	{
		var bounds = runtimeBatch.MeshBounds.TransformBy(objectToWorld);
		float3 boundsMinimum = bounds.min;
		float3 boundsMaximum = bounds.max;
		batchCells.Add(runtimeBatch.Index, objectToWorld.GetPosition(), boundsMinimum, boundsMaximum, lodRange);
		NoteLocalShadowCasterChange(runtimeBatch, boundsMinimum, boundsMaximum);
		if (runtimeBatch.RegisteredInstanceCount == 0)
		{
			runtimeBatch.WorldBoundsMinimum = boundsMinimum;
			runtimeBatch.WorldBoundsMaximum = boundsMaximum;
			runtimeBatch.CameraRenderParams.worldBounds = bounds;
		}
		else
		{
			GrowWorldBounds(runtimeBatch, boundsMinimum, boundsMaximum);
		}

		runtimeBatch.RegisteredInstanceCount += 1;
		if (runtimeBatch.RegisteredInstanceCount > runtimeBatch.VisibleCapacity)
		{
			layoutDirty = true;
		}
	}

	private static void GrowWorldBounds(RuntimeBatch runtimeBatch, float3 boundsMinimum, float3 boundsMaximum)
	{
		if (math.all((boundsMinimum >= runtimeBatch.WorldBoundsMinimum) & (boundsMaximum <= runtimeBatch.WorldBoundsMaximum)))
		{
			return;
		}

		runtimeBatch.WorldBoundsMinimum = math.min(runtimeBatch.WorldBoundsMinimum, boundsMinimum);
		runtimeBatch.WorldBoundsMaximum = math.max(runtimeBatch.WorldBoundsMaximum, boundsMaximum);
		runtimeBatch.CameraRenderParams.worldBounds = runtimeBatch.WorldBounds;
	}

	private void RemoveFromBatch(RuntimeBatch runtimeBatch, Vector3 position)
	{
		// An emptied batch keeps its visible range until the next relayout:
		// the visible stride never shrinks, so reclaiming it early saves nothing.
		batchCells.Remove(runtimeBatch.Index, position);
		runtimeBatch.RegisteredInstanceCount -= 1;
	}

	public int AllocateOverride()
	{
		return overrideStore.Allocate();
	}

	/// <summary>
	/// T must be the struct of the InstanceOverrideStore passed to the constructor.
	/// </summary>
	public void UpdateOverride<T>(int overrideIndex, in T data) where T : struct
	{
		((InstanceOverrideStore<T>)overrideStore).Update(overrideIndex, data);
	}

	public void ReleaseOverride(int overrideIndex)
	{
		overrideStore.Release(overrideIndex);
	}

	public void Dispose()
	{
		ResetScene();
		DisposeBatchCulling();
		DisposeShadowCommandBuffers();
		DisposeOcclusion();
		transformTracker.Dispose();
		overrideStore.Dispose();
		if (Current == this)
		{
			Current = null;
		}
	}
}