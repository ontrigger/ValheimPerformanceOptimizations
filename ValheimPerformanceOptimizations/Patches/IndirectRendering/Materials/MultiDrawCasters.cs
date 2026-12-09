using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using IndirectRendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace ValheimPerformanceOptimizations.Patches.IndirectRendering;

/// <summary>
/// The indirect renderer's MultiDrawCasterResolver: VPO/Piece, VPO/Standard,
/// VPO/StaticRock and VPO/Vegetation casters draw with
/// Hidden/VPO/MultiDrawShadowCaster, one material per cull mode and alpha
/// test, with the ripple or the vegetation's wind and push, and the alpha
/// test's texture slice and values, as batch parameters. Each caster material
/// is a multi-draw per light face, so vegetation shares them through a batch
/// flag instead of a keyword.
/// </summary>
internal static class MultiDrawCasters
{
	private const string AlphaTestKeyword = "_VPO_ALPHATEST";
	private const string TriplanarWorldKeyword = "_VPO_TRIPLANAR_WORLD";
	private const string TriplanarLocalKeyword = "_VPO_TRIPLANAR_LOCAL";
	private const string SmoothnessFromAlbedoAlphaKeyword = "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A";
	private const float CullBack = 2f;

	// Must match MultiDrawShadowCaster.shader.
	[System.Flags]
	private enum BatchFlags : uint
	{
		AlphaClampUV = 1,
		AlphaNoTexture = 2,
		AlphaVertexAlpha = 4,
		AlphaInstanceOverrides = 8,
		Vegetation = 16,
	}

	private static readonly int CullId = Shader.PropertyToID("_Cull");
	private static readonly int RippleDistanceId = Shader.PropertyToID("_RippleDistance");
	private static readonly int RippleFrequencyId = Shader.PropertyToID("_RippleFreq");
	private static readonly int CutoffId = Shader.PropertyToID("_Cutoff");
	private static readonly int ColorId = Shader.PropertyToID("_Color");
	private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
	private static readonly int MetalColorId = Shader.PropertyToID("_MetalColor");
	private static readonly int UVOffsetId = Shader.PropertyToID("_UVOffset");
	private static readonly int HeightId = Shader.PropertyToID("_Height");
	private static readonly int SwaySpeedId = Shader.PropertyToID("_SwaySpeed");
	private static readonly int SwayDistanceId = Shader.PropertyToID("_SwayDistance");
	private static readonly int RippleSpeedId = Shader.PropertyToID("_RippleSpeed");
	private static readonly int RippleDeadzoneMinId = Shader.PropertyToID("_RippleDeadzoneMin");
	private static readonly int RippleDeadzoneMaxId = Shader.PropertyToID("_RippleDeadzoneMax");
	private static readonly int PushDistanceId = Shader.PropertyToID("_PushDistance");
	private static readonly int SphereNormalsId = Shader.PropertyToID("_SphereNormals");
	private static readonly int SphereOffsetId = Shader.PropertyToID("_SphereOffset");
	private static readonly int UV2HeightId = Shader.PropertyToID("_UV2Height");
	private static readonly int PushClothModeId = Shader.PropertyToID("_PushClothMode");

	private static readonly Dictionary<(float Cull, bool AlphaTest), Material> CasterMaterialByKind = new();
	private static readonly HashSet<Material> LoggedRejections = new();

	internal static bool TryGetCaster(
		Material material,
		out Material casterMaterial,
		out MultiDrawCasterParameters batchParameters)
	{
		casterMaterial = null;
		batchParameters = default;
		var shader = material.shader;
		var cull = CullBack;
		if (shader == PieceShaderBundle.Shader)
		{
			cull = material.GetFloat(CullId);
			// VPO/Piece scales the ripple's height by 0.4.
			batchParameters.Vertex0 = new Vector4(
				material.GetFloat(RippleDistanceId),
				material.GetFloat(RippleFrequencyId),
				0.4f,
				0f);
		}
		else if (shader == PieceShaderBundle.StaticRockShader)
		{
			batchParameters.Vertex0 = new Vector4(
				material.GetFloat(RippleDistanceId),
				material.GetFloat(RippleFrequencyId),
				1f,
				0f);
		}
		else if (shader == PieceShaderBundle.VegetationShader)
		{
			cull = material.GetFloat(CullId);
			batchParameters.Flags = (uint)BatchFlags.Vegetation;
			// In MultiDrawShadowCaster's VPOVegetationParameters order.
			batchParameters.Vertex0 = new Vector4(
				material.GetFloat(HeightId),
				material.GetFloat(SwaySpeedId),
				material.GetFloat(SwayDistanceId),
				material.GetFloat(RippleSpeedId));
			batchParameters.Vertex1 = new Vector4(
				material.GetFloat(RippleDistanceId),
				material.GetFloat(RippleDeadzoneMinId),
				material.GetFloat(RippleDeadzoneMaxId),
				material.GetFloat(PushDistanceId));
			batchParameters.Vertex2 = new Vector4(
				material.GetFloat(SphereNormalsId),
				material.GetFloat(SphereOffsetId),
				material.GetFloat(UV2HeightId),
				material.GetFloat(PushClothModeId));
		}
		else if (shader != PieceShaderBundle.StandardShader)
		{
			LogRejection(material, "its shader has no multi-draw caster");
			return false;
		}

		if (!PieceShaderBundle.MultiDrawShadowCasterShader)
		{
			return false;
		}

		var alphaTest = material.IsKeywordEnabled(AlphaTestKeyword);
		if (alphaTest)
		{
			var reason = TrySetAlphaTest(material, shader, ref batchParameters);
			if (reason != null)
			{
				LogRejection(material, reason);
				return false;
			}
		}

		casterMaterial = GetCasterMaterial(cull, alphaTest);
		return true;
	}

