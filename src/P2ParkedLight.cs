// The "aura" on P2 at every room change (seen in a screen recording): a ring of light with a bright rim centred on P2,
// visible as she appears and gone in about a second. P2's HeroLight has a child "white_light_donut" that the mod's
// CoopLights.MirrorHeroLight copies from P1's (scale, alpha by distance). P1's own donut is not seen there, P2's is.
// After MirrorHeroLight: P2's donut stays off, and while P2 is parked her whole HeroLight stays off.
using System;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class P2ParkedLight
{
	private static Func<bool> parked;
	private static bool logged;

	private static System.Reflection.MethodBase TargetMethod()
	{
		Type lights = AccessTools.TypeByName("SilksongCoop.CoopLights") ?? throw new MissingMethodException("SilksongCoop.CoopLights");
		parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
		return AccessTools.Method(lights, "MirrorHeroLight") ?? throw new MissingMethodException("CoopLights.MirrorHeroLight");
	}

	private static void Postfix(HeroController p1, HeroController p2)
	{
		Transform l2 = p2 != null ? p2.transform.Find("HeroLight") : null;
		if (l2 == null)
		{
			return;
		}
		SpriteRenderer donut2 = l2.Find("white_light_donut")?.GetComponent<SpriteRenderer>();
		if (!logged && p1 != null)
		{
			logged = true;
			SpriteRenderer donut1 = p1.transform.Find("HeroLight/white_light_donut")?.GetComponent<SpriteRenderer>();
			Plugin.Log.LogInfo($"[P2 light] donut P1: {(donut1 != null ? $"enabled {donut1.enabled} colour {donut1.color} layer {donut1.sortingLayerName}/{donut1.sortingOrder}" : "none")}; "
				+ $"P2: {(donut2 != null ? $"enabled {donut2.enabled} colour {donut2.color} layer {donut2.sortingLayerName}/{donut2.sortingOrder}" : "none")}. P2's donut kept off (logged once)");
		}
		if (donut2 != null)
		{
			donut2.enabled = false;
		}
		Diagnose(p1, p2);
		if (parked())
		{
			SpriteRenderer sr = l2.GetComponent<SpriteRenderer>();
			if (sr != null)
			{
				sr.enabled = false;
			}
		}
	}

	// Diagnostic for the "aura": for 1.5 s after P2 is unparked, every 6 frames, log what is drawn on P2.
	private static bool wasParked;
	private static float until;
	private static int frame;
	private static System.Reflection.FieldInfo p2LightField;

	private static void Diagnose(HeroController p1, HeroController p2)
	{
		bool now = parked();
		if (wasParked && !now)
		{
			until = Time.unscaledTime + 1.5f;
			frame = 0;
			Plugin.Log.LogInfo($"[P2 light diag] P2 unparked at {(Vector2)p2.transform.position}, P1 at {(Vector2)p1.transform.position}");
		}
		wasParked = now;
		if (now || Time.unscaledTime > until || frame++ % 6 != 0)
		{
			return;
		}
		var sb = new System.Text.StringBuilder();
		sb.Append($"[P2 light diag] t-{until - Time.unscaledTime:0.00}s:");
		foreach (var r in p2.GetComponentsInChildren<Renderer>(false))
		{
			if (!r.enabled || r is MeshRenderer && r.gameObject == p2.gameObject)
			{
				continue;
			}
			float a = r is SpriteRenderer sr ? sr.color.a : 1f;
			if (a < 0.03f)
			{
				continue;
			}
			string path = r.name;
			for (Transform t = r.transform.parent; t != null && t != p2.transform; t = t.parent)
			{
				path = t.name + "/" + path;
			}
			string ps = "";
			sb.Append($" [{path} {r.GetType().Name} a{a:0.00} scale {r.transform.lossyScale.x:0.0}{ps}]");
		}
		p2LightField ??= AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopLights"), "p2Light");
		if (p2LightField?.GetValue(null) is GameObject cut && cut != null)
		{
			var csr = cut.GetComponent<SpriteRenderer>();
			sb.Append($" | cutout a{(csr != null ? csr.color.a : -1f):0.00} enabled {(csr != null && csr.enabled)} scale {cut.transform.localScale.x:0.0}");
		}
		Plugin.Log.LogInfo(sb.ToString());
	}
}
