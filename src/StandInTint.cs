// Algunas secuencias esconden el cuerpo del héroe y dibujan en su lugar una Hornet aparte, propia de la escena: en el
// santuario de un emblema ('Crest Get Shrine', p. ej. el del Arquitecto en Under_20) el FSM apaga el MeshRenderer del
// héroe (SetMeshRenderer) y activa 'Crest Get Hornet', que hace la animación de clavarse y atar el emblema. Esa copia
// no lleva el cambio de tono del mod co-op: si P2 pulsa el santuario, el mod intercambia a las dos (P1 hace la
// secuencia en el sitio de P2 con los colores de P2, P2 queda en el de P1 con los de P1) y la copia salía roja: dos
// Hornets rojas en pantalla. Aquí: cuando un FSM de fuera esconde el cuerpo de un héroe, las Hornets de su escena
// (tk2dSprite con material de héroe o con "Hornet" en el nombre) reciben los colores que tiene ese héroe en ese momento,
// y se mantienen mientras su cuerpo siga escondido. Log: [Tint] stand-in.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(SetMeshRenderer), nameof(SetMeshRenderer.OnEnter))]
internal static class StandInTint
{
	internal static ConfigEntry<bool> Enabled;

	private const float WatchSeconds = 120f;

	private static Func<HeroController> p1Hero;

	// The stand-ins being kept in a hero's colours, and whose body they stand in for.
	private static readonly List<tk2dSprite> watched = new List<tk2dSprite>();
	private static HeroController watchedHero;
	private static Renderer watchedBody;
	private static bool watchedIsP2;
	private static float watchUntil = -1f;

	private static readonly List<tk2dSprite> found = new List<tk2dSprite>();
	private static readonly HashSet<string> logged = new HashSet<string>();
	private static readonly System.Text.StringBuilder sb = new System.Text.StringBuilder();

	private static HeroController P1()
	{
		if (p1Hero == null)
		{
			try
			{
				p1Hero = AccessTools.MethodDelegate<Func<HeroController>>(
					AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerContext"), "P1"));
			}
			catch (Exception)
			{
				p1Hero = () => HeroController.UnsafeInstance;
			}
		}
		return p1Hero();
	}

	private static void Postfix(SetMeshRenderer __instance)
	{
		try
		{
			if (Enabled == null || !Enabled.Value || __instance.Fsm == null || __instance.gameObject == null)
			{
				return;
			}
			GameObject target = __instance.Fsm.GetOwnerDefaultTarget(__instance.gameObject);
			if (target == null)
			{
				return;
			}
			HeroController p1 = P1();
			HeroController p2 = P2DeathTint.P2();
			bool isP2;
			HeroController hero;
			if (p2 != null && target == p2.gameObject)
			{
				isP2 = true;
				hero = p2;
			}
			else if (p1 != null && target == p1.gameObject)
			{
				isP2 = false;
				hero = p1;
			}
			else
			{
				return;
			}
			GameObject owner = __instance.Fsm.GameObject;
			// The hero's own FSMs hiding her body draw nothing in her place.
			if (owner == null || owner.transform.IsChildOf(hero.transform))
			{
				return;
			}
			if (__instance.active != null && __instance.active.Value)
			{
				return; // body shown again: the watch ends on its own in the tick
			}
			Collect(owner, p1, p2);
			bool on = P2DeathTint.HeroColours(isP2, out float shift);
			string who = isP2 ? "P2" : "P1";
			string key = owner.name + "/" + __instance.Fsm.Name + "/" + (__instance.State != null ? __instance.State.Name : "-");
			if (logged.Add(key))
			{
				// One-time diagnostic per sequence: what Hornet-looking sprites the scene has and their colour state.
				sb.Length = 0;
				foreach (tk2dSprite s in found)
				{
					sb.Append(sb.Length == 0 ? "" : ", ").Append('\'').Append(s.name).Append("' active=")
						.Append(s.gameObject.activeInHierarchy).Append(" hue=").Append(s.HasKeyword("CAN_HUESHIFT") ? "on" : "off");
				}
				bool swappedNow = P2DeathTint.HeroColours(false, out _);
				Plugin.Log.LogInfo($"[Tint] stand-in: '{key}' hides {who}'s body ({who} drawn in {(on ? "P2's colours" : "P1's colours")}"
					+ $"{(swappedNow ? ", colours swapped: P2 interacting in P1's place" : "")}); "
					+ $"Hornet stand-ins in the scene: {(found.Count == 0 ? "none" : sb.ToString())}"
					+ (found.Count == 0 ? "" : $": they get {who}'s colours while the body is hidden"));
			}
			if (found.Count == 0)
			{
				return;
			}
			watched.Clear();
			watched.AddRange(found);
			found.Clear();
			watchedHero = hero;
			watchedBody = hero.GetComponent<MeshRenderer>();
			watchedIsP2 = isP2;
			watchUntil = Time.unscaledTime + WatchSeconds;
			// Now, before the stand-in is first drawn (it is usually switched on by the same state, right after).
			Keep(on, shift);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tint] stand-in: " + e.Message);
		}
	}