	private static string TrySetAlphaTest(Material material, Shader shader, ref MultiDrawCasterParameters parameters)
	{
		var piece = shader == PieceShaderBundle.Shader;
		// VPO/Vegetation's alpha is its albedo's times its color's, and it
		// ignores instance overrides.
		if (shader != PieceShaderBundle.VegetationShader)
		{
			parameters.Flags |= (uint)BatchFlags.AlphaInstanceOverrides;
		}

		var scale = material.mainTextureScale;
		var offset = material.mainTextureOffset;
		parameters.AlphaTextureST = new Vector4(scale.x, scale.y, offset.x, offset.y);
		parameters.AlphaCutoff = material.GetFloat(CutoffId);
		parameters.AlphaScale = material.GetColor(ColorId).a;
		if (piece)
		{
			if (material.IsKeywordEnabled(TriplanarWorldKeyword) || material.IsKeywordEnabled(TriplanarLocalKeyword))
			{
				return "it is triplanar";
			}

			if (!Mathf.Approximately(material.GetFloat(MetallicId), 0f) &&
			    !Mathf.Approximately(material.GetColor(MetalColorId).a, 1f))
			{
				return "its metal color changes alpha";
			}

			if ((Vector2)material.GetVector(UVOffsetId) != Vector2.zero)
			{
				return "it has a UV offset";
			}

			parameters.Flags |= (uint)BatchFlags.AlphaVertexAlpha;
		}
		else if (material.IsKeywordEnabled(SmoothnessFromAlbedoAlphaKeyword))
		{
			// VPO/Standard's alpha is then the color's alone.
			parameters.Flags |= (uint)BatchFlags.AlphaNoTexture;
			return null;
		}

		var texture = material.mainTexture;
		if (!texture)
		{
			// The white default.
			parameters.Flags |= (uint)BatchFlags.AlphaNoTexture;
			return null;
		}

		if (texture is not Texture2D texture2D)
		{
			return "its albedo is not a Texture2D";
		}

		if (texture.wrapModeU != texture.wrapModeV ||
		    texture.wrapModeU is not (TextureWrapMode.Repeat or TextureWrapMode.Clamp))
		{
			return $"its albedo wraps {texture.wrapModeU}/{texture.wrapModeV}";
		}

		if (texture.wrapModeU == TextureWrapMode.Clamp)
		{
			parameters.Flags |= (uint)BatchFlags.AlphaClampUV;
		}

		if (!CasterAlphaArray.TryGetSlice(texture2D, out var slice, out var reason))
		{
			return reason;
		}

		parameters.AlphaSlice = (uint)slice;
		return null;
	}

	private static Material GetCasterMaterial(float cull, bool alphaTest)
	{
		if (CasterMaterialByKind.TryGetValue((cull, alphaTest), out var casterMaterial) && casterMaterial)
		{
			return casterMaterial;
		}

		casterMaterial = new Material(PieceShaderBundle.MultiDrawShadowCasterShader)
		{
			name = $"VPO Multi-Draw Caster (cull {cull}{(alphaTest ? ", alpha test" : "")})",
			hideFlags = HideFlags.HideAndDontSave,
			// The renderer draws alpha-tested casters after opaque ones.
			renderQueue = (int)(alphaTest ? RenderQueue.AlphaTest : RenderQueue.Geometry),
		};
		casterMaterial.SetFloat(CullId, cull);
		if (alphaTest)
		{
			casterMaterial.EnableKeyword(AlphaTestKeyword);
			CasterAlphaArray.Ensure();
		}

		CasterMaterialByKind[(cull, alphaTest)] = casterMaterial;
		return casterMaterial;
	}

	[Conditional("DEBUG")]
	private static void LogRejection(Material material, string reason)
	{
		if (LoggedRejections.Add(material))
		{
			IndirectRendererPatches.LogDiagnostic(
				LogLevel.Info,
				$"Multi-draw caster: {material.name} ({material.shader.name}) draws on its own: {reason}.");
		}
	}

	internal static void Release()
	{
		foreach (var casterMaterial in CasterMaterialByKind.Values)
		{
			if (casterMaterial)
			{
				Object.Destroy(casterMaterial);
			}
		}

		CasterMaterialByKind.Clear();
		LoggedRejections.Clear();
		CasterAlphaArray.Release();
	}
}
