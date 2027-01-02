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
using GlobalSettings;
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

	internal static HeroController Inside(MaggotRegion region) => insideHero(region);

	private static readonly List<MaggotRegion> regions =
		(List<MaggotRegion>)AccessTools.Field(typeof(MaggotRegion), "_insideRegions").GetValue(null);

	// This hero is in maggot water (MaggotRegion.IsInsideAny is true for either).
	internal static bool InWater(HeroController h)
	{
		if (h == null)
		{
			return false;
		}
		for (int i = 0; i < regions.Count; i++)
		{
			if (regions[i] != null && insideHero(regions[i]) == h) return true;
		}
		return MaggotCharmPerPlayer.IsSecond(h);
	}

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
		MaggotCharmPerPlayer.EnterSecond(__instance, hc);
		return false;
	}

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroExitedWater")]
	private static bool ExitPrefix(MaggotRegion __instance, HeroController hc, out HeroController __state)
	{
		__state = Acting;
		HeroController inside = insideHero(__instance);
		MaggotCharmPerPlayer.LeaveSecond(hc);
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
		if (h2 == null || __instance == h2)
		{
			return;
		}
		MaggotCharmPerPlayer.Restore(h2, "P1's bench or respawn");
		if (!h2.cState.isMaggoted)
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
		if (p2 == null || !Coop.Bind())
		{
			return;
		}
		MaggotCharmPerPlayer.Restore(p2, "her bench rest");
		if (!p2.cState.isMaggoted)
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

// The Maggot Charm wears out in PlayerData.MaggotCharmHits (3 = spent), one count for the save: in co-op either player
// wore out both charms, and maggot water asked for P1's charm when P2 fell in. Here each player has her own count
// (swapped with the mod's player context, like silk) and the water runs in the context of whoever is in it.
[HarmonyPatch]
internal static class MaggotCharmPerPlayer
{
	internal const int Spent = 3; // as in the game
	internal static int P2Hits => p2In && PlayerData.instance != null ? PlayerData.instance.MaggotCharmHits : p2Hits;
	internal static bool IsSecond(HeroController h) => second != null && second == h;
	private static int p1Hits, p2Hits;
	private static bool p2In;
	private static Coroutine wear;
	private static MaggotRegion wearRegion;
	private static HeroController second; // in maggot water while the region tracks the other one
	private static readonly Action<HeroController> reset =
		AccessTools.MethodDelegate<Action<HeroController>>(AccessTools.Method(typeof(HeroController), "ResetMaggotCharm"));

	private static System.Reflection.MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.PlayerContext"), "SwapShared") ?? throw new MissingMethodException("PlayerContext.SwapShared");
	}

	private static void Postfix(bool toP2)
	{
		PlayerData pd = PlayerData.instance;
		if (pd == null)
		{
			p2In = false;
			return;
		}
		if (toP2 == p2In)
		{
			return;
		}
		p2In = toP2;
		if (toP2)
		{
			p1Hits = pd.MaggotCharmHits;
			pd.MaggotCharmHits = p2Hits;
		}
		else
		{
			if (pd.MaggotCharmHits != p2Hits)
			{
				p2Hits = pd.MaggotCharmHits;
				Plugin.Log.LogInfo($"[Maggots] P2's charm wear {p2Hits}/{Spent} (P1's {p1Hits}/{Spent})");
			}
			pd.MaggotCharmHits = p1Hits;
		}
	}

	// As good as new, as the game does for P1 at a bench or after dying.
	internal static void Restore(HeroController h, string why)
	{
		Coop.RunAs(h, () =>
		{
			if (PlayerData.instance == null || PlayerData.instance.MaggotCharmHits == 0)
			{
				return;
			}
			reset(h);
			Plugin.Log.LogInfo($"[Maggots] P2's charm restored ({why})");
		});
	}

	private static bool Protected() => Gameplay.MaggotCharm.IsEquipped && PlayerData.instance.MaggotCharmHits < Spent;

	// The region tracks one hero; the other one's charm is worn by this.
	internal static void EnterSecond(MaggotRegion region, HeroController hc)
	{
		bool safe = false;
		Coop.RunAs(hc, () =>
		{
			if (Protected())
			{
				hc.AddToMaggotCharmTimer(Gameplay.MaggotCharmEnterWaterAddTime);
				safe = true;
			}
			else
			{
				hc.SetIsMaggoted(true);
			}
		});
		Plugin.Log.LogInfo($"[Maggots] second player in the same maggot water: {(safe ? "her own charm protects her" : "maggoted")}; the region keeps tracking the first one");
		if (safe)
		{
			LeaveSecond(hc); // left and back before the old routine noticed: never two at once
			second = hc;
			wearRegion = region;
			wear = region.StartCoroutine(WearSecond(hc));
			EventRegister.SendEvent(EventRegisterEvents.MaggotCheck); // the game's enter code, which sends it, is skipped
		}
	}

	internal static void LeaveSecond(HeroController hc)
	{
		if (second == hc)
		{
			second = null;
			if (wear != null && wearRegion != null)
			{
				wearRegion.StopCoroutine(wear);
			}
			wear = null;
			wearRegion = null;
			EventRegister.SendEvent(EventRegisterEvents.MaggotCheck);
		}
	}

	private static System.Collections.IEnumerator WearSecond(HeroController hc)
	{
		bool worn = false;
		Action step = () =>
		{
			hc.AddToMaggotCharmTimer(Time.deltaTime);
			if (!Protected())
			{
				worn = true;
				hc.SetIsMaggoted(true);
			}
		};
		yield return null;
		while (!worn && hc != null && second == hc && hc.cState.swimming)
		{
			Coop.RunAs(hc, step);
			yield return null;
		}
		if (second == hc)
		{
			second = null;
			wear = null;
			wearRegion = null;
			EventRegister.SendEvent(EventRegisterEvents.MaggotCheck);
		}
	}

	internal static void NewP2()
	{
		p2Hits = 0;
		p2In = false;
		second = null;
	}
}

