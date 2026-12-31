// Agarres (Swamp Barnacle, Aqueduct_*): el agarre es, de principio a fin, de quien tocó la lengua.
// La FSM del bicho no agarra "a quien tocó" sino a la global 'Hero' (el objetivo que le puso el mod) y lee los botones
// del forcejeo de su contexto, siempre P1. Con el objetivo distinto de quien tocó: el agarrado saltaba a la posición del
// otro, el otro quedaba oculto o arrastrado, y P2 no podía soltarse. Aquí: B) el chequeo de la lengua se hace sobre quien
// tocó y se le asigna el bicho antes de que empiece; A) el objetivo no cambia durante el agarre y, si es P2, la FSM corre
// en su contexto; C) tras reasignar, la global se refresca en cada estado de ese cuadro; D) Rescue espera. Log [Grab owner].
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class GrabOwner
{
	internal static ConfigEntry<bool> Enabled;
	internal static bool On => Enabled != null && Enabled.Value;

	private const float TakeHold = 1.5f;    // as the mod's grab window
	private const float FreeSettle = 0.5f;
	private const float RescuePause = 15f;

	internal sealed class Entry
	{
		internal Transform Root;
		internal string Name;
		internal HeroController Owner;
		internal bool OwnerIsP1, Held, PinLogged, RescueLogged;
		internal float Start, FreeSince = -1f;
	}

	private static readonly List<Entry> entries = new List<Entry>();
	private static readonly List<Fsm> targets = new List<Fsm>();
	private static readonly List<PlayMakerFSM> comps = new List<PlayMakerFSM>();
	internal static int Count => entries.Count;
	// Hot path flag (every Fsm.EnterState reads it): a target was reassigned this frame.
	internal static bool StaleGlobals;

	private static bool looked, ok;
	private static MethodInfo forceTarget;
	private static Action<Fsm> begin;
	private static Action<Fsm, string> end;
	private static Func<Fsm, bool> holds;
	private static Func<bool> holdingP2;
	internal static Func<Fsm, bool> EnterGlobals;
	internal static Action<bool> LeaveGlobals;

	private static bool BindMod()
	{
		if (looked) return ok;
		looked = true;
		try
		{
			Type g = AccessTools.TypeByName("SilksongCoop.CoopGrab");
			Type hg = AccessTools.TypeByName("SilksongCoop.HeroGlobals");
			forceTarget = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopTargeting"), "ForceTarget");
			begin = AccessTools.MethodDelegate<Action<Fsm>>(AccessTools.Method(g, "Begin", new[] { typeof(Fsm) }));
			end = AccessTools.MethodDelegate<Action<Fsm, string>>(AccessTools.Method(g, "End", new[] { typeof(Fsm), typeof(string) }));
			holds = AccessTools.MethodDelegate<Func<Fsm, bool>>(AccessTools.Method(g, "Holds", new[] { typeof(Fsm) }));
			holdingP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(g, "HoldingP2"));
			EnterGlobals = AccessTools.MethodDelegate<Func<Fsm, bool>>(AccessTools.Method(hg, "EnterFsm"));
			LeaveGlobals = AccessTools.MethodDelegate<Action<bool>>(AccessTools.Method(hg, "LeaveFsm"));
			ok = forceTarget != null;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab owner] SilksongCoop internals not found, off: " + (e.InnerException ?? e).Message);
		}
		return ok;
	}

	private static Transform RootOf(Fsm fsm)
	{
		GameObject go = fsm != null ? fsm.GameObject : null;
		HealthManager hm = go != null ? go.GetComponentInParent<HealthManager>(true) : null;
		return hm != null ? hm.transform : null;
	}

	internal static Entry Find(Transform root)
	{
		if (root == null) return null;
		foreach (Entry e in entries) if (e.Root == root) return e;
		return null;
	}

	// The grab of this enemy is hero's from here on: target, pin and context.
	// false = nothing done (not an enemy, or the mod's internals are missing).
	// includeSender: sender is the FSM that drives the grab (or its sub-FSM), not just a detector.
	internal static bool Assign(Fsm sender, HeroController hero, bool isP1, string why, bool includeSender)
	{
		if (!On || sender == null || hero == null || !BindMod()) return false;
		Transform root = RootOf(sender);
		if (root == null) return false; // not an enemy
		try
		{
			forceTarget.Invoke(null, new object[] { sender, hero, why }); // no-op (and no log) if already the target
			StaleGlobals = true;
			float now = Time.unscaledTime;
			Entry e = Find(root);
			bool changed = e == null || !ReferenceEquals(e.Owner, hero) || now - e.Start > 1f; // later: a new grab of the same hero
			if (e == null)
			{
				e = new Entry { Root = root, Name = root.name };
				entries.Add(e);
			}
			if (changed)
			{
				e.Owner = hero; e.OwnerIsP1 = isP1; e.Start = now; e.Held = false; e.FreeSince = -1f;
				e.PinLogged = false; e.RescueLogged = false;
			}
			targets.Clear();
			comps.Clear();
			root.GetComponents(comps);
			foreach (PlayMakerFSM c in comps) if (c != null && c.Fsm != null && !targets.Contains(c.Fsm)) targets.Add(c.Fsm);
			comps.Clear();
			if (includeSender)
			{
				if (!targets.Contains(sender)) targets.Add(sender);
				Fsm rf = sender.RootFsm;
				if (rf != null && !targets.Contains(rf)) targets.Add(rf);
			}
			string ctx;
			if (!isP1)
			{
				int n = 0;
				foreach (Fsm t in targets) if (!holds(t)) { begin(t); n++; }
				ctx = n + " FSM(s) now run in P2 context";
			}
			else
			{
				int n = 0;
				if (!holdingP2()) foreach (Fsm t in targets) if (holds(t)) { end(t, "the grab is P1's"); n++; }
				ctx = n > 0 ? n + " P2 window(s) closed" : "P1 context";
			}
			targets.Clear();
			if (changed)
			{
				Plugin.Log.LogInfo($"[Grab owner] '{e.Name}' grab -> {(isP1 ? "P1" : "P2")} ({why}); {ctx}; sender '{sender.GameObjectName}/{sender.Name}' state '{sender.ActiveStateName}'");
			}
			return true;
		}
		catch (Exception ex)
		{
			Plugin.Log.LogWarning("[Grab owner] assign failed, left as is: " + (ex.InnerException ?? ex).Message);
			return false;
		}
	}

	// Per frame, from Plugin (next to WoundStartFix.Tick).
	internal static void Tick()
	{
		StaleGlobals = false;
		if (entries.Count == 0) return;
		float now = Time.unscaledTime;
		for (int i = entries.Count - 1; i >= 0; i--)
		{
			Entry e = entries[i];
			HeroController o = e.Owner;
			string why = null;
			if (e.Root == null || !e.Root.gameObject.activeInHierarchy) why = "enemy gone";
			else if (o == null || !o.gameObject.activeInHierarchy || o.cState.dead || o.cState.hazardDeath) why = "owner gone";
			else if (WoundStartFix.IsDownFor(e.OwnerIsP1)) why = "owner down";
			else
			{
				Fsm f = WoundStartFix.WoundFsm(e.OwnerIsP1);
				string st = f != null ? f.ActiveStateName : null;
				bool grabbed = (st != null && st.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) >= 0) || o.controlReqlinquished || !o.acceptingInput;
				if (grabbed) { e.Held = true; e.FreeSince = -1f; }
				else if (!e.Held) { if (now - e.Start >= TakeHold) why = "never took hold"; }
				else if (e.FreeSince < 0f) e.FreeSince = now;
				else if (now - e.FreeSince >= FreeSettle) why = "released";
			}
			if (why != null)
			{
				entries.RemoveAt(i);
				Plugin.Log.LogInfo($"[Grab owner] '{e.Name}' grab of {(e.OwnerIsP1 ? "P1" : "P2")} ended after {now - e.Start:0.0}s ({why}; held {e.Held})");
			}
		}
	}


	internal static bool PausesRescue()
	{
		if (!On) return false;
		float now = Time.unscaledTime;
		foreach (Entry e in entries)
		{
			if (now - e.Start < RescuePause)
			{
				if (!e.RescueLogged)
				{
					e.RescueLogged = true;
					Plugin.Log.LogInfo($"[Rescue] paused while '{e.Name}' holds {(e.OwnerIsP1 ? "P1" : "P2")} (at most {RescuePause:0}s)");
				}
				return true;
			}
		}
		return ok && holdingP2 != null && holdingP2();
	}
}