	// The scene's Hornet-looking tk2d sprites outside both heroes, found from the sequence owner's root.
	private static void Collect(GameObject owner, HeroController p1, HeroController p2)
	{
		found.Clear();
		owner.transform.root.GetComponentsInChildren(true, found);
		Filter(owner, p1, p2);
		if (found.Count == 0)
		{
			// Not under the same root: look through the owner's whole scene (once per hide, not per frame).
			found.AddRange(UnityEngine.Object.FindObjectsByType<tk2dSprite>(FindObjectsInactive.Include, FindObjectsSortMode.None));
			Filter(owner, p1, p2);
		}
	}

	private static void Filter(GameObject owner, HeroController p1, HeroController p2)
	{
		for (int i = found.Count - 1; i >= 0; i--)
		{
			tk2dSprite s = found[i];
			if (s == null || s.gameObject.scene != owner.scene || !LooksLikeHornet(s)
				|| (p1 != null && s.transform.IsChildOf(p1.transform))
				|| (p2 != null && s.transform.IsChildOf(p2.transform)))
			{
				found.RemoveAt(i);
			}
		}
	}

	internal static bool LooksLikeHornet(tk2dSprite s)
	{
		if (s.name.IndexOf("Hornet", StringComparison.OrdinalIgnoreCase) >= 0 && s.GetComponent<tk2dSpriteAnimator>() != null)
		{
			return true;
		}
		Renderer r = s.GetComponent<Renderer>();
		Material m = r != null ? r.sharedMaterial : null;
		return m != null && m.IsKeywordEnabled("IS_HERO");
	}

	private static void Keep(bool on, float shift)
	{
		for (int i = watched.Count - 1; i >= 0; i--)
		{
			tk2dSprite s = watched[i];
			if (s == null)
			{
				watched.RemoveAt(i);
				continue;
			}
			if (P2DeathTint.HasColours(s, on, shift))
			{
				continue;
			}
			P2DeathTint.Paint(s, on, shift);
			if (logged.Add("set " + s.name + (on ? " on" : " off")))
			{
				Plugin.Log.LogInfo($"[Tint] stand-in '{s.name}' for {(watchedIsP2 ? "P2" : "P1")}: {(on ? "P2's colours" : "P1's colours")}"
					+ $" (active {s.gameObject.activeInHierarchy})");
			}
		}
	}

	// Late tick: while the hero's body stays hidden, keep its stand-ins in that hero's current colours (cheap compare,
	// no allocations). Ends when the body is shown again, the objects go away, or after a long while.
	internal static void LateTick()
	{
		if (watchUntil < 0f)
		{
			return;
		}
		Renderer body = watchedBody;
		if (Enabled == null || !Enabled.Value || watchedHero == null || body == null || Time.unscaledTime > watchUntil || watched.Count == 0)
		{
			Stop();
			return;
		}
		bool on = P2DeathTint.HeroColours(watchedIsP2, out float shift);
		Keep(on, shift);
		if (body.enabled)
		{
			// Body back: one last pass done above (a stand-in still fading out keeps the colours), then stop.
			Stop();
		}
	}

	private static void Stop()
	{
		watched.Clear();
		watchedHero = null;
		watchedBody = null;
		watchUntil = -1f;
	}
}
