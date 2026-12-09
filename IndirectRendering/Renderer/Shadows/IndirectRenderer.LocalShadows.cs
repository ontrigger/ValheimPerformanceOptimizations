using System.Collections.Generic;
using IndirectRendering.Collections;
using IndirectRendering.Extensions;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace IndirectRendering;

public sealed partial class IndirectRenderer
{
	// What Unity's spot and point caster jobs draw with (D3D11 DepthBias -1,
	// SlopeScaledDepthBias -1 under reversed Z).
	private const float LocalShadowDepthBias = 1f;
	private const float LocalShadowSlopeDepthBias = 1f;

	private const float PointShadowFaceFieldOfView = 91f;

	private const float PointShadowCullPadding = 0.4f;

	private const int PointShadowFaceCount = 6;

	// A light's views record casters this far beyond what they see, so they don't
	// re-record every frame; see RecordLocalShadowDraws.
	private const float LocalShadowMoveMargin = 1f;
	// The same for the camera, which picks the casters' LODs.
	private const float LocalShadowCameraMargin = 4f;
	private const int MaxLocalShadowCasterChanges = 256;

	private const int LocalShadowRecordingGrowthLimit = 2;
	private const int LocalShadowRecordingMinimumLimit = 16;

	private static readonly int ShadowLightOriginId = Shader.PropertyToID("_VPOShadowLightOrigin");

	private static readonly Quaternion[] PointShadowFaceRotations =
	{
		Quaternion.LookRotation(Vector3.right, Vector3.up),
		Quaternion.LookRotation(Vector3.left, Vector3.up),
		Quaternion.LookRotation(Vector3.up, Vector3.forward),
		Quaternion.LookRotation(Vector3.down, Vector3.forward),
		Quaternion.LookRotation(Vector3.forward, Vector3.up),
		Quaternion.LookRotation(Vector3.back, Vector3.up),
	};

	private static readonly CubemapFace[] PointShadowFaces =
	{
		CubemapFace.PositiveX, CubemapFace.NegativeX, CubemapFace.PositiveY,
		CubemapFace.NegativeY, CubemapFace.PositiveZ, CubemapFace.NegativeZ,
	};

	private static readonly Quaternion[] PointShadowFaceDrawRotations =
	{
		Quaternion.LookRotation(Vector3.right, Vector3.down),
		Quaternion.LookRotation(Vector3.left, Vector3.down),
		Quaternion.LookRotation(Vector3.up, Vector3.forward),
		Quaternion.LookRotation(Vector3.down, Vector3.back),
		Quaternion.LookRotation(Vector3.forward, Vector3.down),
		Quaternion.LookRotation(Vector3.back, Vector3.down),
	};

	private static readonly Vector3 PointShadowFaceDrawScale = new(-1f, 1f, -1f);

	private readonly List<LocalShadowBuffer> localShadowBuffers = new();
	private readonly Dictionary<int, LocalShadowBuffer> localShadowBufferByLightId = new();
	private readonly Stack<LocalShadowBuffer> freeLocalShadowBuffers = new();
	private readonly List<LocalShadowBuffer> visibleLocalShadowBuffers = new();
	// The lights' view rows, from FixedViewCount on; its end is where the
	// queued views' rows start.
	private readonly ContiguousRangeAllocator localShadowRows = new();
	private readonly List<int> shadowedLightViewMasks = new();
	private int localShadowCollection;
	// The shadow casters added, or moved into new space, since the last
	// recording; see LocalShadowView.RecordedDraws and
	// NoteLocalShadowCasterChange.
	private readonly List<(Bounds Bounds, int Key)> localShadowCasterChanges = new();
	private bool localShadowCasterChangesOverflowed;
	// Swapped with a face's recorded draws by TryUniteLocalShadowFace.
	private List<int> localShadowCulledDrawsScratch = new();
	private List<int> localShadowUnionDrawsScratch = new();
	private readonly Plane[] localShadowPlanesScratch = new Plane[6];

	private GraphicsBuffer emptyShadowArgumentsBuffer;

