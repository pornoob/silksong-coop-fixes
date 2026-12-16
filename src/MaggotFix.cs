// Aguas con gusanos (Camino del Pecador): caer en ellas deja a la jugadora "con gusanos" (cState.isMaggoted, por héroe):
// no puede sanarse y la seda se tiñe. En co-op se veía en las dos:
// - "MAGGOT CHECK" (EventRegister) llega a las FSM de ambas y se procesa en el contexto de quien lo mandó,
//   así que las FSM de la otra leen el estado equivocado. Aquí cada receptor que cuelga de una jugadora lo
//   recibe en el contexto de esa jugadora (P2 en EnterP2, P1 con SuspendP2), y vuelve a comprobar su propio estado.
// - MaggotRegion marca el carrete de seda compartido (el HUD de P1) con SilkSpool.AddUsing(Maggot) también cuando
//   quien entra es P2. Eso se omite para P2 (y su RemoveUsing correspondiente).
// El log marca con "[Maggots]" quién queda con gusanos y quién no.
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class Coop
{
	private static bool bound, failed;
	internal static Func<bool> P2Exists;
	internal static Func<HeroController> P2Hero;
	internal static Func<HeroController> P1Hero;
	internal static Func<bool> InP2;
	internal static Action EnterP2, ExitP2, SuspendP2, ResumeP2;

	// Runs action in the given hero's context (P2: EnterP2; P1 while in P2 context: SuspendP2).
	internal static void RunAs(HeroController hero, Action action)
	{
		bool isP2 = hero != null && hero == P2Hero();
		bool inP2 = InP2();
		if (isP2 && !inP2)
		{
			EnterP2();
			try { action(); }
			finally { ExitP2(); }
		}
		else if (!isP2 && inP2)
		{
			SuspendP2();
			try { action(); }
			finally { ResumeP2(); }
		}
		else
		{
			action();
		}
	}

	internal static bool Bind()
	{
		if (bound) return true;
		if (failed) return false;
		try
		{
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
			P2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
			P2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
			P1Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
			InP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(ctx, "InP2"));
			EnterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
			ExitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
			SuspendP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "SuspendP2"));
			ResumeP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "ResumeP2"));
			bound = true;
			return true;
		}
		catch (Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Coop] SilksongCoop internals not found: " + e.Message);
			return false;
		}
	}
}

[HarmonyPatch(typeof(EventRegister), "SendEvent", new Type[] { typeof(int), typeof(GameObject) })]
internal static class MaggotCheckRouting
{
	private static readonly Dictionary<int, List<EventRegister>> Registers =
		(Dictionary<int, List<EventRegister>>)AccessTools.Field(typeof(EventRegister), "_eventRegister")?.GetValue(null);
	private static bool logged;
	internal static string DiagCounts()
	{
		if (Registers == null)
		{
			return "game EventRegister n/a";
		}
		int sum = 0;
		foreach (List<EventRegister> l in Registers.Values)
		{
			sum += l?.Count ?? 0;
		}
		return $"game EventRegister {Registers.Count} keys ({sum} items)";
	}

	private static bool Prefix(int eventNameHash, GameObject excludeGameObject)
	{
		if (eventNameHash != EventRegisterEvents.MaggotCheck || Registers == null || !Coop.Bind() || !Coop.P2Exists())
		{
			return true;
		}
		HeroController h1 = Coop.P1Hero();
		HeroController h2 = Coop.P2Hero();
		if (h1 == null || h2 == null || h1 == h2)
		{
			return true;
		}
		if (!Registers.TryGetValue(eventNameHash, out List<EventRegister> list))
		{
			return false;
		}
		Transform t2 = h2.transform;
		int n1 = 0, n2 = 0;
		foreach (EventRegister r in list.ToArray())
		{
			if (r == null || (excludeGameObject && r.gameObject == excludeGameObject))
			{
				continue;
			}
			bool inP2 = Coop.InP2();
			bool ofP2 = r.transform.IsChildOf(t2);
			if (ofP2 && !inP2)
			{
				n2++;
				Coop.RunAs(h2, r.ReceiveEvent);
			}
			else if (!ofP2 && inP2)
			{
				// P1's FSMs and the shared HUD (maggot frame, charm) read P1.
				n1++;
				Coop.RunAs(h1, r.ReceiveEvent);
			}
			else
			{
				r.ReceiveEvent();
			}
		}
		if (!logged && (n1 > 0 || n2 > 0))
		{
			logged = true;
			Plugin.Log.LogInfo($"[Maggots] MAGGOT CHECK delivered to each player's FSMs in her own context (switched: {n1} to P1 context, {n2} to P2 context; logged once)");
		}
		return false;
	}
}

