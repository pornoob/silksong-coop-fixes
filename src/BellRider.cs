// En el viaje de la Bestia Campana el juego solo monta a P1. Aquí: mientras P1 va montada (P1 hija de un objeto
// "Bell..." y sin control), una segunda Hornet con los colores de P2 copia cuadro a cuadro el sprite de P1, en otro
// punto del lomo. El cuerpo real de P2 se oculta mientras tanto (si está activo) y vuelve al bajar.
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class BellRider
{
	internal static System.Func<HeroController> P2Hero;

	private static GameObject rider;
	private static tk2dSprite riderSprite;
	private static MeshRenderer riderRenderer;
	private static Transform lastParent;
	private static MeshRenderer hiddenP2;

	// True while the bell ride keeps this hero's body hidden on purpose (P2 while P1 rides).
	internal static bool Hides(MeshRenderer r) => r != null && hiddenP2 == r;

	private static string Chain(Transform t)
	{
		var sb = new StringBuilder();
		for (; t != null; t = t.parent)
		{
			sb.Append(sb.Length > 0 ? " < " : "").Append(t.name);
		}
		return sb.ToString();
	}

	private static bool OnBell(Transform t)
	{
		for (; t != null; t = t.parent)
		{
			string n = t.name.ToLowerInvariant();
			if (n.Contains("bell") || n.Contains("beast") || n.Contains("stag"))
			{
				return true;
			}
		}
		return false;
	}

	public static void Tick()
	{
		HeroController p1 = HeroController.UnsafeInstance;
		HeroController p2 = P2Hero != null ? P2Hero() : null;
		if (p1 == null || p2 == null)
		{
			Hide();
			return;
		}
		Transform parent = p1.transform.parent;
		if (parent != lastParent)
		{
			lastParent = parent;
			if (parent != null)
			{
				Plugin.Log.LogInfo($"[Bell ride] P1 now under '{Chain(parent)}' (control taken {p1.controlReqlinquished}, input {p1.acceptingInput})");
			}
		}
		var p1Renderer = p1.GetComponent<MeshRenderer>();
		var p1Sprite = p1.GetComponent<tk2dSprite>();
		bool riding = parent != null && OnBell(parent) && (p1.controlReqlinquished || !p1.acceptingInput)
			&& p1Renderer != null && p1Renderer.enabled && p1Sprite != null && p1.gameObject.activeInHierarchy;
		if (!riding)
		{
			Hide();
			return;
		}
		if (rider == null)
		{
			var p2Renderer = p2.GetComponent<MeshRenderer>();
			rider = new GameObject("SilksongCoopFixes P2 Bell Rider");
			rider.AddComponent<MeshFilter>();
			riderRenderer = rider.AddComponent<MeshRenderer>();
			riderSprite = tk2dSprite.AddComponent(rider, p1Sprite.Collection, p1Sprite.spriteId);
			ApplyColours();
			Plugin.Log.LogInfo($"[Bell ride] P1 rides '{Chain(parent)}': P2 rides along");
		}
		if (rider.transform.parent != parent)
		{
			rider.transform.SetParent(parent, false);
		}
		rider.SetActive(true);
		if (riderSprite.Collection != p1Sprite.Collection || riderSprite.spriteId != p1Sprite.spriteId)
		{
			riderSprite.SetSprite(p1Sprite.Collection, p1Sprite.spriteId);
		}
		var p2r = p2.GetComponent<MeshRenderer>();
		riderSprite.color = p1Sprite.color;
		Vector3 s = p1.transform.localScale;
		rider.transform.localScale = s;
		// Another spot on the back: a bit behind P1 (opposite to where she faces) and slightly higher, drawn behind.
		float back = p1.cState.facingRight ? -1f : 1f;
		rider.transform.localPosition = p1.transform.localPosition + new Vector3(back * 1.3f, 0.25f, 0.02f);
		riderRenderer.sortingLayerID = p1Renderer.sortingLayerID;
		riderRenderer.sortingOrder = p1Renderer.sortingOrder - 1;
		if (p2.gameObject.activeInHierarchy && p2r != null && p2r.enabled)
		{
			p2r.enabled = false;
			hiddenP2 = p2r;
		}
	}

	// P2's skirt colour, as the mod's CoopSkirt does it (hue shift on the tk2d sprite), unless the colours are swapped.
	private static void ApplyColours()
	{
		var skirt = HarmonyLib.AccessTools.TypeByName("SilksongCoop.CoopSkirt");
		var cfg = HarmonyLib.AccessTools.TypeByName("SilksongCoop.CoopConfig");
		bool swapped = (bool)HarmonyLib.AccessTools.Property(skirt, "Swapped").GetValue(null);
		var entry = HarmonyLib.AccessTools.Field(cfg, "SkirtHueShift")?.GetValue(null) ?? HarmonyLib.AccessTools.Property(cfg, "SkirtHueShift")?.GetValue(null);
		float shift = entry != null ? (float)entry.GetType().GetProperty("Value").GetValue(entry) : 0f;
		if (!swapped && shift != 0f)
		{
			riderSprite.SetFloat(Shader.PropertyToID("_HueShift"), shift);
			riderSprite.EnableKeyword("CAN_HUESHIFT");
		}
	}

	private static void Hide()
	{
		if (rider != null && rider.activeSelf)
		{
			rider.SetActive(false);
			Plugin.Log.LogInfo("[Bell ride] P1 got off; P2's rider hidden");
		}
		if (hiddenP2 != null)
		{
			hiddenP2.enabled = true;
			hiddenP2 = null;
		}
	}
}
