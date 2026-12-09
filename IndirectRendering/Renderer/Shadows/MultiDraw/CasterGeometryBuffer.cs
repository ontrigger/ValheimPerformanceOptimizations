using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace IndirectRendering;

/// <summary>
/// Shadow caster meshes copied into one shared vertex buffer and index buffer,
/// so casters of different meshes can share a native multi-draw. Each mesh's
/// vertices are copied once, with its indices rebased to address them.
/// </summary>
internal sealed class CasterGeometryBuffer
{
	[StructLayout(LayoutKind.Sequential)]
	private struct CasterVertex
	{
		internal Vector3 Position;
		internal Vector3 Normal;
	}

	// Parallel to CasterVertex, read only by alpha-tested and vegetation casters.
	[StructLayout(LayoutKind.Sequential)]
	private struct CasterTexcoord
	{
		internal Vector2 UV;
		internal float VertexAlpha;
		internal float UV1Y;
	}

	private const int MaxVertexStreams = 4;

	private readonly List<CasterVertex> vertices = new();
	private readonly List<CasterTexcoord> texcoords = new();
	private readonly List<int> indices = new();
	private readonly Dictionary<Mesh, int> vertexBaseByMesh = new();
	private readonly Dictionary<(Mesh, int), (int StartIndex, int IndexCount)> indexRangeByMeshAndSubMesh = new();
	private readonly List<Vector3> positionsScratch = new();
	private readonly List<Vector3> normalsScratch = new();
	private readonly List<Vector2> uvsScratch = new();
	private readonly List<Vector2> uv1Scratch = new();
	private readonly List<Color> colorsScratch = new();
	private readonly List<int> indicesScratch = new();
	private readonly byte[][] streamDataScratch = new byte[MaxVertexStreams][];
	// Index buffers read back since the last upload, shared by a mesh's submeshes.
	private readonly Dictionary<Mesh, byte[]> gpuIndexDataByMesh = new();
	private GraphicsBuffer vertexBuffer;
	private GraphicsBuffer texcoordBuffer;
	private GraphicsBuffer indexBuffer;

	internal GraphicsBuffer VertexBuffer => vertexBuffer;
	internal GraphicsBuffer TexcoordBuffer => texcoordBuffer;
	internal GraphicsBuffer IndexBuffer => indexBuffer;

	/// <summary>
	/// Adds the submesh if it is not in the shared buffers yet. Only triangle
	/// meshes with normals can be added.
	/// </summary>
	/// <returns>Whether the submesh is in the shared buffers.</returns>
	internal bool TryGetIndexRange(Mesh mesh, int subMeshIndex, out (int StartIndex, int IndexCount) indexRange)
	{
		if (indexRangeByMeshAndSubMesh.TryGetValue((mesh, subMeshIndex), out indexRange)) { return true; }

		if (mesh.GetTopology(subMeshIndex) != MeshTopology.Triangles ||
		    !mesh.HasVertexAttribute(VertexAttribute.Normal))
		{
			return false;
		}

		if (!vertexBaseByMesh.TryGetValue(mesh, out var vertexBase))
		{
			if (!TryReadVertices(mesh)) { return false; }

			vertexBase = vertices.Count;
			// Shaders read a missing UV as zero and a missing color as white.
			var hasUVs = uvsScratch.Count != 0;
			var hasUV1 = uv1Scratch.Count != 0;
			var hasColors = colorsScratch.Count != 0;
			for (var index = 0; index < positionsScratch.Count; index += 1)
			{
				vertices.Add(new CasterVertex { Position = positionsScratch[index], Normal = normalsScratch[index] });
				texcoords.Add(new CasterTexcoord
				{
					UV = hasUVs ? uvsScratch[index] : Vector2.zero,
					VertexAlpha = hasColors ? colorsScratch[index].a : 1f,
					UV1Y = hasUV1 ? uv1Scratch[index].y : 0f,
				});
			}

			vertexBaseByMesh.Add(mesh, vertexBase);
		}

		if (!TryReadIndices(mesh, subMeshIndex)) { return false; }

		indexRange = (indices.Count, indicesScratch.Count);
		foreach (var index in indicesScratch)
		{
			indices.Add(vertexBase + index);
		}

		indexRangeByMeshAndSubMesh.Add((mesh, subMeshIndex), indexRange);
		return true;
	}