// B. The barnacle asks "can the hero be grabbed" about its target; ask it about the hero who touched the tongue.
[HarmonyPatch(typeof(HeroController), nameof(HeroController.CanBeBarnacleGrabbed))]
internal static class GrabOwnerBarnacleCheckPatch
{
	private static bool inner;
	private static float nextNoLog;

	private static bool Prefix(HeroController __instance, ref bool __result)
	{
		if (inner || !GrabOwner.On || !Coop.Bind() || !Coop.P2Exists()) return true;
		Fsm fsm = FsmExecutionStack.ExecutingFsm;
		HeroController toucher = TriggerToucher.Current;
		if (fsm == null || toucher == null) return true; // not inside a trigger callback: as the game does it
		try
		{
			bool isP1 = !ReferenceEquals(toucher, Coop.P2Hero());
			bool can = false;
			string no = null;
			if (WoundStartFix.IsDownFor(isP1)) no = "down";
			else
			{
				inner = true;
				try { Coop.RunAs(toucher, () => can = toucher.CanBeBarnacleGrabbed()); }
				finally { inner = false; }
				if (!can) no = "the game says no";
			}
			__result = can;
			string who = isP1 ? "P1" : "P2";
			string asked = ReferenceEquals(__instance, toucher) ? who : (isP1 ? "P2" : "P1");
			if (can) GrabOwner.Assign(fsm, toucher, isP1, $"touched '{fsm.GameObjectName}'; the check was asked about {asked}", false);
			else if (Time.unscaledTime >= nextNoLog)
			{
				nextNoLog = Time.unscaledTime + 2f;
				Plugin.Log.LogInfo($"[Grab owner] '{fsm.GameObjectName}/{fsm.Name}': {who} touched it but cannot be grabbed ({no}); nobody is grabbed");
			}
			return false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab owner] barnacle check failed, left as is: " + e.Message);
			return true;
		}
	}
}