[HarmonyPatch(typeof(MaggotRegion))]
internal static class MaggotRegionSpool
{
	private static readonly AccessTools.FieldRef<MaggotRegion, HeroController> insideHero =
		AccessTools.FieldRefAccess<MaggotRegion, HeroController>("insideHero");

	// The hero MaggotRegion is acting for right now (null otherwise).
	internal static HeroController Acting;

	[HarmonyPrefix]
	[HarmonyPatch("StartHeroMaggoted")]
	private static void StartPrefix(MaggotRegion __instance, out HeroController __state)
	{
		__state = Acting;
		Acting = insideHero(__instance);
	}

	[HarmonyFinalizer]
	[HarmonyPatch("StartHeroMaggoted")]
	private static Exception StartFinalizer(HeroController __state, Exception __exception)
	{
		Acting = __state;
		return __exception;
	}

	// The game's static MaggotRegion.SetIsMaggoted uses HeroController.instance, which is P1 when P2 falls in:
	// apply it to the hero the region is acting for, in her own context.
	[HarmonyPrefix]
	[HarmonyPatch(nameof(MaggotRegion.SetIsMaggoted))]
	private static bool StaticSetPrefix(bool value)
	{
		HeroController acting = Acting;
		if (acting == null || acting == HeroController.instance || !Coop.Bind() || !Coop.P2Exists())
		{
			return true;
		}
		Coop.RunAs(acting, () => acting.SetIsMaggoted(value));
		return false;
	}

	// The region tracks a single hero. If the other one is already inside, the newcomer just gets the maggots
	// (no second set of silk-drain coroutines that would leave the first one's state behind when they leave).
	[HarmonyPrefix]
	[HarmonyPatch("OnHeroEnteredWater")]
	private static bool EnterWaterPrefix(MaggotRegion __instance, HeroController hc)
	{
		HeroController inside = insideHero(__instance);
		// A tracked hero who left without HeroExited (rescue, respawn, P2 parked) no longer counts as inside.
		if (inside == null || inside == hc || hc == null || !inside.cState.swimming)
		{
			return true;
		}
		Coop.RunAs(hc, () => hc.SetIsMaggoted(true));
		Plugin.Log.LogInfo($"[Maggots] second player in the same maggot water; only maggoted, the region keeps tracking the first one");
		return false;
	}

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroExitedWater")]
	private static bool ExitPrefix(MaggotRegion __instance, HeroController hc, out HeroController __state)
	{
		__state = Acting;
		HeroController inside = insideHero(__instance);
		if (inside != null && hc != null && inside != hc)
		{
			return false; // not the one the region tracks
		}
		Acting = hc;
		return true;
	}

	[HarmonyFinalizer]
	[HarmonyPatch("OnHeroExitedWater")]
	private static Exception ExitFinalizer(HeroController __state, Exception __exception)
	{
		Acting = __state;
		return __exception;
	}
}

[HarmonyPatch(typeof(SilkSpool))]
internal static class MaggotSpoolSkip
{
	private static bool loggedAdd;

	private static bool Skip(SilkSpool.SilkUsingFlags flags)
	{
		HeroController acting = MaggotRegionSpool.Acting;
		return acting != null && flags == SilkSpool.SilkUsingFlags.Maggot && Coop.Bind() && Coop.P2Exists() && acting == Coop.P2Hero();
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(SilkSpool.AddUsing))]
	private static bool AddPrefix(SilkSpool.SilkUsingFlags usingFlags, ref bool __result)
	{
		if (!Skip(usingFlags))
		{
			return true;
		}
		if (!loggedAdd)
		{
			loggedAdd = true;
			Plugin.Log.LogInfo("[Maggots] P2 in maggot water: P1's silk spool is no longer marked (logged once)");
		}
		__result = false;
		return false;
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(SilkSpool.RemoveUsing))]
	private static bool RemovePrefix(SilkSpool.SilkUsingFlags usingFlags, ref bool __result)
	{
		if (!Skip(usingFlags))
		{
			return true;
		}
		__result = false;
		return false;
	}
}