	// Point lights attach their buffers once per light at AfterShadowMap rather
	// than in Unity's per-face shadow passes: a buffer in each face pass makes
	// Unity copy the light's casters for every face. So a point light's
	// FaceBuffers run after all six faces, behind Buffer's multi-draw barriers,
	// and each draws its own face; see RecordLocalShadowDraws. A spot light's
	// Buffer runs in its one shadow pass.
	private sealed class LocalShadowBuffer
	{
		internal readonly CommandBuffer Buffer = new() { name = "VPO Indirect Local Shadow Draws" };
		internal readonly CommandBuffer[] FaceBuffers = new CommandBuffer[PointShadowFaceCount];
		internal Light Light;
		internal int LightId;
		internal bool IsPoint;
		internal bool Attached;
		// The first of the light's ViewCount view rows, which it keeps while it
		// has shadows.
		internal int FirstRow;
		internal int CollectedMark;
		internal int RecordedVersion = -1;
		internal int RecordedCullingMask;
		// What a point light's face matrices were recorded with. The casters'
		// shaders follow the light from RecordedPosition; see VPOShadowShift.
		internal Vector3 RecordedPosition;
		internal float RecordedRange;
		internal float RecordedNear;
		internal Vector3 LastCullPosition;
		internal Vector3 LastCullLodOrigin;
		internal float LastCullLodScale;
		// One per view: a point light's six faces or a spot light's one.
		internal readonly List<LocalShadowView> Views = new();

		// Views can hold more, from when the buffer drew another light.
		internal int ViewCount => IsPoint ? PointShadowFaceCount : 1;

		internal CommandBuffer GetFaceBuffer(int face)
		{
			return IsPoint ? FaceBuffers[face] : Buffer;
		}
	}

	private sealed class LocalShadowView
	{
		// Sorted ascending. Keys are batch indices, or ~group for a multi-draw
		// group, which sorts first.
		internal List<int> RecordedDraws = new();
		// The view's multi-draws; see RecordMultiDraws.
		internal readonly MultiDrawPass MultiDraw = new();
		internal bool NeedsRecord;
		// A point light face's frustum, padded like its batch cull; see
		// ApplyLocalShadowCasterChanges.
		internal readonly Plane[] LastCullPlanes = new Plane[6];
	}

	// Rows never move while a light has shadows, so lights coming and going
	// leave the others' recordings alone.
	private void CollectShadowedLights(IReadOnlyList<Light> candidates)
	{
		Profiler.BeginSample("CollectShadowedLights");
		localShadowCollection += 1;
		// Lights that lost their shadows free their rows before new lights take some.
		for (var index = 0; index < candidates.Count; index += 1)
		{
			var light = candidates[index];
			if (light && light.isActiveAndEnabled &&
			    localShadowBufferByLightId.TryGetValue(light.GetInstanceID(), out var buffer))
			{
				buffer.CollectedMark = localShadowCollection;
			}
		}

		for (var index = localShadowBuffers.Count - 1; index >= 0; index -= 1)
		{
			if (localShadowBuffers[index].CollectedMark != localShadowCollection)
			{
				ReleaseLocalShadowBuffer(index);
			}
		}

		visibleLocalShadowBuffers.Clear();
		for (var index = 0; index < candidates.Count; index += 1)
		{
			var light = candidates[index];
			if (!light || !light.isActiveAndEnabled) { continue; }

			var buffer = GetLocalShadowBuffer(light);
			if (GeometryUtility.TestPlanesAABB(
				    cameraFrustumPlanes,
				    new Bounds(light.transform.position, Vector3.one * (light.range * 2f))))
			{
				visibleLocalShadowBuffers.Add(buffer);
			}
		}

		shadowedLightViewMasks.Clear();
		foreach (var buffer in visibleLocalShadowBuffers)
		{
			var light = buffer.Light;
			var lightTransform = light.transform;
			var position = lightTransform.position;
			var near = GetLocalShadowCullNearPlane(light);
			if (!buffer.IsPoint)
			{
				var spotView = IndirectView.Perspective(
					position,
					lightTransform.rotation,
					Mathf.Min(light.spotAngle + 2f, 179f),
					near,
					light.range,
					0f);
				spotView.BatchCullSphereOnly = true;
				spotView.CullPadding = LocalShadowMoveMargin;
				AddShadowedLightView(buffer.FirstRow, spotView, light.cullingMask);
				continue;
			}

			for (var face = 0; face < PointShadowFaceCount; face += 1)
			{
				var view = IndirectView.Perspective(
					position,
					PointShadowFaceRotations[face],
					PointShadowFaceFieldOfView,
					near,
					light.range,
					0f);
				view.CullPadding = PointShadowCullPadding + LocalShadowMoveMargin;
				AddShadowedLightView(buffer.FirstRow + face, view, light.cullingMask);
			}
		}

		Profiler.EndSample();
	}

