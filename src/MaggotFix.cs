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
		Transform t1 = h1.transform, t2 = h2.transform;
		int n1 = 0, n2 = 0;
		foreach (EventRegister r in list.ToArray())
		{
			if (r == null || (excludeGameObject && r.gameObject == excludeGameObject))
			{
				continue;
			}
			bool inP2 = Coop.InP2();
			if (r.transform.IsChildOf(t2) && !inP2)
			{
				n2++;
				Coop.EnterP2();
				try { r.ReceiveEvent(); }
				finally { Coop.ExitP2(); }
			}
			else if (r.transform.IsChildOf(t1) && inP2)
			{
				n1++;
				Coop.SuspendP2();
				try { r.ReceiveEvent(); }
				finally { Coop.ResumeP2(); }
			}
			else
			{
				r.ReceiveEvent();
			}
		}
		if (!logged && (n1 > 0 || n2 > 0))
		{
			logged = true;
			Plugin.Log.LogInfo($"[Maggots] MAGGOT CHECK delivered to each player's FSMs in her own context (P1 {n1}, P2 {n2} switched; logged once)");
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

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroExitedWater")]
	private static void ExitPrefix(HeroController hc, out HeroController __state)
	{
		__state = Acting;
		Acting = hc;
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
		Plugin.Log.LogInfo($"[Maggots] {who} maggoted {value} (now P1 {(h1 != null && h1.cState.isMaggoted)}, P2 {(h2 != null && h2.cState.isMaggoted)}; P2 context {Coop.InP2()})");
	}
}