// A. While a grab has an owner, the enemy's target stays on her (the mod re-picks the nearer player every 0.5 s).
[HarmonyPatch]
internal static class GrabOwnerPinPatch
{
	private static MethodBase target;
	private static AccessTools.FieldRef<object, Transform> rootRef;
	private static AccessTools.FieldRef<object, HeroController> targetRef;

	private static bool Prepare()
	{
		if (target != null) return true;
		Type t = AccessTools.TypeByName("SilksongCoop.CoopTargeting");
		Type es = t != null ? AccessTools.Inner(t, "EnemyState") : null;
		MethodBase m = t != null ? AccessTools.Method(t, "Choose") : null;
		if (m == null || es == null)
		{
			Plugin.Log.LogWarning("[Grab owner] CoopTargeting.Choose not found: the target is not pinned during a grab");
			return false;
		}
		rootRef = AccessTools.FieldRefAccess<Transform>(es, "Root");
		targetRef = AccessTools.FieldRefAccess<HeroController>(es, "Target");
		target = m;
		return true;
	}

	private static MethodBase TargetMethod() => target;

	private static bool Prefix(object e, string why, ref HeroController __result)
	{
		if (GrabOwner.Count == 0 || e == null) return true;
		GrabOwner.Entry en = GrabOwner.Find(rootRef(e));
		if (en == null || en.Owner == null || !ReferenceEquals(targetRef(e), en.Owner)) return true;
		if (!en.PinLogged)
		{
			en.PinLogged = true;
			Plugin.Log.LogInfo($"[Grab owner] '{en.Name}' target kept on {(en.OwnerIsP1 ? "P1" : "P2")} during her grab (asked by: {why})");
		}
		__result = en.Owner;
		return false;
	}
}

// C. The mod re-points the 'Hero' global on entry to Fsm.Update/ProcessEvent/...; states entered later in the same
// call keep the old one. In a frame where a target was reassigned, re-point on every state entry too.
[HarmonyPatch(typeof(Fsm), "EnterState")]
internal static class GrabOwnerEnterStatePatch
{
	private static void Prefix(Fsm __instance, out int __state)
	{
		__state = 0;
		if (!GrabOwner.StaleGlobals || GrabOwner.EnterGlobals == null) return;
		__state = GrabOwner.EnterGlobals(__instance) ? 2 : 1;
	}

	private static void Finalizer(int __state)
	{
		if (__state != 0) GrabOwner.LeaveGlobals(__state == 2);
	}
}
