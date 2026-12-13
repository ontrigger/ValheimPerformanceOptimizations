using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using VPO = ValheimPerformanceOptimizations.ValheimPerformanceOptimizations;

namespace ValheimPerformanceOptimizations.Patches;

/// <summary>
/// shadows become near parallel with the ground at sunset and are too faint to see
/// so just disable them
/// </summary>
[HarmonyPatch]
internal static class DuskShadowPatch
{
	private static ConfigEntry<float> _hiddenFrom;
	private static ConfigEntry<float> _hiddenTo;

	private static bool _hidden;
	private static LightShadows _shadows;

	static DuskShadowPatch()
	{
		VPO.OnInitialized += Initialize;
	}

	private static void Initialize(ConfigFile configFile, Harmony harmony)
	{
		const string section = "Dusk Shadows";
		_hiddenFrom = configFile.Bind(
			section,
			"Disable shadows from",
			0.75f,
			new ConfigDescription(
				"Day fraction at which sun and moon shadows turn off. 0.5 is noon, 0.75 is sunset.",
				new AcceptableValueRange<float>(0f, 1f)));
		_hiddenTo = configFile.Bind(
			section,
			"Disable shadows up to",
			0.775f,
			new ConfigDescription(
				"Day fraction at which sun and moon shadows turn back on. Set it to the same value as the start to keep shadows on.\n" +
				"Shadows turning back on becomes noticable at about 0.775 but you can push it to 0.8 for even more lag reduction " +
				"if you're fine with visible shadow pop-in",
				new AcceptableValueRange<float>(0f, 1f)));
	}

	/// <summary>
	/// doing this saves up to 9ms in dusk-dawn scenarios which is a bit counterintuitive
	/// my guess here is that long shadowcasters end up squashed with the same depth value
	/// causing early z to not work. biasing offset towards the sun makes trees occupy different
	/// z values, reactivating early z optimizations
	/// </summary>
	[HarmonyPostfix]
	[HarmonyPatch(typeof(EnvMan), "Awake")]
	private static void AwakePostfix()
	{
		QualitySettings.shadowNearPlaneOffset = 30f;
	}

	// SetEnv updates the light once per frame.
	[HarmonyPatch(typeof(EnvMan), nameof(EnvMan.SetEnv))] [HarmonyPostfix]
	private static void SetEnvPostfix(EnvMan __instance)
	{
		var dayFraction = __instance.GetDayFraction();
		var hide = dayFraction > _hiddenFrom.Value && dayFraction < _hiddenTo.Value;
		if (hide == _hidden)
		{
			return;
		}

		var light = __instance.m_dirLight;
		if (hide)
		{
			_shadows = light.shadows;
			light.shadows = LightShadows.None;
		}
		else
		{
			light.shadows = _shadows;
		}

		_hidden = hide;
	}
}