	private void AddShadowedLightView(int row, IndirectView view, int cullingMask)
	{
		shadowedLightViewMasks.Add(cullingMask);
		view.LodOrigin = cameraLodParameters;
		view.LodScale = cameraLodParameters.w;
		view.LodPadding = LocalShadowCameraMargin;
		view.ShadowCastersOnly = true;
		views.Add(view);
		viewRows.Add(row);
	}

	private LocalShadowBuffer GetLocalShadowBuffer(Light light)
	{
		var lightId = light.GetInstanceID();
		var isPoint = light.type != LightType.Spot;
		if (localShadowBufferByLightId.TryGetValue(lightId, out var buffer))
		{
			if (buffer.IsPoint == isPoint) { return buffer; }

			ReleaseLocalShadowBuffer(localShadowBuffers.IndexOf(buffer));
		}

		buffer = freeLocalShadowBuffers.Count != 0 ? freeLocalShadowBuffers.Pop() : new LocalShadowBuffer();
		buffer.Light = light;
		buffer.LightId = lightId;
		buffer.IsPoint = isPoint;
		buffer.FirstRow = FixedViewCount + localShadowRows.Allocate(buffer.ViewCount);
		buffer.RecordedVersion = -1;
		buffer.CollectedMark = localShadowCollection;
		localShadowBufferByLightId.Add(lightId, buffer);
		localShadowBuffers.Add(buffer);
		return buffer;
	}

	private void ReleaseLocalShadowBuffer(int index)
	{
		var buffer = localShadowBuffers[index];
		DetachLocalShadowBuffer(buffer);
		localShadowRows.Free(buffer.FirstRow - FixedViewCount, buffer.ViewCount);
		localShadowBufferByLightId.Remove(buffer.LightId);
		localShadowBuffers[index] = localShadowBuffers[localShadowBuffers.Count - 1];
		localShadowBuffers.RemoveAt(localShadowBuffers.Count - 1);
		buffer.Light = null;
		freeLocalShadowBuffers.Push(buffer);
	}

	private void ReleaseLocalShadowBuffers()
	{
		for (var index = localShadowBuffers.Count - 1; index >= 0; index -= 1)
		{
			ReleaseLocalShadowBuffer(index);
		}

		visibleLocalShadowBuffers.Clear();
		shadowedLightViewMasks.Clear();
	}

	// Lights out of view keep their buffers attached: Unity skips their shadow
	// maps, and their recordings still hold when they come back into view.
	private void RecordLocalShadowCommandBuffers(bool hasShadowWork)
	{
		Profiler.BeginSample("ApplyLocalShadowCasterChanges");
		ApplyLocalShadowCasterChanges();
		Profiler.EndSample();
		if (!hasShadowWork)
		{
			foreach (var buffer in localShadowBuffers)
			{
				DetachLocalShadowBuffer(buffer);
			}

			return;
		}

		foreach (var buffer in visibleLocalShadowBuffers)
		{
			if (!buffer.Attached)
			{
				AttachLocalShadowBuffer(buffer);
			}

			Profiler.BeginSample(buffer.IsPoint ? "PointShadowDraws" : "SpotShadowDraws");
			RecordLocalShadowDraws(buffer);
			Profiler.EndSample();
			if (multiDrawActive)
			{
				Profiler.BeginSample("LocalMultiDrawCounts");
				UpdateLocalMultiDrawCounts(buffer);
				Profiler.EndSample();
			}
		}
	}

