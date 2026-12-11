using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ValheimPerformanceOptimizations.Patches.IndirectRendering;

internal static class PieceMaterialReplacer
{
	private const string VanillaPieceShaderName = "Custom/Piece";
	private const string VanillaStaticRockShaderName = "Custom/StaticRock";
	private const string VanillaVegetationShaderName = "Custom/Vegetation";
	private const string VanillaCreatureShaderName = "Custom/Creature";
	private const string BuiltinStandardShaderName = "Standard";
	// VPO/Vegetation has no metal map.
	private const string VegetationMetalMapKeyword = "_USEMETALMAP_ON";
	private const string TriplanarWorldKeyword = "_VPO_TRIPLANAR_WORLD";
	private const string TriplanarLocalKeyword = "_VPO_TRIPLANAR_LOCAL";
	private const string AlphaTestKeyword = "_VPO_ALPHATEST";

	// Kept across ZNetScene reloads: patched prefabs keep these replacements, so
	// location copies registered later must resolve to the same batch definitions.
	private static readonly Dictionary<Material, Material> ReplacementByMaterial = new();
	private static readonly Dictionary<Material, Material> VanillaByReplacement = new();

	// Vanilla materials whose albedo stores alpha but never drops below the
	// cutoff.
	internal const string DefaultOpaqueAlphaMaterials =
		"PlayerMaterialArmorStandLeather, AnviExtension_mat, ArtisanTable_Mat, ArtisanTableWorn_Mat, " +
		"Bench_Worn_Mat, BlastFurnace_mat, BlastFurnace_Broken_mat, bonfire_Unfueled_mat, Chair_Mat, " +
		"Chair_worn_Mat, DarkWood_mat, DarkWood_worn_mat, DarkWood_rotated_mat, DragonBed_Mat, " +
		"DragonBed_worn_Mat, fi_village_kitchen_cauldron, Forge_mat, ForgeWorn, Grill_mat, Ironbeam_mat, " +
		"JulKlapp_mat, JulKlapp_2_mat, LogBench_mat, LogBenchWorn_mat, logwall, logwall_worn, " +
		"logwall_broken, logwall_67_mat, logwall_67_worn_mat, logwall_67_broken_mat, morkhallafurniture_mat, " +
		"raft_log, raft_log_Worn, raft_log_Broken, RavenThrone_Mat, RavenThrone_Worn_Mat, RoofShingles, " +
		"RoofShingles_worn, roundlog_new, roundlog_worn, roundlog_broken, smallboat, SpinningWheel_mat, " +
		"SpinningWheel_worn, Table_Mat, Table_Worn_Mat, Table_oak_mat, Table_oak_worn_mat, Tanningrack_mat, " +
		"Workbench_mat, WorkbenchWorn_mat, FrozenGD_mat, GoblinBrute_mat, greydwarf, seagal, " +
		"SerpentFleshCooked, ShipTent2beam_mat, Bark3-2Snow, birch_bark, Bush01_wood, Bush02_wood, " +
		"Firetree_log, frostwood_mat, frostwood_worn_mat, hugeroot, onion_stalk, onion_stalk_unhealthy, " +
		"ShipTent_mat, ShipTent2_mat, Shoot_Stump_mat, Shoot_Trunk_mat, Stump_tip_snow, StumpHut_mat, " +
		"swamptree1_bark, swamptree_stump, trunk, Brazier_Mat, Deer 2, DraugrPile_mat, " +
		"DvergrCurtainBannerWood_mat, GDSpawner_mat, MistlandsMushrooms_balls, " +
		"MistlandsMushrooms_balls_unhealthy, MistlandsMushrooms_item, MistlandsMushrooms_magecap, " +
		"MistlandsMushrooms_magecap_baby, MistlandsMushrooms_magecap_unhealthy, barrelplayer_mat, " +
		"beech_bark_small, blackmarble_mat_TW, blackmarbleeitrinfused_mat_TW, braded_box, " +
		"frostwood_stack_mat, loom_mat, smoker_mat";

	private static HashSet<string> _opaqueAlphaMaterialNames;

	private static readonly (string Keyword, string Property)[] PieceFeatureToggles =
	{
		("_TWOSIDEDNORMALS_ON", "_TwoSidedNormals"), ("_VALUENOISEVERTEX_ON", "_ValueNoiseVertex"),
		("_ADDRAIN_ON", "_AddRain"), ("_ADDSNOW_ON", "_AddSnow"),
	};