[HarmonyPatch]
internal static class MaggotCharmNewP2
{
	private static System.Reflection.MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopSilk"), "OnP2Spawned") ?? throw new MissingMethodException("CoopSilk.OnP2Spawned");
	}

	private static void Postfix() => MaggotCharmPerPlayer.NewP2();
}

// The water's enter/leave code and its per-frame charm wear, in the context of the hero in the water.
[HarmonyPatch(typeof(MaggotRegion))]
internal static class MaggotRegionContext
{
	private static void Enter(HeroController hc, out bool entered)
	{
		entered = hc != null && Coop.Bind() && Coop.P2Exists() && hc == Coop.P2Hero() && !Coop.InP2();
		if (entered)
		{
			Coop.EnterP2();
		}
	}

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroEnteredWater")]
	private static void EnteredPrefix(HeroController hc, out bool __state) => Enter(hc, out __state);

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroExitedWater")]
	private static void ExitedPrefix(HeroController hc, out bool __state) => Enter(hc, out __state);

	[HarmonyFinalizer]
	[HarmonyPatch("OnHeroEnteredWater")]
	private static Exception EnteredFinalizer(bool __state, Exception __exception) => Leave(__state, __exception);

	[HarmonyFinalizer]
	[HarmonyPatch("OnHeroExitedWater")]
	private static Exception ExitedFinalizer(bool __state, Exception __exception) => Leave(__state, __exception);

	private static Exception Leave(bool entered, Exception e)
	{
		if (entered)
		{
			Coop.ExitP2();
		}
		return e;
	}
}

// The water's per-frame charm wear, in the context of the hero the region tracks now. On the coroutine's MoveNext, not on
// HeroInMaggotRegion: that one only creates it, and a patch on it was "applied" but never ran (2027-01-02: P2's water wore
// out P1's charm); probably so small that the runtime inlines it into its caller.
[HarmonyPatch]
internal static class MaggotWearContext
{
	private static AccessTools.FieldRef<object, MaggotRegion> regionOf;
	private static bool logged;

	private static System.Reflection.MethodBase TargetMethod()
	{
		System.Reflection.MethodInfo next = AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(MaggotRegion), "HeroInMaggotRegion"))
			?? throw new MissingMethodException("MaggotRegion.HeroInMaggotRegion.MoveNext");
		regionOf = AccessTools.FieldRefAccess<object, MaggotRegion>(AccessTools.Field(next.DeclaringType, "<>4__this"));
		return next;
	}

	private static void Prefix(object __instance, out bool __state)
	{
		__state = false;
		if (!Coop.Bind() || !Coop.P2Exists() || Coop.InP2())
		{
			return;
		}
		MaggotRegion region = regionOf(__instance);
		if (region != null && MaggotRegionSpool.Inside(region) == Coop.P2Hero())
		{
			Coop.EnterP2();
			__state = true;
			if (!logged)
			{
				logged = true;
				Plugin.Log.LogInfo("[Maggots] the water wears P2's own charm (logged once)");
			}
		}
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			Coop.ExitP2();
		}
		return __exception;
	}
}

// Maggots from something that isn't water (the Chef's maggot blob): the FSM action acts on HeroController.instance, P1
// whenever the blob's own FSM runs, whoever it hit. Here on the player nearest to it. A hero's own FSMs (bind) already
// run in her context and the bench only clears them.
[HarmonyPatch]
internal static class MaggotHitVictim
{
	private static System.Reflection.MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("HutongGames.PlayMaker.Actions.SetHeroMaggoted") ?? AccessTools.TypeByName("SetHeroMaggoted"), "OnEnter")
			?? throw new MissingMethodException("SetHeroMaggoted.OnEnter");
	}

	private static void Prefix(HutongGames.PlayMaker.FsmStateAction __instance, HutongGames.PlayMaker.FsmBool ___Value, out bool __state)
	{
		__state = false;
		GameObject owner = __instance.Owner;
		if (___Value == null || !___Value.Value || owner == null || !OutOfRoom.Bind() || !Coop.P2Exists() || Coop.InP2())
		{
			return;
		}
		HeroController h1 = Coop.P1Hero(), h2 = Coop.P2Hero();
		if (h1 == null || h2 == null || !h2.gameObject.activeInHierarchy || OutOfRoom.DownOrParked(true) || owner.transform.IsChildOf(h1.transform))
		{
			return;
		}
		Vector2 at = owner.transform.position;
		float d1 = OutOfRoom.DownOrParked(false) ? float.MaxValue : Vector2.Distance(at, h1.transform.position);
		float d2 = Vector2.Distance(at, h2.transform.position);
		bool p2 = d2 < d1;
		Plugin.Log.LogInfo($"[Maggots] '{owner.name}' throws maggots: on {(p2 ? "P2" : "P1")}, the nearest (P1 {d1:0.0}, P2 {d2:0.0})");
		if (p2)
		{
			Coop.EnterP2();
			__state = true;
		}
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			Coop.ExitP2();
		}
		return __exception;
	}
}