	private static void AttachLocalShadowBuffer(LocalShadowBuffer buffer)
	{
		var light = buffer.Light;
		buffer.Attached = true;
		if (!buffer.IsPoint)
		{
			light.AddCommandBuffer(LightEvent.BeforeShadowMapPass, buffer.Buffer, ShadowMapPass.Spotlight);
			return;
		}

		light.AddCommandBuffer(LightEvent.AfterShadowMap, buffer.Buffer, ShadowMapPass.All);
		for (var face = 0; face < PointShadowFaceCount; face += 1)
		{
			buffer.FaceBuffers[face] ??= new CommandBuffer { name = "VPO Indirect Local Shadow Face Draws" };
			light.AddCommandBuffer(LightEvent.AfterShadowMap, buffer.FaceBuffers[face], ShadowMapPass.All);
		}
	}

	// A face records the casters its batch cull found. That cull is padded by
	// LocalShadowMoveMargin and its LOD test by LocalShadowCameraMargin (see
	// CollectShadowedLights), and the GPU cull draws only what the face sees,
	// so a recording holds while the light and the camera stay within their
	// margins of LastCullPosition and LastCullLodOrigin. Past them, each face checks
	// its recording against this frame's cull and records again only when it
	// misses a batch; casters added near the light record only the faces they
	// are new to (see ApplyLocalShadowCasterChanges). A change of the
	// recorded buffers, the mask or a point light's matrices records
	// every face. With multiDrawActive, a view's multi-draw batches go in the
	// light's native multi-draws and the rest draw one by one.
	private void RecordLocalShadowDraws(LocalShadowBuffer buffer)
	{
		var viewCount = buffer.ViewCount;
		while (buffer.Views.Count < viewCount)
		{
			buffer.Views.Add(new LocalShadowView());
		}

		var light = buffer.Light;
		var cullingMask = light.cullingMask;
		var position = light.transform.position;
		var range = light.range;
		var near = GetLocalShadowNearPlane(light);
		var lodOrigin = (Vector3)cameraLodParameters;
		var lodScale = cameraLodParameters.w;
		if (buffer.RecordedVersion != localShadowRecordingVersion ||
		    buffer.RecordedCullingMask != cullingMask ||
		    (buffer.IsPoint && (buffer.RecordedRange != range || buffer.RecordedNear != near)))
		{
		#if DEBUG
			LogLocalShadowRecord(buffer, DescribeFullLocalShadowRecord(buffer, cullingMask, range, near));
		#endif
			RecordLocalShadowFaces(buffer, cullingMask, position, range, near);
			return;
		}

		if (buffer.RecordedRange != range ||
		    (position - buffer.LastCullPosition).sqrMagnitude > LocalShadowMoveMargin * LocalShadowMoveMargin ||
		    (lodOrigin - buffer.LastCullLodOrigin).sqrMagnitude > LocalShadowCameraMargin * LocalShadowCameraMargin ||
		    buffer.LastCullLodScale != lodScale)
		{
			Profiler.BeginSample("LocalShadowUnite");
			for (var face = 0; face < viewCount; face += 1)
			{
				buffer.Views[face].NeedsRecord |= TryUniteLocalShadowFace(buffer.Views[face], buffer.FirstRow + face);
			}

			Profiler.EndSample();

			buffer.RecordedRange = range;
			buffer.LastCullPosition = position;
			buffer.LastCullLodOrigin = lodOrigin;
			buffer.LastCullLodScale = lodScale;
			Profiler.BeginSample("LocalShadowCullPlanes");
			UpdateLocalShadowCullPlanes(buffer);
			Profiler.EndSample();
		}

		for (var face = 0; face < viewCount; face += 1)
		{
			var view = buffer.Views[face];
			if (!view.NeedsRecord) { continue; }

		#if DEBUG
			LogLocalShadowRecord(buffer, $"face {face}");
		#endif
			RecordLocalShadowFace(buffer, face);
		}
	}

