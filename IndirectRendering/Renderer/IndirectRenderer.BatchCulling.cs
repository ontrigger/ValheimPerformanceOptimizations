using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using IndirectRendering.Burst;
using IndirectRendering.Extensions;

namespace IndirectRendering;

public sealed partial class IndirectRenderer
{
	// Row 0 of the draws is the camera and row 1 the directional shadow
	// volume; view i's row is FixedViewCount + i, so rows index like the draws.
	private const int DirectionalShadowCullRow = 1;

	private BatchCellGrid batchCells;

	private NativeArray<BatchCullView> batchCullViews;
	private NativeArray<float4> batchCullPlanes;
	private NativeArray<BatchCullFlags> batchCullFlags;
	private BatchCullFlags[] batchCullFlagsSource = [];
	// Per batch: its multi-draw group, which the views that leave it out of
	// their draws draw it in; -1 for none.
	private NativeArray<int> batchCullGroups;
	private int[] batchCullGroupsSource = [];
	private NativeArray<int> batchCullLayerBits;
	private int[] batchCullLayerBitsSource = [];
	private int batchCullGroupCount;
	// The lowest batch whose flags changed or that was added since the last
	// upload; see MarkBatchCullFlagsDirty.
	private int batchCullFlagsDirtyStart;
	private NativeArray<BatchDraw> batchDraws;
	private NativeArray<int> batchDrawCounts;
	private NativeArray<int> batchKeys;
	private NativeArray<int> batchKeyCounts;
	private NativeArray<int> batchGroupCounts;
	private NativeArray<BatchDraw> rowBounds;
	private JobHandle batchCullHandle;
	private bool batchCullScheduled;
	// Zero when this frame's batches were not culled, so nothing draws;
	// batches added after the cull have no draws this frame.
	private int culledBatchCount;
	private int culledRowCount;
	private int culledGroupCount;
	private BatchDraw[] viewDrawsScratch = [];

	/// <summary>
	/// Starts culling the batches for the camera, the directional shadows and
	/// the collected views, or with viewsOnly, the collected views alone. Call
	/// after the views are collected. While multiDrawActive, the directional shadows
	/// and the shadowed lights' views leave their multi-draw casters out of
	/// their draws; see TryPrepareMultiDrawCasters. The directional shadows'
	/// and the shadowed lights' draw keys are on the layers of their lights'
	/// culling masks.
	/// </summary>
	private void ScheduleBatchCull(bool viewsOnly = false)
	{
		CompleteBatchCull();
		culledBatchCount = 0;
		var batchCount = runtimeBatches.Count;
		if (batchCount == 0)
		{
			return;
		}

		var fixedCullViewCount = viewsOnly ? 0 : 2;
		var cullViewCount = fixedCullViewCount + views.Count;
		var rowCount = viewRowCount;
		batchCullViews.EnsureCapacity(cullViewCount);
		batchCullPlanes.EnsureCapacity(cameraFrustumPlanes.Length + DirectionalShadowVolume.MaxPlanes + views.Count * 6);
		batchDraws.EnsureCapacity(rowCount * batchCount);
		batchDrawCounts.EnsureCapacity(rowCount);
		batchKeys.EnsureCapacity(rowCount * batchCount);
		batchKeyCounts.EnsureCapacity(rowCount);
		rowBounds.EnsureCapacity(rowCount);
		UploadBatchCullFlags(batchCount);
		batchGroupCounts.EnsureCapacity(rowCount * batchCullGroupCount);
		for (var row = 0; row < rowCount; row += 1)
		{
			batchDrawCounts[row] = 0;
			rowBounds[row] = new BatchDraw { BatchIndex = -1 };
		}

		var excludedFlags = multiDrawActive ? BatchCullFlags.MultiDrawCaster : BatchCullFlags.None;
		var lodOrigin = (Vector3)cameraLodParameters;
		var lodScale = cameraLodParameters.w;
		var planeCount = 0;
		if (!viewsOnly)
		{
			batchCullViews[0] = CreateCullView(
				cameraFrustumPlanes, cameraFrustumPlanes.Length, lodOrigin, lodScale, 0, 0, 0, -1, ref planeCount);
			batchCullViews[1] = CreateCullView(
				shadowVolume.Planes, shadowVolume.PlaneCount, lodOrigin, lodScale, DirectionalShadowCullRow,
				BatchCullFlags.ShadowCaster, excludedFlags, directionalCullingMask, ref planeCount);
		}

		for (var index = 0; index < views.Count; index += 1)
		{
			var view = views[index];
			var viewPlaneCount = view.HasFrustum && !view.BatchCullSphereOnly ? ViewPlaneCount : 0;
			for (var plane = 0; plane < viewPlaneCount; plane += 1)
			{
				var frustumPlane = viewFrustumPlanes[index * ViewPlaneCount + plane];
				frustumPlane.w += view.CullPadding;
				batchCullPlanes[planeCount + plane] = frustumPlane;
			}

			var sphere = view.Sphere;
			if (sphere.w > 0f)
			{
				sphere.w += view.CullPadding;
			}

			var isShadowedLight = !viewsOnly && index < shadowedLightViewMasks.Count;
			batchCullViews[fixedCullViewCount + index] = new BatchCullView
			{
				Sphere = sphere, LodOrigin = view.LodOrigin, LodScale = view.LodScale, LodPadding = view.LodPadding,
				PlaneStart = planeCount, PlaneCount = viewPlaneCount, Row = viewRows[index],
				RequiredFlags = view.ShadowCastersOnly ? BatchCullFlags.ShadowCaster : BatchCullFlags.None,
				ExcludedFlags = isShadowedLight ? excludedFlags : BatchCullFlags.None,
				CullingMask = isShadowedLight ? shadowedLightViewMasks[index] : -1,
			};
			planeCount += viewPlaneCount;
		}

		batchCells.Pack(out var cells, out var entries);
		batchCullHandle = new MarkVisibleBatchesJob
		{
			Cells = cells, Entries = entries, Views = batchCullViews, Planes = batchCullPlanes,
			BatchFlags = batchCullFlags, BatchGroups = batchCullGroups, BatchLayerBits = batchCullLayerBits, CellCount = batchCells.CellCount,
			BatchCount = batchCount, GroupCount = batchCullGroupCount, Draws = batchDraws,
			DrawCounts = batchDrawCounts, Keys = batchKeys, KeyCounts = batchKeyCounts,
			GroupCounts = batchGroupCounts, RowBounds = rowBounds,
		}.Schedule(cullViewCount, 1);
		JobHandle.ScheduleBatchedJobs();
		batchCullScheduled = true;
		culledBatchCount = batchCount;
		culledRowCount = rowCount;
		culledGroupCount = batchCullGroupCount;
	}

