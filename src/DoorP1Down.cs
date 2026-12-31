// Con P1 caída, P2 puede usar las puertas de apretar Arriba (TransitionPoint con isADoor).
//
// El mod las rechaza ("P1 down or hazard respawning": CoopInteract.Choose y Begin), aunque las salidas de caminar sí
// funcionan llevando a P1 oculta. Aqueduct_04: P2 no podía entrar a Room_Huntress, donde está el banco para revivirla.
// Aquí la puerta se dispara como en el juego (la cruza P1 oculta) y sigue el mismo camino que una salida de caminar.
// Solo puertas con destino: diálogos, carteles y viajes siguen rechazados. Log: [Door, P1 down].
using System;
using System.Collections;
using System.Reflection;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class DoorP1Down
{
	internal static ConfigEntry<bool> Enabled;
	private static bool ready;
	private static Func<bool> down, inTransit, parked, inGateWalk, holdingP2, p2Down, cutscene, inP2;
	private static Func<HeroController> p2Hero; private static Func<GameManager> p2Gm;
	private static Func<HeroActions> p2Actions; private static Action enterP2, exitP2;
	private static FieldInfo inside, holder, p2Interacts, queueing;
	private static MethodInfo isStale, inArena, isBench;
	private static TransitionPoint pending; private static float since; private static bool left; private static string lastWhy;

	// For P2Held: the mod's stuck watchdog must not free P2 while the door plays (Watch lets go after 8 s).
	internal static string HeldName() => pending != null ? "door (P1 down)" : null;

	internal static Type Init()
	{
		Type ci = AccessTools.TypeByName("SilksongCoop.CoopInteract");
		if (ready) return ci;
		Type d = AccessTools.TypeByName("SilksongCoop.CoopP1Down"), pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo"),
			ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
		Func<Type, string, Func<bool>> g = (t, n) => AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, n));
		down = g(d, "Down"); inTransit = g(d, "InTransit"); parked = g(pt, "Parked");
		inGateWalk = g(AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner"), "InGateWalk");
		holdingP2 = g(AccessTools.TypeByName("SilksongCoop.CoopGrab"), "HoldingP2");
		p2Down = g(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down");
		cutscene = g(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"); inP2 = g(ctx, "InP2");
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		p2Gm = AccessTools.MethodDelegate<Func<GameManager>>(AccessTools.PropertyGetter(pt, "Gm"));
		p2Actions = AccessTools.MethodDelegate<Func<HeroActions>>(AccessTools.PropertyGetter(pt, "Actions"));
		enterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
		exitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
		inside = AccessTools.Field(ci, "inside") ?? throw new MissingMemberException("CoopInteract.inside");
		isStale = AccessTools.Method(ci, "IsStale"); inArena = AccessTools.Method(ci, "InArena");
		isBench = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "IsBench");
		queueing = AccessTools.Field(typeof(InteractableBase), "isQueueing");
		holder = AccessTools.Field(typeof(TransitionPoint), "cutsceneFsmHolder");
		p2Interacts = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopConfig"), "P2Interacts");
		ready = true; return ci;
	}

	// null = P2 may use this door now, with P1 down.
	private static string Why(TransitionPoint tp)
	{
		HeroController p1 = HeroController.UnsafeInstance, p2 = p2Hero(); GameManager gm = p2Gm();
		if (p2Interacts?.GetValue(null) is ConfigEntry<bool> on && !on.Value) return "P2Interacts is off";
		if (p1 == null || p2 == null || gm == null || parked() || !p2.gameObject.activeInHierarchy || inP2()) return "P2 not out";
		if (pending != null) return "a door is already running";
		if (!down() || inTransit()) return "P1 not down or in transit";
		if (inGateWalk() || holdingP2()) return "P2 in a gate or held";
		if (p2Down() || p2.cState.dead || p2.cState.hazardDeath || p2.cState.hazardRespawning) return "P2 down or hazard respawning";
		if (gm.GameState != GameState.PLAYING || gm.IsInSceneTransition || p1.cState.transitioning || !p1.isHeroInPosition) return "room change or GameState " + gm.GameState;
		if (InteractManager.BlockingInteractable != null || InteractManager.IsDisabled) return "interactions are blocked right now";
		if (cutscene()) return "an event is running";
		if (!p2.CanInteract() || p2.IsInputBlocked()) return "P2 can't interact from its current state";
		if (inArena != null && (bool)inArena.Invoke(null, new object[] { gm })) return "an arena is running";
		if (!tp.isADoor || !tp.isActiveAndEnabled || tp.IsDisabled || tp.IsBlocked) return "door closed or inactive";
		if (queueing?.GetValue(tp) is bool q && q) return "door waiting to be re-enabled";
		if (string.IsNullOrEmpty(tp.targetScene) || string.IsNullOrEmpty(tp.entryPoint)) return "door without a destination";
		if (holder?.GetValue(tp) is GuidReferenceHolder h && h != null && h.ReferencedGameObject != null) return "door with its own cutscene";
		if (isStale != null && (bool)isStale.Invoke(null, new object[] { tp, p2.transform.position })) return "P2 is no longer at it";
		return null;
	}

	internal static InteractableBase Pick()
	{
		try
		{
			if (Enabled == null || !Enabled.Value || !ready || !down()) return null;
			HeroController p2 = p2Hero(); if (p2 == null) return null;
			TransitionPoint best = null; float bestD = float.MaxValue; string why = null, name = null;
			foreach (object o in (IEnumerable)inside.GetValue(null))
			{
				if (!(o is InteractableBase ib) || ib == null) continue;
				// A bench here wins: BenchRevive brings P1 back with this same press.
				if (isBench != null && (bool)isBench.Invoke(null, new object[] { ib })) return null;
				if (!(ib is TransitionPoint tp)) continue;
				string w = Why(tp);
				if (w != null) { why = w; name = tp.name; continue; }
				float dist = Vector3.Distance(tp.transform.position, p2.transform.position);
				if (dist < bestD) { best = tp; bestD = dist; }
			}
			HeroActions a = p2Actions();
			if (best == null && why != null && a != null && a.Up.WasPressed && lastWhy != name + why)
			{
				lastWhy = name + why;
				Plugin.Log.LogInfo($"[Door, P1 down] P2 pressed Up at door '{name}', refused: {why}");
			}
			return best;
		}
		catch (Exception e) { Plugin.Log.LogWarning("[Door, P1 down] pick failed: " + e.Message); return null; }
	}

	// true = handled here (the mod's Begin is skipped).
	internal static bool TryStart(InteractableBase interactable)
	{
		bool took = false;
		try
		{
			if (Enabled == null || !Enabled.Value || !ready || !down() || !(interactable is TransitionPoint tp) || Why(tp) != null) return false;
			HeroController p2 = p2Hero();
			InteractableBase blocking = InteractManager.BlockingInteractable;
			enterP2();
			try
			{
				took = true;
				p2.RelinquishControl(); p2.StopAnimationControl(); p2.SetDamageMode(DamageMode.NO_DAMAGE);
				var clip = p2.GetComponent<HeroAnimationController>()?.GetClip(tp.IsOverHero ? "Exit" : "Enter");
				if (clip != null) p2.GetComponent<tk2dSpriteAnimator>()?.Play(clip);
			}
			finally { exitP2(); InteractManager.BlockingInteractable = blocking; }
			pending = tp; since = Time.unscaledTime; left = false; lastWhy = null;
			Plugin.Log.LogInfo($"[Door, P1 down] P2 enters door '{tp.name}' to '{tp.targetScene}' (gate '{tp.entryPoint}') in '{p2Gm()?.GetSceneNameString()}'; P1 goes through it hidden");
			tp.QueueInteraction();
			if (InteractManager.BlockingInteractable != tp) Release("the door didn't start (queued or refused by the game)");
			return true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Door, P1 down] start failed: " + e);
			if (took || pending != null) Release("start threw");
			return true;
		}
	}

	internal static void Watch()
	{
		if (pending == null && !left) return;
		try
		{
			HeroController p2 = p2Hero(); GameManager gm = p2Gm();
			if (p2 == null || gm == null) { pending = null; left = false; return; }
			if (parked() || gm.IsInSceneTransition) { left = true; return; }
			if (left)
			{
				Plugin.Log.LogInfo($"[Door, P1 down] P2 out in '{gm.GetSceneNameString()}' after the door; P1 {(down() ? "still down, hidden" : "up")}; P2 relinquished {p2.controlReqlinquished}, input {p2.acceptingInput}");
				pending = null; left = false; return;
			}
			if (!down()) Release("P1 came back before the room change");
			else if (Time.unscaledTime - since > 8f) Release("no room change after 8s");
		}
		catch (Exception e) { Plugin.Log.LogWarning("[Door, P1 down] watch failed: " + e.Message); pending = null; left = false; }
	}

	private static void Release(string why)
	{
		pending = null; left = false;
		HeroController p2 = p2Hero(); if (p2 == null) return;
		InteractableBase blocking = InteractManager.BlockingInteractable;
		enterP2();
		try { p2.SetDamageMode(DamageMode.FULL_DAMAGE); p2.controlReqlinquished = true; p2.RegainControl(); p2.StartAnimationControl(); }
		finally { exitP2(); InteractManager.BlockingInteractable = blocking; }
		Plugin.Log.LogWarning("[Door, P1 down] P2 gets control back: " + why);
	}
}

[HarmonyPatch] internal static class DoorP1DownChoosePatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(DoorP1Down.Init(), "Choose");
	private static void Postfix(ref InteractableBase __result) { if (__result == null) { var d = DoorP1Down.Pick(); if (d != null) __result = d; } }
}
[HarmonyPatch] internal static class DoorP1DownBeginPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(DoorP1Down.Init(), "Begin");
	private static bool Prefix(InteractableBase interactable) => !DoorP1Down.TryStart(interactable);
}
[HarmonyPatch] internal static class DoorP1DownTickPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(DoorP1Down.Init(), "Tick");
	private static void Postfix() => DoorP1Down.Watch();
}
