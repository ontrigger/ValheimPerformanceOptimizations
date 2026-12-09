using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ValheimPerformanceOptimizations.Patches.IndirectRendering;

/// <summary>
/// The albedo alpha of alpha-tested multi-draw casters: one slice per texture
/// in an R8 texture array. Each slice mip is copied from the source mip of
/// the same size, so the cutout matches the material's caster wherever it
/// samples a mip no larger than the slice.
/// </summary>
internal static class CasterAlphaArray
{
	private const int SliceSize = 256;
	private const int InitialCapacity = 16;
	// D3D11's texture array limit.
	private const int MaxSlices = 2048;

	private static readonly int CasterAlphaId = Shader.PropertyToID("_VPOCasterAlpha");
	private static readonly int SourceId = Shader.PropertyToID("_VPOSource");
	private static readonly int SourceMipId = Shader.PropertyToID("_VPOSourceMip");

	private static readonly Dictionary<Texture2D, int> SliceByTexture = new();
	private static RenderTexture _array;
	private static Material _copyMaterial;

	internal static void Ensure()
	{
		if (!_array)
		{
			Grow(InitialCapacity);
		}
	}

	internal static bool TryGetSlice(Texture2D texture, out int slice, out string reason)
	{
		reason = null;
		if (SliceByTexture.TryGetValue(texture, out slice))
		{
			return true;
		}

		// A streamed texture may not have the mips to copy loaded.
		if (QualitySettings.streamingMipmapsActive && texture.streamingMipmaps)
		{
			reason = "its albedo streams mips";
			return false;
		}

		slice = SliceByTexture.Count;
		if (slice == MaxSlices)
		{
			reason = "the caster alpha array is full";
			return false;
		}

		Ensure();
		if (slice == _array.volumeDepth)
		{
			Grow(Mathf.Min(_array.volumeDepth * 2, MaxSlices));
		}

		Copy(texture, slice);
		SliceByTexture.Add(texture, slice);
		return true;
	}

	private static void Grow(int capacity)
	{
		var descriptor = new RenderTextureDescriptor(SliceSize, SliceSize, GraphicsFormat.R8_UNorm, 0)
		{
			dimension = TextureDimension.Tex2DArray, volumeDepth = capacity, useMipMap = true, autoGenerateMips = false,
		};

		var array = new RenderTexture(descriptor) { name = "VPO Caster Alpha", hideFlags = HideFlags.HideAndDontSave };
		array.Create();

		if (_array)
		{
			for (var slice = 0; slice < SliceByTexture.Count; slice += 1)
			{
				Graphics.CopyTexture(_array, slice, array, slice);
			}

			Object.Destroy(_array);
		}

		_array = array;
		Shader.SetGlobalTexture(CasterAlphaId, _array);
	}

	private static void Copy(Texture2D texture, int slice)
	{
		if (!_copyMaterial)
		{
			_copyMaterial = new Material(PieceShaderBundle.CasterAlphaCopyShader)
			{
				name = "VPO Caster Alpha Copy", hideFlags = HideFlags.HideAndDontSave,
			};
		}

		// Source mips past the slice's size are skipped; smaller sources fill
		// the slice's top mips from their own mip 0.
		var sourceSize = Mathf.Max(texture.width, texture.height);
		var mipOffset = Mathf.RoundToInt(Mathf.Log(sourceSize / (float)SliceSize, 2f));
		var commandBuffer = new CommandBuffer { name = "VPO Caster Alpha Copy" };
		var properties = new MaterialPropertyBlock();
		properties.SetTexture(SourceId, texture);
		for (var mip = 0; mip < _array.mipmapCount; mip += 1)
		{
			properties.SetFloat(SourceMipId, Mathf.Clamp(mip + mipOffset, 0, texture.mipmapCount - 1));
			commandBuffer.SetRenderTarget(new RenderTargetIdentifier(_array, mip, CubemapFace.Unknown, slice));
			commandBuffer.DrawProcedural(Matrix4x4.identity, _copyMaterial, 0, MeshTopology.Triangles, 3, 1,
				properties);
		}

		Graphics.ExecuteCommandBuffer(commandBuffer);
		commandBuffer.Release();
	}

	internal static void Release()
	{
		if (_array)
		{
			Object.Destroy(_array);
		}

		if (_copyMaterial)
		{
			Object.Destroy(_copyMaterial);
		}

		_array = null;
		_copyMaterial = null;
		SliceByTexture.Clear();
	}
}