	private const string StaticRockFresnelKeyword = "_FRESNEL_ON";

	// Vanilla StaticRock declares these as MaterialToggle, which sets no keyword.
	private static readonly (string Keyword, string Property)[] StaticRockFeatureToggles =
	{
		("_ADDSNOW_ON", "_AddSnow"), ("_ADDRAIN_ON", "_AddRain"),
	};

	private static readonly string[] CreatureFeatureKeywords = { "NOISEGLOW", };

	private static readonly string[] StandardFeatureKeywords =
	{
		"_NORMALMAP", "_METALLICGLOSSMAP", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", "_EMISSION",
	};

	private const string StandardAlphaTestKeyword = "_ALPHATEST_ON";

	// Standard features VPO/Standard does not implement.
	private static readonly string[] UnsupportedStandardKeywords =
	{
		"_ALPHABLEND_ON",
		"_ALPHAPREMULTIPLY_ON",
		"_PARALLAXMAP",
		"_DETAIL_MULX2",
		"_SPECULARHIGHLIGHTS_OFF",
		"_GLOSSYREFLECTIONS_OFF",
	};

	/// <summary>
	/// Only the vanilla shaders we have indirect versions of, and those
	/// versions. Mapping any other shader to VPO/Piece drops its vertex
	/// animation: banners and similar wind shaders freeze into a static ripple.
	/// </summary>
	internal static bool IsCompatible(Material material)
	{
		if (!material || !material.shader || !material.HasProperty("_MainTex") || !material.HasProperty("_Color"))
		{
			return false;
		}

		var shaderName = material.shader.name;
		if (shaderName == VanillaVegetationShaderName && material.IsKeywordEnabled(VegetationMetalMapKeyword))
		{
			return false;
		}

		if (shaderName == BuiltinStandardShaderName)
		{
			foreach (var keyword in UnsupportedStandardKeywords)
			{
				if (material.IsKeywordEnabled(keyword))
				{
					return false;
				}
			}
		}

		return GetReplacementShader(shaderName) || IsReplacementShader(material.shader);
	}

	internal static bool TryCreate(Material source, out Material replacement)
	{
		replacement = null;
		if (!IsCompatible(source))
		{
			return false;
		}

		if (IsReplacementShader(source.shader))
		{
			replacement = source;
			return true;
		}

		if (ReplacementByMaterial.TryGetValue(source, out replacement) && replacement)
		{
			return true;
		}

		ReplacementByMaterial.Remove(source);

		var shader = GetReplacementShader(source.shader.name);
		replacement = new Material(source)
		{
			name = source.name + " (IndirectRenderer)", shader = shader, enableInstancing = true,
			renderQueue = source.renderQueue,
		};

		if (shader == PieceShaderBundle.VegetationShader)
		{
			// Leaves are always cut out; only listed bark and trunks are not.
			SetKeyword(replacement, AlphaTestKeyword, !IsOpaqueAlpha(source));
		}
		else if (shader == PieceShaderBundle.StandardShader)
		{
			foreach (var keyword in StandardFeatureKeywords)
			{
				SetKeyword(replacement, keyword, source.IsKeywordEnabled(keyword));
			}

			SetKeyword(
				replacement,
				AlphaTestKeyword,
				source.IsKeywordEnabled(StandardAlphaTestKeyword) && !IsOpaqueAlpha(source));
		}
		else if (shader == PieceShaderBundle.CreatureShader)
		{
			foreach (var keyword in CreatureFeatureKeywords)
			{
				SetKeyword(replacement, keyword, source.IsKeywordEnabled(keyword));
			}

			SetKeyword(replacement, AlphaTestKeyword, !IsOpaqueAlpha(source) && NeedsAlphaTest(replacement));
		}
		else if (shader == PieceShaderBundle.StaticRockShader)
		{
			// Vanilla's non-instanced StaticRock variant ignores _BumpScale; only
			// its instanced one applies it. We always draw instanced.
			if (!source.enableInstancing)
			{
				replacement.SetFloat("_BumpScale", 1f);
			}

			SetKeyword(replacement, StaticRockFresnelKeyword, source.IsKeywordEnabled(StaticRockFresnelKeyword));
			foreach (var (keyword, property) in StaticRockFeatureToggles)
			{
				SetKeyword(replacement, keyword, IsToggleOn(source, property));
			}
		}
		else
		{
			foreach (var (keyword, property) in PieceFeatureToggles)
			{
				SetKeyword(replacement, keyword, IsToggleOn(source, property));
			}

			SetTriplanarKeyword(replacement);
			SetKeyword(replacement, AlphaTestKeyword, !IsOpaqueAlpha(source) && NeedsAlphaTest(replacement));
		}

		ReplacementByMaterial.Add(source, replacement);
		VanillaByReplacement[replacement] = source;
		return true;
	}

