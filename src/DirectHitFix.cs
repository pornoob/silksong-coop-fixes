// Golpes "directos" (DamageHeroDirectly) y engranajes (CogMultiHitter) en co-op.
//
// 1) DamageHeroDirectly (V1/V2/V3) es la acción de FSM que usan el vapor ('Damager'), la niebla ('Fog Damager'),
//    agarres y algunos tajos: siempre le pega a HeroController.instance = P1. El mod solo la corrige para FSMs de
//    enemigos y elige por la posición del objeto, no por quién lo toca. Aquí solo marcamos que el golpe viene de
//    ahí; HitFixPatch decide con los colliders y se lo pasa a P2 si P2 es la que lo toca (ver HitFix.cs).
// 2) Los engranajes: al tocarlos P2, el juego mira y limpia PlayerData.isInvincible fuera del contexto de P2
//    (o sea, el de P1). El golpe a P2 quedaba "ignored: PlayerData.isInvincible", y P2 se quedaba pegada en
//    'Roar and Wound States: Wound Start' sin control, esperando un daño que no llegaba. Ahora el toque y el daño
//    del engranaje a P2 corren en el contexto de P2.
// 3) Red de seguridad: P2 más de 3 s en 'Wound Start' sin control -> se cancela esa FSM y recupera el control.
using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class DirectHitMark
{
	// >0 while a DamageHeroDirectly action runs (TakeDamage is called from inside it).
	internal static int Depth;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		foreach (string n in new[] { "DamageHeroDirectly", "DamageHeroDirectlyV2", "DamageHeroDirectlyV3" })
		{
			Type t = AccessTools.TypeByName("HutongGames.PlayMaker.Actions." + n);
			MethodInfo m = t != null ? AccessTools.DeclaredMethod(t, "OnEnter") : null;
			if (m != null)
			{
				yield return m;
			}
		}
	}

	// Not marked when the action runs in P1's own FSMs ('Roar and Wound States: Final Hit' after a real wound on
	// P1): that hit is P1's even if she drifted from the source.
	private static void Prefix(object __instance, out bool __state)
	{
		__state = false;
		try
		{
			GameObject owner = (__instance as HutongGames.PlayMaker.FsmStateAction)?.Fsm?.GameObject;
			HeroController p1 = HeroController.UnsafeInstance;
			if (owner != null && p1 != null && owner.transform.IsChildOf(p1.transform))
			{
				return;
			}
		}
		catch (Exception) { }
		__state = true;
		Depth++;
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state && Depth > 0) Depth--;
		return __exception;
	}
}

[HarmonyPatch]
internal static class CogP2Context
{
	private static bool inner;
	private static MethodInfo trigger, damage;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type t = AccessTools.TypeByName("CogMultiHitter");
		trigger = t != null ? AccessTools.DeclaredMethod(t, "OnTriggerEnter2D") : null;
		damage = t != null ? AccessTools.DeclaredMethod(t, "DamageHeroDirectly") : null;
		if (trigger != null) yield return trigger;
		if (damage != null) yield return damage;
	}

	private static HeroController P2() => Coop.P2Exists != null && Coop.P2Exists() ? Coop.P2Hero() : null;

	// Re-runs the original call inside P2's context when it concerns P2 and we aren't in it yet.
	private static bool Prefix(object __instance, object[] __args, MethodBase __originalMethod)
	{
		if (inner)
		{
			return true;
		}
		try
		{
			if (!Coop.Bind()) return true;
			HeroController p2 = P2();
			if (p2 == null || Coop.InP2())
			{
				return true;
			}
			HeroController hc = __args[0] as HeroController;
			if (hc == null && __args[0] is Collider2D col && col != null)
			{
				// Only the hero box (layer 20) counts for the cog; P2's slashes and tools also enter the trigger.
				if (col.gameObject.layer != 20) return true;
				hc = col.GetComponentInParent<HeroController>();
			}
			if (hc == null || hc != p2)
			{
				return true;
			}
			bool isDamage = __originalMethod.Name == "DamageHeroDirectly";
			Plugin.Log.LogInfo($"[Cog] {(isDamage ? "damage" : "touch")} from '{((Component)__instance).name}' on P2: running it in P2's context");
			inner = true;
			try
			{
				Coop.RunAs(p2, () => ((MethodInfo)__originalMethod).Invoke(__instance, __args));
			}
			catch (TargetInvocationException e)
			{
				// The original already ran (and threw) in P2's context: don't run it a second time.
				Plugin.Log.LogWarning("[Cog] the game's own code threw in P2's context: " + (e.InnerException ?? e));
			}
			finally
			{
				inner = false;
			}
			return false;
		}
		catch (Exception e)
		{
			inner = false;
			Plugin.Log.LogWarning("[Cog] P2 context failed, left as is: " + e.Message);
			return true;
		}
	}
}

internal static class WoundUnstick
{
	private static float stuckFor;

	internal static void Tick()
	{
		if (!Coop.Bind()) return;
		HeroController p2 = Coop.P2Exists != null && Coop.P2Exists() ? Coop.P2Hero() : null;
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.cState.dead || p2.cState.hazardDeath || p2.cState.transitioning
			|| GameManager.instance == null || GameManager.instance.GameState != GameState.PLAYING)
		{
			stuckFor = 0f;
			return;
		}
		PlayMakerFSM roar = null;
		foreach (PlayMakerFSM f in p2.GetComponents<PlayMakerFSM>())
		{
			if (f != null && f.FsmName == "Roar and Wound States")
			{
				roar = f;
			}
		}
		bool stuck = roar != null && roar.ActiveStateName == "Wound Start" && (p2.controlReqlinquished || !p2.acceptingInput);
		stuckFor = stuck ? stuckFor + Time.deltaTime : 0f;
		if (stuckFor < 3f)
		{
			return;
		}
		stuckFor = 0f;
		Plugin.Log.LogInfo("[Wound fix] P2 stuck 3s in 'Roar and Wound States: Wound Start' without control (a hit that never landed); giving control back");
		Coop.RunAs(p2, () =>
		{
			roar.SendEvent("FSM CANCEL");
			if (p2.controlReqlinquished) p2.RegainControl();
			if (!p2.acceptingInput) p2.AcceptInput();
			// 'Wound Start' leaves her without gravity and invincible (that is what swallowed the hit).
			p2.AffectedByGravity(true);
			Rigidbody2D rb = p2.GetComponent<Rigidbody2D>();
			if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = p2.DEFAULT_GRAVITY;
			if (PlayerData.instance != null) PlayerData.instance.isInvincible = false;
			p2.StartAnimationControl();
		});
	}
}
