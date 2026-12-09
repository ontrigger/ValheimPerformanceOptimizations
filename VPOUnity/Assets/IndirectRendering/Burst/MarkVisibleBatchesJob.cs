using System;
using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace IndirectRendering.Burst
{
	[StructLayout(LayoutKind.Sequential)]
	public struct BatchCullCell
	{
		public float3 Center;
		public float3 Extents;
		public int EntryStart;
		public int EntryCount;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct BatchCullEntry
	{
		public int BatchIndex;
		public int InstanceCount;
		public float MinimumStartDistance;
		public float MaximumEndDistance;
		// The batch's instance bounds within the cell, without the LOD
		// reference points the cell bounds include.
		public float3 BoundsMinimum;
		public float3 BoundsMaximum;
	}

	[Flags]
	public enum BatchCullFlags : byte
	{
		None = 0,
		ShadowCaster = 1,
		MultiDrawCaster = 2,
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct BatchCullView
	{
		// xyz center, w radius; w <= 0 disables the test.
		public float4 Sphere;
		public float3 LodOrigin;
		public float LodScale;
		public int PlaneStart;
		public int PlaneCount;
		// The view's draws go in row Row of the outputs.
		public int Row;
		public BatchCullFlags RequiredFlags;
		public BatchCullFlags ExcludedFlags;
		public float LodPadding;
		public int CullingMask;
	}

	/// <summary>
	/// A batch to submit and the bounds of its instances that a view sees.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct BatchDraw
	{
		public Bounds Bounds;
		// -1 for row bounds with no batches.
		public int BatchIndex;
	}

	/// <summary>
	/// For each view, finds the batches with instances in a cell that passes
	/// the view's inward-facing planes, its sphere and the batch's LOD
	/// distances scaled by LodScale from LodOrigin, widened by LodPadding, with
	/// the bounds of the batch's entries that pass.
	/// </summary>
	[BurstCompile]
	public struct MarkVisibleBatchesJob : IJobParallelFor
	{
		[ReadOnly] public NativeArray<BatchCullCell> Cells;
		[ReadOnly] public NativeArray<BatchCullEntry> Entries;
		[ReadOnly] public NativeArray<BatchCullView> Views;
		[ReadOnly] public NativeArray<float4> Planes;
		[ReadOnly] public NativeArray<BatchCullFlags> BatchFlags;
		[ReadOnly] public NativeArray<int> BatchGroups;
		[ReadOnly] public NativeArray<int> BatchLayerBits;
		[ReadOnly] public int CellCount;
		[ReadOnly] public int BatchCount;
		[ReadOnly] public int GroupCount;

		// Views write disjoint rows.
		[NativeDisableParallelForRestriction] public NativeArray<BatchDraw> Draws;
		[NativeDisableParallelForRestriction] public NativeArray<int> DrawCounts;
		// Row r's keys start at r * BatchCount; each group's key replaces at least
		// one batch's, so they fit.
		[NativeDisableParallelForRestriction] public NativeArray<int> Keys;
		[NativeDisableParallelForRestriction] public NativeArray<int> KeyCounts;
		// Row r's per-group counts start at r * GroupCount.
		[NativeDisableParallelForRestriction] public NativeArray<int> GroupCounts;
		[NativeDisableParallelForRestriction] public NativeArray<BatchDraw> RowBounds;

		public void Execute(int viewIndex)
		{
			var view = Views[viewIndex];
			// A batch no entry passes keeps a minimum above its maximum.
			var boundsMinimum = new NativeArray<float3>(BatchCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			var boundsMaximum = new NativeArray<float3>(BatchCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			for (var batchIndex = 0; batchIndex < BatchCount; batchIndex += 1)
			{
				boundsMinimum[batchIndex] = float.MaxValue;
				boundsMaximum[batchIndex] = -float.MaxValue;
			}

			var sphereCenter = view.Sphere.xyz;
			var sphereRadiusSquared = view.Sphere.w * view.Sphere.w;
			for (var cellIndex = 0; cellIndex < CellCount; cellIndex += 1)
			{
				var cell = Cells[cellIndex];
				if (!IntersectsView(view, sphereCenter, sphereRadiusSquared, cell.Center, cell.Extents))
				{
					continue;
				}

				var offsetToCenter = math.abs(cell.Center - view.LodOrigin);
				var minimumDistance = math.length(math.max(offsetToCenter - cell.Extents, 0f)) - view.LodPadding;
				var maximumDistance = math.length(offsetToCenter + cell.Extents) + view.LodPadding;
				var entryEnd = cell.EntryStart + cell.EntryCount;
				for (var entryIndex = cell.EntryStart; entryIndex < entryEnd; entryIndex += 1)
				{
					var entry = Entries[entryIndex];
					// float.MaxValue scales (LOD0 only) overflow to infinity,
					// which keeps start distances above zero out of range.
					if (minimumDistance >= entry.MaximumEndDistance * view.LodScale ||
					    maximumDistance < entry.MinimumStartDistance * view.LodScale)
					{
						continue;
					}

					var entryCenter = (entry.BoundsMinimum + entry.BoundsMaximum) * 0.5f;
					var entryExtents = (entry.BoundsMaximum - entry.BoundsMinimum) * 0.5f;
					if (!IntersectsView(view, sphereCenter, sphereRadiusSquared, entryCenter, entryExtents))
					{
						continue;
					}

					var batch = entry.BatchIndex;
					boundsMinimum[batch] = math.min(boundsMinimum[batch], entry.BoundsMinimum);
					boundsMaximum[batch] = math.max(boundsMaximum[batch], entry.BoundsMaximum);
				}
			}

			var rowStart = view.Row * BatchCount;
			var drawCount = 0;
			var firstBatch = -1;
			var rowMinimum = new float3(float.MaxValue);
			var rowMaximum = new float3(-float.MaxValue);
			var groupStart = view.Row * GroupCount;
			for (var group = 0; group < GroupCount; group += 1)
			{
				GroupCounts[groupStart + group] = 0;
			}

			for (var batchIndex = 0; batchIndex < BatchCount; batchIndex += 1)
			{
				var minimum = boundsMinimum[batchIndex];
				var maximum = boundsMaximum[batchIndex];
				var flags = BatchFlags[batchIndex];
				if (minimum.x > maximum.x || (flags & view.RequiredFlags) != view.RequiredFlags)
				{
					continue;
				}

				firstBatch = firstBatch < 0 ? batchIndex : firstBatch;
				rowMinimum = math.min(rowMinimum, minimum);
				rowMaximum = math.max(rowMaximum, maximum);
				if ((flags & view.ExcludedFlags) != 0)
				{
					var group = BatchGroups[batchIndex];
					if (group >= 0)
					{
						GroupCounts[groupStart + group] += 1;
					}

					continue;
				}

				Draws[rowStart + drawCount] = new BatchDraw
				{
					Bounds = ToBounds(minimum, maximum), BatchIndex = batchIndex,
				};
				drawCount += 1;
			}

			// ~group falls as group rises, so descending groups are ascending keys,
			// all below the batch indices.
			var keyCount = 0;
			for (var group = GroupCount - 1; group >= 0; group -= 1)
			{
				if (GroupCounts[groupStart + group] != 0)
				{
					Keys[rowStart + keyCount] = ~group;
					keyCount += 1;
				}
			}

			for (var index = 0; index < drawCount; index += 1)
			{
				var drawnBatch = Draws[rowStart + index].BatchIndex;
				if ((view.CullingMask & BatchLayerBits[drawnBatch]) != 0)
				{
					Keys[rowStart + keyCount] = drawnBatch;
					keyCount += 1;
				}
			}

			DrawCounts[view.Row] = drawCount;
			KeyCounts[view.Row] = keyCount;
			RowBounds[view.Row] = new BatchDraw
			{
				Bounds = firstBatch < 0 ? default : ToBounds(rowMinimum, rowMaximum), BatchIndex = firstBatch,
			};
		}

		private static Bounds ToBounds(float3 minimum, float3 maximum)
		{
			return new Bounds((minimum + maximum) * 0.5f, maximum - minimum);
		}

		private bool IntersectsView(
			BatchCullView view,
			float3 sphereCenter,
			float sphereRadiusSquared,
			float3 center,
			float3 extents)
		{
			var minimumOffset = math.max(math.abs(center - sphereCenter) - extents, 0f);
			if (view.Sphere.w > 0f && math.lengthsq(minimumOffset) > sphereRadiusSquared)
			{
				return false;
			}

			return IntersectsPlanes(center, extents, view.PlaneStart, view.PlaneCount);
		}

		private bool IntersectsPlanes(float3 center, float3 extents, int planeStart, int planeCount)
		{
			var planeEnd = planeStart + planeCount;
			for (var planeIndex = planeStart; planeIndex < planeEnd; planeIndex += 1)
			{
				var plane = Planes[planeIndex];
				var radius = math.dot(math.abs(plane.xyz), extents);
				if (math.dot(plane.xyz, center) + plane.w < -radius)
				{
					return false;
				}
			}

			return true;
		}
	}
}