	private void MarkBatchCullFlagsDirty(int batchIndex)
	{
		batchCullFlagsDirtyStart = Mathf.Min(batchCullFlagsDirtyStart, batchIndex);
	}

	private void UploadBatchCullFlags(int batchCount)
	{
		var start = batchCullFlagsDirtyStart;
		if (!batchCullFlags.IsCreated || batchCullFlags.Length < batchCount)
		{
			start = 0;
			batchCullFlags.EnsureCapacity(batchCount);
			batchCullGroups.EnsureCapacity(batchCount);
			batchCullLayerBits.EnsureCapacity(batchCount);
		}

		if (start >= batchCount) { return; }

		if (batchCullFlagsSource.Length < batchCount)
		{
			Array.Resize(ref batchCullFlagsSource, Mathf.NextPowerOfTwo(batchCount));
			Array.Resize(ref batchCullGroupsSource, batchCullFlagsSource.Length);
			Array.Resize(ref batchCullLayerBitsSource, batchCullFlagsSource.Length);
		}

		for (var batchIndex = start; batchIndex < batchCount; batchIndex += 1)
		{
			var runtimeBatch = runtimeBatches[batchIndex];
			batchCullFlagsSource[batchIndex] =
				(runtimeBatch.ShadowEligible ? BatchCullFlags.ShadowCaster : BatchCullFlags.None) |
				(runtimeBatch.MultiDrawCaster ? BatchCullFlags.MultiDrawCaster : BatchCullFlags.None);
			var group = runtimeBatch.MultiDrawCaster ? runtimeBatch.MultiDrawGroup : -1;
			batchCullGroupsSource[batchIndex] = group;
			batchCullLayerBitsSource[batchIndex] = 1 << runtimeBatch.ShadowRenderParams.layer;
			batchCullGroupCount = Mathf.Max(batchCullGroupCount, group + 1);
		}

		NativeArray<BatchCullFlags>.Copy(batchCullFlagsSource, start, batchCullFlags, start, batchCount - start);
		NativeArray<int>.Copy(batchCullGroupsSource, start, batchCullGroups, start, batchCount - start);
		NativeArray<int>.Copy(batchCullLayerBitsSource, start, batchCullLayerBits, start, batchCount - start);
		batchCullFlagsDirtyStart = batchCount;
	}

