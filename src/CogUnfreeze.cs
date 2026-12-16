// Engranajes móviles (CogMultiHitter) que se quedaban quietos para siempre tras golpear a P2.
//
// Al tocar a una heroína, el engranaje congela su movimiento (VectorCurveAnimator.FreezePosition = true) y solo
// lo suelta en el evento OnHazardRespawn de ESA heroína. P2 no hace el respawn por peligro del juego (el mod la
// devuelve junto a P1), así que ese evento nunca llega y el engranaje queda congelado. Aquí se apunta cada engranaje
// que tocó a P2 y, cuando P2 ya volvió (o como tope a los 4 s), se llama al propio OnHeroHazardRespawn() del
// engranaje (FreezePosition = false + CancelDelay). FreezePosition solo salta el SetPosition del cuadro; el tiempo
// de la curva sigue corriendo, así que basta con ponerlo en false para que reanude.
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class CogUnfreeze
{
	private struct Entry
	{
		public CogMultiHitter Cog;
		public float Time;
	}

	private static readonly List<Entry> touched = new List<Entry>();
	private static readonly HashSet<int> logged = new HashSet<int>();
	private static AccessTools.FieldRef<CogMultiHitter, HeroController> damagingHc;
	private static AccessTools.FieldRef<CogMultiHitter, VectorCurveAnimator> cogAnimator;
	private static Action<CogMultiHitter> release;
	private static bool hooked, warned;

	private static System.Reflection.MethodBase TargetMethod()
	{
		damagingHc = AccessTools.FieldRefAccess<CogMultiHitter, HeroController>("damagingHc");
		cogAnimator = AccessTools.FieldRefAccess<CogMultiHitter, VectorCurveAnimator>("cogAnimator");
		release = AccessTools.MethodDelegate<Action<CogMultiHitter>>(AccessTools.DeclaredMethod(typeof(CogMultiHitter), "OnHeroHazardRespawn"));
		return AccessTools.DeclaredMethod(typeof(CogMultiHitter), "OnTriggerEnter2D");
	}

	private static HeroController P2() => Coop.P2Exists != null && Coop.P2Exists() ? Coop.P2Hero() : null;

	// Runs twice for a P2 touch (CogP2Context re-invokes the original inside P2's context): no duplicates.
	private static void Postfix(CogMultiHitter __instance)
	{
		try
		{
			if (!Coop.Bind()) return;
			HeroController p2 = P2();
			if (p2 == null || damagingHc(__instance) != p2) return;
			if (!hooked)
			{
				hooked = true;
				SceneManager.activeSceneChanged += (_, __) => { touched.Clear(); logged.Clear(); };
			}
			for (int i = 0; i < touched.Count; i++)
			{
				if (touched[i].Cog == __instance)
				{
					touched[i] = new Entry { Cog = __instance, Time = Time.time };
					return;
				}
			}
			touched.Add(new Entry { Cog = __instance, Time = Time.time });
		}
		catch (Exception e)
		{
			Warn(e);
		}
	}

	internal static void Tick()
	{
		if (touched.Count == 0) return;
		try
		{
			HeroController p2 = Coop.Bind() ? P2() : null;
			bool p2Gone = p2 == null || !p2.gameObject.activeInHierarchy;
			bool p2Back = p2Gone || (!p2.cState.hazardDeath && !p2.cState.hazardRespawning);
			for (int i = touched.Count - 1; i >= 0; i--)
			{
				Entry e = touched[i];
				CogMultiHitter cog = e.Cog;
				if (cog == null)
				{
					touched.RemoveAt(i);
					continue;
				}
				HeroController hc = damagingHc(cog);
				VectorCurveAnimator anim = cogAnimator(cog);
				// Someone else touched it since (P1: her own hazard respawn releases it), or the game already released it.
				// (With P2 gone, a live damagingHc that isn't P1 can only be P2's leftover object.)
				bool other = hc != null && hc != p2 && (p2 != null || hc == HeroController.UnsafeInstance);
				if (other || (hc == null && (anim == null || !anim.FreezePosition)))
				{
					touched.RemoveAt(i);
					continue;
				}
				float since = Time.time - e.Time;
				if (!((since >= 0.5f && p2Back) || since >= 4f))
				{
					continue;
				}
				touched.RemoveAt(i);
				release(cog);
				if (logged.Add(cog.GetInstanceID()))
				{
					Plugin.Log.LogInfo($"[Cog] '{cog.name}' released after hitting P2 (the game only releases it on the hero's own hazard respawn, which P2 doesn't do)");
				}
			}
		}
		catch (Exception e)
		{
			touched.Clear();
			Warn(e);
		}
	}

	private static void Warn(Exception e)
	{
		if (warned) return;
		warned = true;
		Plugin.Log.LogWarning("[Cog] unfreeze failed (warned once): " + e);
	}
}