[HarmonyPatch(typeof(HeroController), nameof(HeroController.SetIsMaggoted))]
internal static class MaggotLog
{
	private static void Postfix(HeroController __instance, bool value)
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController h1 = Coop.P1Hero(), h2 = Coop.P2Hero();
		string who = __instance == h2 ? "P2" : (__instance == h1 ? "P1" : __instance.name);
		// The maggot screen border is one shared status: keep it while either player has maggots.
		bool any = (h1 != null && h1.cState.isMaggoted) || (h2 != null && h2.cState.isMaggoted);
		if (any)
		{
			StatusVignette.AddStatus(StatusVignette.StatusTypes.Maggoted);
		}
		else
		{
			StatusVignette.RemoveStatus(StatusVignette.StatusTypes.Maggoted);
		}
		Plugin.Log.LogInfo($"[Maggots] {who} maggoted {value} (now P1 {(h1 != null && h1.cState.isMaggoted)}, P2 {(h2 != null && h2.cState.isMaggoted)}; P2 context {Coop.InP2()})");
	}
}

// Curing: the game clears maggots in HeroController.ClearEffectsLite (bench rest, death respawn), but only for the
// hero it runs on, which is P1. P2 kept her maggots after both died or after resting, and the shared screen border
// stayed. Here P1's clear also clears P2's maggots, and so does P2's own bench rest in the mod (CoopBench.Burst).
[HarmonyPatch(typeof(HeroController), nameof(HeroController.ClearEffectsLite))]
internal static class MaggotCureWithP1
{
	private static void Postfix(HeroController __instance)
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController h2 = Coop.P2Hero();
		if (h2 == null || __instance == h2 || !h2.cState.isMaggoted)
		{
			return;
		}
		if (h2.cState.swimming && MaggotRegion.IsInsideAny)
		{
			return; // P2 is still in maggot water: curing her there would leave the region out of step
		}
		Coop.RunAs(h2, () => h2.SetIsMaggoted(false));
		Plugin.Log.LogInfo("[Maggots] P1's effects cleared (bench or respawn): P2's maggots cleared too");
	}
}

[HarmonyPatch]
internal static class MaggotCureP2Bench
{
	private static System.Reflection.MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "Burst") ?? throw new MissingMethodException("CoopBench.Burst");
	}

	private static void Postfix(HeroController p2)
	{
		if (p2 == null || !p2.cState.isMaggoted || !Coop.Bind())
		{
			return;
		}
		Coop.RunAs(p2, () => p2.SetIsMaggoted(false));
		Plugin.Log.LogInfo("[Maggots] P2 rested at a bench: P2's maggots cleared");
	}
}

// Cleansing water (UnMaggotRegion) ends with the static MaggotRegion.SetIsMaggoted(false), which uses
// HeroController.instance (P1). Its coroutine is wrapped so that, while it runs, the region acts for the hero it is cleaning.
[HarmonyPatch(typeof(UnMaggotRegion), "UnMaggot")]
internal static class UnMaggotForHero
{
	private static void Postfix(HeroController hero, ref System.Collections.IEnumerator __result)
	{
		__result = Wrap(__result, hero);
	}

	private static System.Collections.IEnumerator Wrap(System.Collections.IEnumerator inner, HeroController hero)
	{
		while (true)
		{
			HeroController prev = MaggotRegionSpool.Acting;
			MaggotRegionSpool.Acting = hero;
			bool more;
			try
			{
				more = inner.MoveNext();
			}
			finally
			{
				MaggotRegionSpool.Acting = prev;
			}
			if (!more)
			{
				yield break;
			}
			yield return inner.Current;
		}
	}
}
