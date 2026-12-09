using System.IO;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;

namespace ValheimPerformanceOptimizations;

[HarmonyPatch]
internal static class InstallationCheck
{
	private const string Header = "Valheim Performance Optimizations<br>is not installed correctly";
	private const string InstallationUrl = "https://github.com/ontrigger/ValheimPerformanceOptimizations#installation";
	private const string Text =
		"GfxPluginMDI.dll is missing from valheim_Data/Plugins/x86_64.\n\n" +
		"Please follow the <link=\"" + InstallationUrl + "\"><color=#FFB75C><u>installation instructions</u></color></link>.";

	private static bool _checked;

	[HarmonyPostfix]
	[HarmonyPatch(typeof(FejdStartup), nameof(FejdStartup.Start))]
	private static void FejdStartup_Start_Postfix()
	{
		if (_checked) { return; }

		_checked = true;
		if (Application.platform != RuntimePlatform.WindowsPlayer ||
		    SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
		{
			return;
		}

		var pluginPath = Path.Combine(Application.dataPath, "Plugins", "x86_64", "GfxPluginMDI.dll");
		if (File.Exists(pluginPath))
		{
			return;
		}

		ValheimPerformanceOptimizations.Logger.LogError($"{Header}: {pluginPath} is missing.");

		var bodyText = UnifiedPopup.instance.bodyText;
		var body = bodyText.rectTransform;
		var box = (RectTransform)body.parent;
		var boxSize = box.sizeDelta;
		var bodySize = body.sizeDelta;
		box.sizeDelta = new Vector2(640f, 360f);
		body.sizeDelta = new Vector2(-40f, 200f);
		var linkHandler = bodyText.gameObject.AddComponent<LinkClickHandler>();

		UnifiedPopup.Push(new WarningPopup(Header, Text, () =>
		{
			box.sizeDelta = boxSize;
			body.sizeDelta = bodySize;
			Object.Destroy(linkHandler);
			UnifiedPopup.Pop();
		}, false));
	}

	private class LinkClickHandler : MonoBehaviour, IPointerClickHandler
	{
		public void OnPointerClick(PointerEventData eventData)
		{
			var text = GetComponent<TMP_Text>();
			var link = TMP_TextUtilities.FindIntersectingLink(text, eventData.position, eventData.pressEventCamera);
			if (link >= 0)
			{
				Application.OpenURL(text.textInfo.linkInfo[link].GetLinkID());
			}
		}
	}
}