	private void RecordLocalShadowFaces(LocalShadowBuffer buffer, int cullingMask, Vector3 position, float range, float near)
	{
		Profiler.BeginSample("LocalShadowRerecord");
		buffer.RecordedVersion = localShadowRecordingVersion;
		buffer.RecordedCullingMask = cullingMask;
		buffer.RecordedPosition = position;
		buffer.RecordedRange = range;
		buffer.RecordedNear = near;
		buffer.LastCullPosition = position;
		buffer.LastCullLodOrigin = cameraLodParameters;
		buffer.LastCullLodScale = cameraLodParameters.w;
		UpdateLocalShadowCullPlanes(buffer);
		if (buffer.IsPoint)
		{
			buffer.Buffer.Clear();
			if (multiDrawActive)
			{
				RecordMultiDrawBarriers(buffer.Buffer);
			}
		}

		for (var face = 0; face < buffer.ViewCount; face += 1)
		{
			var view = buffer.Views[face];
			CollectDrawKeys(buffer.FirstRow + face, view.RecordedDraws);
			RecordLocalShadowFace(buffer, face);
		}

		Profiler.EndSample();
	}

	private bool TryUniteLocalShadowFace(LocalShadowView view, int viewIndex)
	{
		var culled = localShadowCulledDrawsScratch;
		CollectDrawKeys(viewIndex, culled);
		var recorded = view.RecordedDraws;
		if (recorded.ContainsSorted(culled)) { return false; }

		recorded.UnionSorted(culled, localShadowUnionDrawsScratch);
		var limit = LocalShadowRecordingGrowthLimit * Mathf.Max(culled.Count, LocalShadowRecordingMinimumLimit);
		// Past the limit, the recording resets to this frame's draws, so it stays
		// within a small multiple of them.
		if (localShadowUnionDrawsScratch.Count <= limit)
		{
			view.RecordedDraws = localShadowUnionDrawsScratch;
			localShadowUnionDrawsScratch = recorded;
		}
		else
		{
			view.RecordedDraws = culled;
			localShadowCulledDrawsScratch = recorded;
		}

		return true;
	}

	// Each point light face's frustum at LastCullPosition, padded; see CollectShadowedLights.
	private void UpdateLocalShadowCullPlanes(LocalShadowBuffer buffer)
	{
		if (!buffer.IsPoint) { return; }

		var light = buffer.Light;
		for (var face = 0; face < PointShadowFaceCount; face += 1)
		{
			var view = IndirectView.Perspective(
				buffer.LastCullPosition,
				PointShadowFaceRotations[face],
				PointShadowFaceFieldOfView,
				GetLocalShadowCullNearPlane(light),
				light.range,
				0f);
			GeometryUtility.CalculateFrustumPlanes(view.CullingMatrix, localShadowPlanesScratch);
			var planes = buffer.Views[face].LastCullPlanes;
			for (var index = 0; index < planes.Length; index += 1)
			{
				var plane = localShadowPlanesScratch[index];
				plane.distance += PointShadowCullPadding + LocalShadowMoveMargin;
				planes[index] = plane;
			}
		}
	}

	// Records the face's buffer: a spot light's, or a point light face's,
	// which binds the face and its matrices itself.
	private void RecordLocalShadowFace(LocalShadowBuffer buffer, int face)
	{
		Profiler.BeginSample("LocalShadowFaceRecord");
		var view = buffer.Views[face];
		view.NeedsRecord = false;
		var viewIndex = buffer.FirstRow + face;
		var commandBuffer = buffer.GetFaceBuffer(face);
		commandBuffer.Clear();
		var lightOrigin = Vector4.zero;
		if (buffer.IsPoint)
		{
			var position = buffer.RecordedPosition;
			lightOrigin = new Vector4(position.x, position.y, position.z, 1f);
			commandBuffer.SetRenderTarget(
				new RenderTargetIdentifier(BuiltinRenderTextureType.CurrentActive, 0, PointShadowFaces[face]));
			commandBuffer.SetViewProjectionMatrices(
				Matrix4x4.TRS(position, PointShadowFaceDrawRotations[face], PointShadowFaceDrawScale).inverse,
				Matrix4x4.Perspective(90f, 1f, buffer.RecordedNear, buffer.RecordedRange));
		}
		else if (multiDrawActive)
		{
			RecordMultiDrawBarriers(commandBuffer);
		}

		// Unity sets its caster depth bias only inside the shadow job, after this
		// buffer runs; without it the indirect casters shadow themselves.
		commandBuffer.SetGlobalDepthBias(LocalShadowDepthBias, LocalShadowSlopeDepthBias);
		if (multiDrawActive)
		{
			RecordMultiDraws(commandBuffer, view.MultiDraw, viewIndex, view.RecordedDraws, lightOrigin);
		}

		RecordLocalShadowViewDraws(commandBuffer, viewIndex, view.RecordedDraws, lightOrigin);
		commandBuffer.SetGlobalDepthBias(0f, 0f);
		Profiler.EndSample();
	}