	private BatchCullView CreateCullView(
		Plane[] planes,
		int planeCount,
		Vector3 lodOrigin,
		float lodScale,
		int row,
		BatchCullFlags requiredFlags,
		BatchCullFlags excludedFlags,
		int cullingMask,
		ref int planeStart)
	{
		for (var index = 0; index < planeCount; index += 1)
		{
			var plane = planes[index];
			batchCullPlanes[planeStart + index] = new float4(plane.normal, plane.distance);
		}

		var view = new BatchCullView
		{
			LodOrigin = lodOrigin, LodScale = lodScale, PlaneStart = planeStart, PlaneCount = planeCount,
			Row = row, RequiredFlags = requiredFlags, ExcludedFlags = excludedFlags, CullingMask = cullingMask,
		};
		planeStart += planeCount;
		return view;
	}

	/// <summary>
	/// Waits for the batch cull; call before reading its draws.
	/// </summary>
	private void CompleteBatchCull()
	{
		if (!batchCullScheduled) { return; }

		batchCullHandle.Complete();
		batchCullScheduled = false;
	}

	/// <summary>
	/// Copies the view's draws out of the batch cull into draws, growing it,
	/// and returns their count: its batches'. Reading them one by one from
	/// managed code costs more than the copy.
	/// </summary>
	private int CopyViewDraws(int viewIndex, ref BatchDraw[] draws)
	{
		if (culledBatchCount == 0 || viewIndex >= culledRowCount) { return 0; }

		var count = batchDrawCounts[viewIndex];
		if (draws.Length < count)
		{
			draws = new BatchDraw[Mathf.NextPowerOfTwo(count)];
		}

		if (count != 0)
		{
			NativeArray<BatchDraw>.Copy(batchDraws, viewIndex * culledBatchCount, draws, 0, count);
		}

		return count;
	}

	/// <summary>
	/// Fills keys with the view's draws, in ascending order: 
	/// ~group for multi-draw groups, then normal indirect batch indices
	/// </summary>
	private void CollectDrawKeys(int viewIndex, List<int> keys)
	{
		keys.Clear();
		if (culledBatchCount == 0 || viewIndex >= culledRowCount) { return; }

		var rowStart = viewIndex * culledBatchCount;
		var keyCount = batchKeyCounts[viewIndex];
		for (var index = 0; index < keyCount; index += 1)
		{
			keys.Add(batchKeys[rowStart + index]);
		}
	}

	/// <summary>
	/// Fills countByGroup with visible batch count of each multi draw group
	///  or with each group's batch count if the batches were just added this frame.
	/// </summary>
	private void FillRowGroupCounts(int viewIndex, int[] countByGroup)
	{
		var groups = multiDrawCasters.Groups;
		var culled = culledBatchCount != 0 && viewIndex < culledRowCount;
		var rowStart = viewIndex * culledGroupCount;
		for (var group = 0; group < countByGroup.Length; group += 1)
		{
			countByGroup[group] = !culled
				? groups[group].Batches.Count
				: group < culledGroupCount
					? batchGroupCounts[rowStart + group]
					: 0;
		}
	}

	/// <summary>
	/// The union of the bounds of the view's visible batches with its required
	/// flags, whether excluded from its draws or not; BatchIndex is the first
	/// such batch, or -1 when there are none.
	/// </summary>
	private BatchDraw GetRowBounds(int viewIndex)
	{
		return culledBatchCount == 0 || viewIndex >= culledRowCount
			? new BatchDraw { BatchIndex = -1 }
			: rowBounds[viewIndex];
	}

	private void DisposeBatchCulling()
	{
		CompleteBatchCull();
		culledBatchCount = 0;
		batchCullViews.DisposeIfCreated();
		batchCullPlanes.DisposeIfCreated();
		batchCullFlags.DisposeIfCreated();
		batchCullGroups.DisposeIfCreated();
		batchCullLayerBits.DisposeIfCreated();
		batchDraws.DisposeIfCreated();
		batchDrawCounts.DisposeIfCreated();
		batchKeys.DisposeIfCreated();
		batchKeyCounts.DisposeIfCreated();
		batchGroupCounts.DisposeIfCreated();
		rowBounds.DisposeIfCreated();
		batchCells.Dispose();
	}
}