	private bool TryReadVertices(Mesh mesh)
	{
		if (mesh.isReadable)
		{
			mesh.GetVertices(positionsScratch);
			mesh.GetNormals(normalsScratch);
			mesh.GetUVs(0, uvsScratch);
			mesh.GetUVs(1, uv1Scratch);
			mesh.GetColors(colorsScratch);
			return true;
		}

		positionsScratch.Clear();
		normalsScratch.Clear();
		uvsScratch.Clear();
		uv1Scratch.Clear();
		colorsScratch.Clear();
		System.Array.Clear(streamDataScratch, 0, streamDataScratch.Length);
		var vertexCount = mesh.vertexCount;
		if (!TryReadStream(mesh, VertexAttribute.Position, out var positionData) ||
		    !TryReadStream(mesh, VertexAttribute.Normal, out var normalData))
		{
			return false;
		}

		var positionLayout = new GpuMeshReadback.AttributeLayout(mesh, VertexAttribute.Position);
		var normalLayout = new GpuMeshReadback.AttributeLayout(mesh, VertexAttribute.Normal);
		for (var vertex = 0; vertex < vertexCount; vertex += 1)
		{
			positionsScratch.Add(GpuMeshReadback.ReadAttribute(positionLayout, positionData, vertex));
			normalsScratch.Add(GpuMeshReadback.ReadAttribute(normalLayout, normalData, vertex));
		}

		if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0))
		{
			if (!TryReadStream(mesh, VertexAttribute.TexCoord0, out var uvData)) { return false; }

			var uvLayout = new GpuMeshReadback.AttributeLayout(mesh, VertexAttribute.TexCoord0);
			for (var vertex = 0; vertex < vertexCount; vertex += 1)
			{
				uvsScratch.Add(GpuMeshReadback.ReadAttribute(uvLayout, uvData, vertex));
			}
		}

		if (mesh.HasVertexAttribute(VertexAttribute.TexCoord1))
		{
			if (!TryReadStream(mesh, VertexAttribute.TexCoord1, out var uv1Data)) { return false; }

			var uv1Layout = new GpuMeshReadback.AttributeLayout(mesh, VertexAttribute.TexCoord1);
			for (var vertex = 0; vertex < vertexCount; vertex += 1)
			{
				uv1Scratch.Add(GpuMeshReadback.ReadAttribute(uv1Layout, uv1Data, vertex));
			}
		}

		if (mesh.HasVertexAttribute(VertexAttribute.Color))
		{
			if (!TryReadStream(mesh, VertexAttribute.Color, out var colorData)) { return false; }

			var colorLayout = new GpuMeshReadback.AttributeLayout(mesh, VertexAttribute.Color);
			for (var vertex = 0; vertex < vertexCount; vertex += 1)
			{
				colorsScratch.Add(GpuMeshReadback.ReadAttribute(colorLayout, colorData, vertex));
			}
		}

		return true;
	}

	private bool TryReadStream(Mesh mesh, VertexAttribute attribute, out byte[] data)
	{
		var stream = mesh.GetVertexAttributeStream(attribute);
		data = streamDataScratch[stream] ??= GpuMeshReadback.ReadVertexStream(mesh, stream);
		return data != null;
	}

	private bool TryReadIndices(Mesh mesh, int subMeshIndex)
	{
		if (mesh.isReadable)
		{
			mesh.GetIndices(indicesScratch, subMeshIndex, true);
			return true;
		}

		indicesScratch.Clear();
		if (!gpuIndexDataByMesh.TryGetValue(mesh, out var data))
		{
			data = GpuMeshReadback.ReadIndexBuffer(mesh);
			gpuIndexDataByMesh.Add(mesh, data);
		}

		if (data == null) { return false; }

		GpuMeshReadback.ReadIndices(mesh, subMeshIndex, data, indicesScratch);
		return true;
	}

	internal void Upload()
	{
		ReleaseBuffers();
		vertexBuffer = new GraphicsBuffer(
			GraphicsBuffer.Target.Structured,
			vertices.Count,
			Marshal.SizeOf<CasterVertex>());
		vertexBuffer.SetData(vertices);
		texcoordBuffer = new GraphicsBuffer(
			GraphicsBuffer.Target.Structured,
			texcoords.Count,
			Marshal.SizeOf<CasterTexcoord>());
		texcoordBuffer.SetData(texcoords);
		indexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, indices.Count, sizeof(int));
		indexBuffer.SetData(indices);
		gpuIndexDataByMesh.Clear();
	}

	internal void Release()
	{
		ReleaseBuffers();
		vertices.Clear();
		texcoords.Clear();
		indices.Clear();
		vertexBaseByMesh.Clear();
		indexRangeByMeshAndSubMesh.Clear();
		gpuIndexDataByMesh.Clear();
	}

	private void ReleaseBuffers()
	{
		vertexBuffer?.Release();
		vertexBuffer = null;
		texcoordBuffer?.Release();
		texcoordBuffer = null;
		indexBuffer?.Release();
		indexBuffer = null;
	}
}