	internal static void SetVanillaMaterials(MeshRenderer renderer, bool vanilla)
	{
		var lookup = vanilla ? VanillaByReplacement : ReplacementByMaterial;
		var materials = renderer.sharedMaterials;
		var changed = false;
		for (var index = 0; index < materials.Length; index += 1)
		{
			var material = materials[index];
			if (material && lookup.TryGetValue(material, out var swapped) && swapped)
			{
				materials[index] = swapped;
				changed = true;
			}
		}

		if (changed)
		{
			renderer.sharedMaterials = materials;
		}
	}

	private static Shader GetReplacementShader(string vanillaShaderName)
	{
		return vanillaShaderName switch
		{
			VanillaPieceShaderName => PieceShaderBundle.Shader,
			VanillaStaticRockShaderName => PieceShaderBundle.StaticRockShader,
			VanillaVegetationShaderName => PieceShaderBundle.VegetationShader,
			VanillaCreatureShaderName => PieceShaderBundle.CreatureShader,
			BuiltinStandardShaderName => PieceShaderBundle.StandardShader,
			_ => null,
		};
	}

	private static bool IsReplacementShader(Shader shader)
	{
		return shader == PieceShaderBundle.Shader ||
			shader == PieceShaderBundle.StaticRockShader ||
			shader == PieceShaderBundle.VegetationShader ||
			shader == PieceShaderBundle.CreatureShader ||
			shader == PieceShaderBundle.StandardShader;
	}

	private static bool IsToggleOn(Material material, string property)
	{
		if (material.HasInteger(property))
		{
			return material.GetInteger(property) != 0;
		}

		return material.HasFloat(property) && material.GetFloat(property) > 0.5f;
	}

	private static void SetTriplanarKeyword(Material material)
	{
		var triplanar = material.GetFloat("_TriplanarMap") != 0f;
		var local = material.GetFloat("_TriplanarLocalPos") != 0f;
		SetKeyword(material, TriplanarWorldKeyword, triplanar && !local);
		SetKeyword(material, TriplanarLocalKeyword, triplanar && local);
	}

	private static bool NeedsAlphaTest(Material material)
	{
		var cutoff = material.GetFloat("_Cutoff");
		if (cutoff <= 0f)
		{
			return false;
		}

		var albedo = material.mainTexture;
		if (albedo && (albedo is not Texture2D texture || HasAlpha(texture.format)))
		{
			return true;
		}

		var alpha = material.GetColor("_Color").a;
		if (material.GetFloat("_Metallic") != 0f)
		{
			alpha *= Mathf.Min(1f, material.GetColor("_MetalColor").a);
		}

		return alpha < cutoff;
	}

	private static bool IsOpaqueAlpha(Material material)
	{
		if (_opaqueAlphaMaterialNames == null)
		{
			_opaqueAlphaMaterialNames = new HashSet<string>();
			var names = IndirectRendererPatches.OpaqueAlphaMaterials?.Value ?? DefaultOpaqueAlphaMaterials;
			foreach (var name in names.Split(','))
			{
				var trimmed = name.Trim();
				if (trimmed.Length > 0)
				{
					_opaqueAlphaMaterialNames.Add(trimmed);
				}
			}
		}

		return _opaqueAlphaMaterialNames.Contains(material.name);
	}

	// DXT1 maps to RGBA_DXT1, whose 1-bit alpha may count as an alpha channel,
	// but the importer only picks DXT1 for textures without alpha.
	private static bool HasAlpha(TextureFormat format)
	{
		return format is not (TextureFormat.DXT1 or TextureFormat.DXT1Crunched) &&
			GraphicsFormatUtility.HasAlphaChannel(format);
	}

	private static void SetKeyword(Material material, string keyword, bool enabled)
	{
		material.SetKeyword(new LocalKeyword(material.shader, keyword), enabled);
	}
}
