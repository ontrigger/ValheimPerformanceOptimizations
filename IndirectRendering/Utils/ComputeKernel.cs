using UnityEngine;
using UnityEngine.Rendering;

namespace IndirectRendering
{
	internal readonly struct ComputeKernel(ComputeShader shader, int kernel, CommandBuffer commandBuffer = null)
	{
		internal void SetBuffer(int id, GraphicsBuffer buffer)
		{
			if (commandBuffer != null) { commandBuffer.SetComputeBufferParam(shader, kernel, id, buffer); }
			else { shader.SetBuffer(kernel, id, buffer); }
		}

		internal void SetInt(int id, int value)
		{
			if (commandBuffer != null) { commandBuffer.SetComputeIntParam(shader, id, value); }
			else { shader.SetInt(id, value); }
		}

		internal void SetFloat(int id, float value)
		{
			if (commandBuffer != null) { commandBuffer.SetComputeFloatParam(shader, id, value); }
			else { shader.SetFloat(id, value); }
		}

		internal void SetVector(int id, Vector4 value)
		{
			if (commandBuffer != null) { commandBuffer.SetComputeVectorParam(shader, id, value); }
			else { shader.SetVector(id, value); }
		}

		internal void SetMatrix(int id, Matrix4x4 value)
		{
			if (commandBuffer != null) { commandBuffer.SetComputeMatrixParam(shader, id, value); }
			else { shader.SetMatrix(id, value); }
		}

		internal void Dispatch(int groupsX, int groupsY = 1)
		{
			if (commandBuffer != null) { commandBuffer.DispatchCompute(shader, kernel, groupsX, groupsY, 1); }
			else { shader.Dispatch(kernel, groupsX, groupsY, 1); }
		}

		/// <summary>One thread per item, spread over X and Y; see ComputeDispatch.</summary>
		internal void DispatchThreads(int threadCount, int groupSize)
		{
			DispatchGroups(ComputeDispatch.GetThreadGroupCount(threadCount, groupSize));
		}

		internal void DispatchGroups(int groupCount)
		{
			ComputeDispatch.GetDimensions(groupCount, out var dispatchX, out var dispatchY);
			Dispatch(dispatchX, dispatchY);
		}
	}
}
