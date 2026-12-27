// Al pescar (herramienta Linecaster, 'Tool Attacks' estado 'Caster Fishing') P2 se ve roja: el mod co-op solo cambia el
// tono del tk2dSprite raíz de P2, y lo que se dibuja mientras pesca no lo lleva. Aquí, cada 0,2 s, todo tk2dSprite
// activo que cuelgue de P2 y parezca Hornet (material de héroe, o "Hornet" en el nombre con animador) recibe los
// colores que P2 tiene en ese momento. Además se anota una vez cada material con el que se dibuja el cuerpo de P2 y si
// su shader admite el cambio de tono, para saber qué pasa si el rojo no viene de un sprite hijo. Log: [Tint] P2 own.
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class P2OwnTint
{
	internal static ConfigEntry<bool> Enabled;

	private const float Every = 0.2f;

	private static readonly List<tk2dSprite> found = new List<tk2dSprite>();
	private static readonly HashSet<string> logged = new HashSet<string>();
	// Sprites already dealt with (painted, already shifted, or seen active and not Hornet): not looked at again.
	private static readonly HashSet<int> done = new HashSet<int>();
	private static float next;
	private static HeroController owner;
	private static tk2dSprite root;
	private static Renderer rootRenderer;
	private static Material lastBody;
	private static bool lastShown;
	private static int ticks;

	internal static void LateTick()
	{
		if (Enabled == null || !Enabled.Value || Time.unscaledTime < next)
		{
			return;
		}
		next = Time.unscaledTime + Every;
		HeroController p2 = P2DeathTint.P2();
		if (p2 == null || !p2.gameObject.activeInHierarchy)
		{
			return;
		}
		if (owner != p2)
		{
			owner = p2;
			root = p2.GetComponent<tk2dSprite>();
			rootRenderer = p2.GetComponent<Renderer>();
			lastBody = null;
			done.Clear();
		}
		bool on = P2DeathTint.HeroColours(true, out float shift);
		Body(on);
		if (!on)
		{
			return; // colours swapped or recolour off: nothing to add, and nothing painted is taken back
		}
		// Inactive sprites too: the Hornet drawn while fishing ('Tool Effects/Tool Hornet') is painted before it is
		// first shown, instead of up to 0.2 s after (P2 was seen red at the start of her first cast).
		// Inactive ones are only looked at on the first pass and then every 2 s (the name test allocates).
		bool deep = done.Count == 0 || ++ticks % 10 == 0;
		found.Clear();
		p2.GetComponentsInChildren(true, found);
		for (int i = 0; i < found.Count; i++)
		{
			tk2dSprite s = found[i];
			if (s == null || s == root)
			{
				continue;
			}
			int id = s.GetInstanceID();
			if (done.Contains(id) || (!deep && !s.gameObject.activeInHierarchy))
			{
				continue;
			}
			// A sprite that already has a hue shift (P2's, or the game's own such as the poison tint) is left alone.
			if (s.HasKeyword("CAN_HUESHIFT"))
			{
				done.Add(id);
				continue;
			}
			if (!StandInTint.LooksLikeHornet(s))
			{
				// An inactive sprite may not have its material yet: looked at again until it has been seen active.
				if (s.gameObject.activeInHierarchy)
				{
					done.Add(id);
				}
				continue;
			}
			done.Add(id);
			P2DeathTint.Paint(s, on, shift);
			if (logged.Count < 60 && logged.Add("child " + s.name + (on ? " on" : " off")))
			{
				Renderer r = s.GetComponent<Renderer>();
				Plugin.Log.LogInfo($"[Tint] P2 own: '{Path(s.transform, p2.transform)}' is drawn as Hornet without P2's colours (material '{(r != null && r.sharedMaterial != null ? r.sharedMaterial.name : "-")}'): {(on ? "P2's colours" : "P1's colours")} set");
			}
		}
		found.Clear();
	}

	// Diagnostic only: each material P2's body is drawn with, once.
	private static void Body(bool on)
	{
		Material m = rootRenderer != null ? rootRenderer.sharedMaterial : null;
		if (m == null)
		{
			return;
		}
		bool shown = rootRenderer.enabled;
		if (m == lastBody && shown == lastShown)
		{
			return;
		}
		lastBody = m;
		lastShown = shown;
		if (logged.Count >= 60 || !logged.Add("body " + m.name + (on ? " on" : " off") + (shown ? " shown" : " hidden")))
		{
			return;
		}
		bool can = m.shader != null && m.shader.keywordSpace.FindKeyword("CAN_HUESHIFT").isValid;
		Plugin.Log.LogInfo($"[Tint] P2 own: body drawn with material '{m.name}', shader '{(m.shader != null ? m.shader.name : "-")}' (hue shift {(can ? "supported" : "NOT supported")}, {(m.IsKeywordEnabled("CAN_HUESHIFT") ? "on" : "off")}; P2 should be {(on ? "recoloured" : "red")}); body renderer {(rootRenderer.enabled ? "shown" : "hidden")}");
	}

	private static string Path(Transform t, Transform top)
	{
		string p = t.name;
		for (Transform u = t.parent; u != null && u != top; u = u.parent)
		{
			p = u.name + "/" + p;
		}
		return p;
	}
}
