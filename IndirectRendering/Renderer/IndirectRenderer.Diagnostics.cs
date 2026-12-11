using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using IndirectRendering.Extensions;
using Debug = UnityEngine.Debug;

namespace IndirectRendering;

public sealed partial class IndirectRenderer
{
	private const int DiagnosticsFrameInterval = 300;

#if DEBUG
	private int rerecordLogWindowFrame;
	private int rerecordLogsInWindow;

	// Logs up to 20 of a light's recordings per 300 frames, with what made
	// it record; see RecordLocalShadowDraws.
	private void LogLocalShadowRecord(LocalShadowBuffer buffer, string reason)
	{
		if (Time.frameCount >= rerecordLogWindowFrame + DiagnosticsFrameInterval)
		{
			rerecordLogWindowFrame = Time.frameCount;
			rerecordLogsInWindow = 0;
		}

		if (rerecordLogsInWindow >= 20) { return; }

		rerecordLogsInWindow += 1;
		var light = buffer.Light;
		Debug.Log(
			$"IndirectRenderer local shadow record: frame={Time.frameCount}, light={light.name} " +
			$"({light.type}, id {light.GetInstanceID()}, pos {light.transform.position:F2}): {reason}");
	}

	private string DescribeFullLocalShadowRecord(
		LocalShadowBuffer buffer,
		int cullingMask,
		float range,
		float near)
	{
		var reasons = new System.Text.StringBuilder("all faces:");
		if (buffer.RecordedVersion != localShadowRecordingVersion)
		{
			reasons.Append($" version {buffer.RecordedVersion}->{localShadowRecordingVersion}");
		}

		if (buffer.RecordedCullingMask != cullingMask)
		{
			reasons.Append($" mask {buffer.RecordedCullingMask}->{cullingMask}");
		}

		if (buffer.RecordedRange != range)
		{
			reasons.Append($" range {buffer.RecordedRange:R}->{range:R}");
		}

		if (buffer.RecordedNear != near)
		{
			reasons.Append($" near {buffer.RecordedNear:R}->{near:R}");
		}

		return reasons.ToString();
	}
#endif
	private int nextTopologyValidationFrame = DiagnosticsFrameInterval;
	private int nextVisibleRangeValidationFrame = DiagnosticsFrameInterval;

	[Conditional("DEBUG")]
	private void ValidateVisibleRangesPeriodically()
	{
		if (Time.frameCount < nextVisibleRangeValidationFrame) { return; }

		nextVisibleRangeValidationFrame = Time.frameCount + DiagnosticsFrameInterval;
		var batchCount = runtimeBatches.Count;
		var rowCount = Mathf.Min(viewRowCount, allocatedViewCapacity);
		if (indirectArgumentsBuffer == null || batchCount == 0 || rowCount == 0) { return; }

		var arguments = new uint[rowCount * batchCount * IndirectArgumentWordCount];
		indirectArgumentsBuffer.GetData(arguments, 0, 0, arguments.Length);
		var overflowCount = 0;
		var details = new System.Text.StringBuilder();
		// With occlusion the camera's row is culled by a command buffer that runs
		// after this, so it still holds last frame's counts against this frame's layout.
		var firstRow = occlusionActive ? 1 : 0;
		for (var row = firstRow; row < rowCount; row += 1)
		{
			for (var batchIndex = 0; batchIndex < batchCount; batchIndex += 1)
			{
				var count = arguments[(row * batchCount + batchIndex) * IndirectArgumentWordCount + 1];
				var runtimeBatch = runtimeBatches[batchIndex];
				if (count <= runtimeBatch.VisibleCapacity) { continue; }

				overflowCount += 1;
				if (overflowCount > 12) { continue; }

				details.Append(
					$" row{row}/batch{batchIndex} ({(runtimeBatch.Mesh ? runtimeBatch.Mesh.name : "null")}): " +
					$"count={count} capacity={runtimeBatch.VisibleCapacity} registered={runtimeBatch.RegisteredInstanceCount};");
			}
		}

		Debug.Assert(
			overflowCount == 0,
			$"IndirectRenderer visible-range overflows: frame={Time.frameCount}, rows={rowCount}, " +
			$"batches={batchCount}, overflowingDraws={overflowCount},{details}");
	}

	[Conditional("DEBUG")]
	private static void ValidateShadowBufferStrides()
	{
		Debug.Assert(Marshal.SizeOf<BatchData>() == 36, "Batch data stride must be 36 bytes.");
		Debug.Assert(Marshal.SizeOf<ShadowCullParameters>() == 36, "Shadow parameter stride must be 36 bytes.");
		Debug.Assert(Marshal.SizeOf<ShadowReceiverMap.DepthTile>() == 16, "Shadow depth tile stride must be 16 bytes.");
		Debug.Assert(Marshal.SizeOf<ViewData>() == 140, "View data stride must be 140 bytes.");
		Debug.Assert(
			Marshal.SizeOf<ShadowReceiverMap.Parameters>() == 160,
			"Shadow receiver parameter stride must be 160 bytes.");
		Debug.Assert(IndirectArgumentWordCount == 5, "Indirect indexed draw arguments must contain five uints.");
	}

	[Conditional("DEBUG")]
	private void ValidateBatchesPeriodically()
	{
		if (Time.frameCount < nextTopologyValidationFrame)
		{
			return;
		}

		nextTopologyValidationFrame = Time.frameCount + DiagnosticsFrameInterval;
		Debug.Assert(
			runtimeBatches.Count <= BatchDefinitions.Count,
			"Runtime batches outnumber the batch definitions.");
		var registeredInstanceCount = 0;
		for (var batchIndex = 0; batchIndex < runtimeBatches.Count; batchIndex += 1)
		{
			var runtimeBatch = runtimeBatches[batchIndex];
			Debug.Assert(runtimeBatch.Index == batchIndex, "Runtime batch index is stale.");
			registeredInstanceCount += runtimeBatch.RegisteredInstanceCount;
		}

		Debug.Assert(
			instanceSlots.LiveCount == registeredInstanceCount,
			"Live instance slots do not match the registered batch instances.");
	}

	[Conditional("DEBUG")]
	private static void ValidateShadowSubmission(Bounds bounds)
	{
		Debug.Assert(
			bounds.center.IsFinite() && bounds.extents.IsFinite() && bounds.extents.x >= 0f &&
			bounds.extents.y >= 0f && bounds.extents.z >= 0f,
			"Unity-managed shadow batch has invalid world bounds.");
	}
}