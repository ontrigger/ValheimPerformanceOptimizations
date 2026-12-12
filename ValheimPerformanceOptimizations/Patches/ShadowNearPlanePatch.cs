using HarmonyLib;
using UnityEngine;

namespace ValheimPerformanceOptimizations.Patches;

/// <summary>
/// doing this saves up to 9ms in dusk-dawn scenarios which is a bit counterintuitive
/// my guess here is that long shadowcasters end up squashed with the same depth value
/// causing early z to not work. biasing offset towards the sun makes trees occupy different 
/// z values, reactivating early z optimizations
/// </summary>
[HarmonyPatch]
internal static class ShadowNearPlanePatch
{
	[HarmonyPostfix]
	[HarmonyPatch(typeof(EnvMan), "Awake")] 
	private static void AwakePostfix()
	{
		QualitySettings.shadowNearPlaneOffset = 30f;
	}
}
