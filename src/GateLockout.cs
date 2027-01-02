// Compuertas que se cierran solas al entrar en una zona (foso del jefe de Ward_02): un TriggerEvent llama a Gate.Close
// con cualquier cuerpo, sin evento "BG CLOSE" de PlayMaker, así que CoopArenaGates del mod no se entera y quien no
// había entrado quedaba fuera de la pelea. Dos piezas, sin nombres de sala:
//  1) Con P1 en pie, el cuerpo de P2 no cierra la compuerta: se trae a P1 junto a P2 y la cierra el de P1.
//  2) Si una compuerta se cierra entre las dos, P2 va junto a P1.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

internal static class GateLockout
{
	internal static ConfigEntry<bool> Enabled;

	private sealed class Closed
	{
		public Gate Gate;
		public int Moves;
	}

	private const int MaxMoves = 3;
	private const float PullSeconds = 10f; // keep asking this long (the mod refuses while an event runs)
	private const float EdgeSeconds = 1f;  // P2 may only be touching the zone's edge at first

	private static bool looked, broken;
	private static AccessTools.FieldRef<Gate, bool> isClosed;
	private static Func<bool> p2Parked, p2Down, p1Down;
	private static Action<bool> teleport;
	private static Action<HeroController> clearParent;
	private static AccessTools.FieldRef<Gate, bool> activated;
	private static FieldInfo startState;
	private static Action<Component> pullP1; // CoopEventPull.OnP2StartedBattle: the mod's own "P1 comes to P2"
	private static readonly List<Closed> closed = new List<Closed>();
	private static readonly Dictionary<int, bool> closers = new Dictionary<int, bool>(); // TriggerEvent id -> closes a Gate
	private static int scene = -1;
	private static float nextCheck, waitingSince, nextPull;
	private static TriggerEvent waiting; // P2 went in first: its gate waits for P1

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			isClosed = AccessTools.FieldRefAccess<Gate, bool>("isClosed");
			activated = AccessTools.FieldRefAccess<Gate, bool>("activated");
			startState = AccessTools.Field(typeof(Gate), "startState") ?? throw new MissingFieldException("Gate.startState");
			clearParent = AccessTools.MethodDelegate<Action<HeroController>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopPlacement"), "ClearParent"));
			p2Parked = Getter("SilksongCoop.PlayerTwo", "Parked");
			p2Down = Getter("SilksongCoop.CoopHealth", "P2Down");
			p1Down = Getter("SilksongCoop.CoopP1Down", "Down");
			teleport = AccessTools.MethodDelegate<Action<bool>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner"), "TeleportToP1"));
			pullP1 = AccessTools.MethodDelegate<Action<Component>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopEventPull"), "OnP2StartedBattle"));
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Gate] SilksongCoop internals not found, gate lock-out fix off: " + e.Message);
		}
		return !broken;
	}

	private static Func<bool> Getter(string type, string property)
	{
		return AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName(type), property));
	}

	private static bool Busy(HeroControllerStates s) => s.dead || s.hazardDeath || s.hazardRespawning || s.transitioning;

	private static bool ClosesGate(TriggerEvent te)
	{
		int id = te.GetInstanceID();
		if (closers.TryGetValue(id, out bool yes))
		{
			return yes;
		}
		var ev = te.TriggerEntered;
		if (ev != null)
		{
			for (int i = 0; i < ev.GetPersistentEventCount(); i++)
			{
				string m = ev.GetPersistentMethodName(i);
				if (ev.GetPersistentTarget(i) is Gate && (m == "Close" || m == "ForceClose"))
				{
					yes = true;
					break;
				}
			}
		}
		closers[id] = yes;
		return yes;
	}

	// Gate.Close only does something on a gate that starts open (StartOpen = 2) or was opened; once it is shut there is
	// nothing left to wait for (P2 touching the zone again mid-fight must not pull P1 to her).
	private static bool WouldClose(TriggerEvent te)
	{
		var ev = te.TriggerEntered;
		if (ev == null)
		{
			return false;
		}
		for (int i = 0; i < ev.GetPersistentEventCount(); i++)
		{
			if (ev.GetPersistentTarget(i) is Gate g && g != null && g.isActiveAndEnabled && !isClosed(g)
				&& (activated(g) || Convert.ToInt32(startState.GetValue(g)) == 2))
			{
				return true;
			}
		}
		return false;
	}

	private static bool Inside(Component zone, HeroController hero)
	{
		Collider2D b = hero.GetComponent<Collider2D>();
		Vector2 p = b != null ? (Vector2)b.bounds.center : (Vector2)hero.transform.position;
		foreach (Collider2D c in zone.GetComponents<Collider2D>())
		{
			if (c != null && c.enabled && c.OverlapPoint(p))
			{
				return true;
			}
		}
		return false;
	}

	// From the prefix on TriggerEvent.OnTriggerEnter2D. true = P2's body is not counted.
	internal static bool KeepP2Out(TriggerEvent te, Collider2D other)
	{
		if (Enabled == null || !Enabled.Value || te == null || other == null || !ClosesGate(te) || !Look() || !Coop.Bind() || !Coop.P2Exists())
		{
			return false;
		}
		HeroController p1 = HeroController.UnsafeInstance, p2 = Coop.P2Hero();
		if (p1 == null || p2 == null || p1 == p2 || !other.transform.IsChildOf(p2.transform))
		{
			return false;
		}
		if (p1Down() || p2Parked())
		{
			return false; // P2 on her own: as the game does it (P1 only respawning or walking in: Tick waits for her)
		}
		if (te.IsActive && waiting != te && !Inside(te, p1) && WouldClose(te))
		{
			waiting = te;
			waitingSince = Time.time;
			nextPull = 0f;
			nextCheck = 0f;
			Plugin.Log.LogInfo($"[Gate] '{te.name}' in '{te.gameObject.scene.name}': P2 went in first at {(Vector2)p2.transform.position}, P1 outside at {(Vector2)p1.transform.position}: P2's body not counted, asking the mod to bring P1");
		}
		return true;
	}

	// From the postfix on Gate.Close / Gate.ForceClose.
	internal static void OnGateClosed(Gate gate)
	{
		if (Enabled == null || !Enabled.Value || gate == null || !Look() || !Coop.Bind() || !Coop.P2Exists() || !isClosed(gate))
		{
			return;
		}
		GameManager gm = GameManager.instance;
		HeroController p1 = HeroController.UnsafeInstance, p2 = Coop.P2Hero();
		if (gm == null || p1 == null || p2 == null || gm.GameState != GameState.PLAYING || gm.IsInSceneTransition || !p1.isHeroInPosition)
		{
			return; // gates set while a room loads
		}
		foreach (Closed c in closed)
		{
			if (c.Gate == gate)
			{
				return;
			}
		}
		closed.Add(new Closed { Gate = gate });
		nextCheck = 0f;
		Plugin.Log.LogInfo($"[Gate] '{gate.name}' closed in '{gate.gameObject.scene.name}' (P1 {(Vector2)p1.transform.position}, P2 {(Vector2)p2.transform.position}); watching for P2 shut out");
	}

	// Takes a hero off a lift or moving platform as the mod does before its own moves.
	internal static void Unparent(HeroController h)
	{
		if (Look())
		{
			clearParent(h);
		}
		else if (h.transform.parent != null)
		{
			h.SetHeroParent(null);
		}
	}

	private static bool modGateLooked;
	private static Func<Vector2, Vector2, GameObject> modGateBetween; // CoopArenaGates: the gates closed by "BG CLOSE"

	// A closed arena gate (the mod's list or ours) stands between the two points: the same test that decides P2 is locked out.
	internal static bool Between(Vector2 a, Vector2 b)
	{
		if (!modGateLooked)
		{
			modGateLooked = true;
			try
			{
				modGateBetween = AccessTools.MethodDelegate<Func<Vector2, Vector2, GameObject>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopArenaGates"), "GateBetween"));
			}
			catch (Exception e)
			{
				Plugin.Log.LogWarning("[Gate] the mod's arena gates not readable, safe footings aren't checked against them: " + e.Message);
			}
		}
		if (modGateBetween != null && modGateBetween(a, b) != null)
		{
			return true;
		}
		return closed.Count > 0 && ClosedBetween(a, b, out _) != null;
	}

	private static Closed ClosedBetween(Vector2 a, Vector2 b, out Collider2D by)
	{
		by = null;
		foreach (RaycastHit2D h in Physics2D.LinecastAll(a, b))
		{
			Collider2D col = h.collider;
			if (col == null || col.isTrigger)
			{
				continue;
			}
			foreach (Closed c in closed)
			{
				if (c.Gate != null && col.transform.IsChildOf(c.Gate.transform))
				{
					by = col;
					return c;
				}
			}
		}
		return null;
	}

	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || broken)
		{
			return;
		}
		int handle = SceneManager.GetActiveScene().handle;
		if (handle != scene)
		{
			scene = handle;
			closed.Clear();
			closers.Clear();
			waiting = null;
		}
		if ((waiting == null && closed.Count == 0) || Time.unscaledTime < nextCheck)
		{
			return;
		}
		nextCheck = Time.unscaledTime + 0.2f;
		if (!Look() || !Coop.Bind() || !Coop.P2Exists())
		{
			waiting = null;
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance, p2 = Coop.P2Hero();
		GameManager gm = GameManager.instance;
		if (p1 == null || p2 == null || p1 == p2 || gm == null)
		{
			return;
		}
		bool calm = gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition && Time.timeScale > Mathf.Epsilon && p1.isHeroInPosition
			&& p2.gameObject.activeInHierarchy && !p2Parked() && !p2Down() && !p1Down() && !Busy(p1.cState) && !Busy(p2.cState);
		if (waiting != null)
		{
			float waited = Time.time - waitingSince;
			bool p2In = Inside(waiting, p2);
			if (!WouldClose(waiting) || Inside(waiting, p1) || waited > PullSeconds || (!p2In && waited > EdgeSeconds))
			{
				waiting = null; // P1 came, P2 left, or time is up: the gate simply stays open until P1 goes in
			}
			else if (calm && p2In && Time.time >= nextPull)
			{
				nextPull = Time.time + 0.5f;
				pullP1(waiting); // logs "[Event pull] ..." itself, done or refused
			}
		}
		for (int i = closed.Count - 1; i >= 0; i--)
		{
			Gate g = closed[i].Gate;
			if (g == null || !g.isActiveAndEnabled || !isClosed(g))
			{
				closed.RemoveAt(i);
			}
		}
		if (closed.Count == 0 || !calm)
		{
			return;
		}
		Vector2 a = p1.transform.position, b = p2.transform.position;
		Closed hit = ClosedBetween(a, b, out Collider2D by);
		if (hit == null)
		{
			return;
		}
		if (p2.controlReqlinquished || !p2.acceptingInput || p2.cState.mantling || p2.cState.isInCancelableFSMMove)
		{
			return; // mid-move: next time round
		}
		if (++hit.Moves > MaxMoves)
		{
			hit.Moves = MaxMoves;
			nextCheck = Time.unscaledTime + 5f;
			return;
		}
		clearParent(p2);
		teleport(true);
		Plugin.Log.LogInfo($"[Gate] P2 shut out by '{hit.Gate.name}' (collider '{by.name}') in '{hit.Gate.gameObject.scene.name}': moved {b} -> {(Vector2)p2.transform.position} (P1 at {a}; move {hit.Moves}/{MaxMoves})");
	}
}

[HarmonyPatch(typeof(TriggerEvent), "OnTriggerEnter2D")]
internal static class GateTriggerP2Patch
{
	private static bool failedOnce;

	private static bool Prefix(TriggerEvent __instance, Collider2D collision)
	{
		try
		{
			return !GateLockout.KeepP2Out(__instance, collision);
		}
		catch (Exception e)
		{
			if (!failedOnce)
			{
				failedOnce = true;
				Plugin.Log.LogWarning("[Gate] trigger check failed, left as in the game: " + e);
			}
			return true;
		}
	}
}

[HarmonyPatch]
internal static class GateClosedPatch
{
	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(Gate), "Close");
		yield return AccessTools.Method(typeof(Gate), "ForceClose");
	}

	private static void Postfix(Gate __instance)
	{
		try
		{
			GateLockout.OnGateClosed(__instance);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Gate] close hook failed: " + e.Message);
		}
	}
}