	private void NoteLocalShadowCasterChange(RuntimeBatch runtimeBatch, float3 boundsMinimum, float3 boundsMaximum)
	{
		if (localShadowBuffers.Count == 0 || localShadowCasterChangesOverflowed || !runtimeBatch.ShadowEligible)
		{
			return;
		}

		var bounds = new Bounds();
		bounds.SetMinMax(boundsMinimum, boundsMaximum);
		var isGroup = multiDrawActive && runtimeBatch.MultiDrawCaster;
		var key = isGroup ? ~runtimeBatch.MultiDrawGroup : runtimeBatch.Index;
		var insertIndex = localShadowCasterChanges.Count;
		if (isGroup)
		{
			// A group has one change, with the union of its casters' bounds. The
			// group changes come first.
			insertIndex = 0;
			while (insertIndex < localShadowCasterChanges.Count && localShadowCasterChanges[insertIndex].Key < 0)
			{
				var change = localShadowCasterChanges[insertIndex];
				if (change.Key == key)
				{
					change.Bounds.Encapsulate(bounds);
					localShadowCasterChanges[insertIndex] = change;
					return;
				}

				insertIndex += 1;
			}
		}

		if (localShadowCasterChanges.Count == MaxLocalShadowCasterChanges)
		{
			localShadowCasterChanges.Clear();
			localShadowCasterChangesOverflowed = true;
			return;
		}

		localShadowCasterChanges.Insert(insertIndex, (bounds, key));
	}

	private void ApplyLocalShadowCasterChanges()
	{
		if (localShadowCasterChanges.Count == 0 && !localShadowCasterChangesOverflowed)
		{
			return;
		}

		foreach (var buffer in localShadowBuffers)
		{
			// A recording of another version records every face anyway.
			if (buffer.RecordedVersion != localShadowRecordingVersion) { continue; }

			if (localShadowCasterChangesOverflowed)
			{
				buffer.RecordedVersion = -1;
				continue;
			}

			var reach = buffer.RecordedRange + LocalShadowMoveMargin + PointShadowCullPadding;
			foreach (var (bounds, key) in localShadowCasterChanges)
			{
				// A group's draws apply whatever the layers of its batches.
				if (bounds.SqrDistance(buffer.LastCullPosition) > reach * reach ||
				    (key >= 0 && (buffer.RecordedCullingMask & (1 << runtimeBatches[key].ShadowRenderParams.layer)) == 0))
				{
					continue;
				}

				for (var face = 0; face < buffer.ViewCount; face += 1)
				{
					var view = buffer.Views[face];
					if (buffer.IsPoint && !GeometryUtility.TestPlanesAABB(view.LastCullPlanes, bounds)) { continue; }

					var index = view.RecordedDraws.BinarySearch(key);
					if (index >= 0) { continue; }

					view.RecordedDraws.Insert(~index, key);
					view.NeedsRecord = true;
				}
			}
		}

		localShadowCasterChanges.Clear();
		localShadowCasterChangesOverflowed = false;
	}

	// lightOrigin is a point light face's _VPOShadowLightOrigin, or zero. The
	// view's properties are shared with other draws of the view index, and a
	// recorded draw keeps a copy, so it is reset after each.
	private void RecordLocalShadowViewDraws(
		CommandBuffer commandBuffer,
		int viewIndex,
		List<int> draws,
		Vector4 lightOrigin)
	{
		foreach (var batchIndex in draws)
		{
			// The multi-draw groups come first and record in RecordMultiDraws.
			if (batchIndex < 0) { continue; }

			var runtimeBatch = runtimeBatches[batchIndex];
			var properties = GetViewMaterialProperties(runtimeBatch, viewIndex);
			properties.SetVector(ShadowLightOriginId, lightOrigin);
			commandBuffer.DrawMeshInstancedIndirect(
				runtimeBatch.Mesh,
				runtimeBatch.SubMeshIndex,
				runtimeBatch.ShadowRenderParams.material,
				runtimeBatch.ShadowCasterPass,
				indirectArgumentsBuffer,
				(viewIndex * runtimeBatches.Count + batchIndex) * GraphicsBuffer.IndirectDrawIndexedArgs.size,
				properties);
			properties.SetVector(ShadowLightOriginId, Vector4.zero);
		}
	}

	// Unity clamps the near plane to 0.1 or 1% of the range, whichever is lower.
	private static float GetLocalShadowNearPlane(Light light)
	{
		return Mathf.Max(light.shadowNearPlane, Mathf.Min(0.1f, light.range * 0.01f));
	}

	// The near plane the light's views cull with: at or before Unity's, so the
	// culls keep every caster Unity's shadow map can hold.
	private static float GetLocalShadowCullNearPlane(Light light)
	{
		return Mathf.Max(0.01f, light.shadowNearPlane);
	}

	// Unity skips the shadow map of a light, or a cube face, it finds no
	// casters for, and with them the command buffers that draw the indirect
	// casters. One empty draw over each light's range keeps them all.
	private void SubmitLocalShadowPlaceholders(Camera camera)
	{
		foreach (var buffer in visibleLocalShadowBuffers)
		{
			// A light none of whose views sees a caster has no shadow map to keep.
			var batchIndex = -1;
			for (var row = buffer.FirstRow; row < buffer.FirstRow + buffer.ViewCount && batchIndex < 0; row += 1)
			{
				batchIndex = GetRowBounds(row).BatchIndex;
			}

			if (batchIndex < 0) { continue; }

			// Past the near plane on every side, but small enough to stay out of
			// most other lights' shadow maps.
			var light = buffer.Light;
			SubmitEmptyShadowDraw(
				camera,
				runtimeBatches[batchIndex],
				new Bounds(
					light.transform.position,
					Vector3.one * (GetLocalShadowCullNearPlane(light) * 2f + 0.5f)));
		}
	}

	private GraphicsBuffer GetEmptyShadowArgumentsBuffer()
	{
		if (emptyShadowArgumentsBuffer == null)
		{
			emptyShadowArgumentsBuffer = new GraphicsBuffer(
				GraphicsBuffer.Target.IndirectArguments,
				1,
				GraphicsBuffer.IndirectDrawIndexedArgs.size);
			emptyShadowArgumentsBuffer.SetData(new GraphicsBuffer.IndirectDrawIndexedArgs[1]);
		}

		return emptyShadowArgumentsBuffer;
	}

	// Takes the buffer off its light; the light keeps its rows.
	private static void DetachLocalShadowBuffer(LocalShadowBuffer buffer)
	{
		if (!buffer.Attached) { return; }

		var light = buffer.Light;
		if (light)
		{
			var lightEvent = buffer.IsPoint ? LightEvent.AfterShadowMap : LightEvent.BeforeShadowMapPass;
			light.RemoveCommandBuffer(lightEvent, buffer.Buffer);
			if (buffer.IsPoint)
			{
				foreach (var faceBuffer in buffer.FaceBuffers)
				{
					light.RemoveCommandBuffer(lightEvent, faceBuffer);
				}
			}
		}

		foreach (var faceBuffer in buffer.FaceBuffers)
		{
			faceBuffer?.Clear();
		}

		buffer.Attached = false;
		buffer.Buffer.Clear();
		buffer.RecordedVersion = -1;
	}

	private void DisposeLocalShadowBuffers()
	{
		ReleaseLocalShadowBuffers();
		foreach (var buffer in freeLocalShadowBuffers)
		{
			buffer.Buffer.Release();
			foreach (var faceBuffer in buffer.FaceBuffers)
			{
				faceBuffer?.Release();
			}

			foreach (var view in buffer.Views)
			{
				ReleaseMultiDrawPass(view.MultiDraw);
			}
		}

		freeLocalShadowBuffers.Clear();
	}
}