// P2 abre el mapa grande con doble LB; al cerrarlo, la FSM "Map Control" de su héroe queda en 'Close Map'
// (o 'Map Idle') para siempre, con el control quitado: la Hornet azul no se mueve. A P1 le pasó igual.
// Aquí: si la FSM lleva 1.5 s fuera de su estado de reposo con el juego sin pausa y esa jugadora sin apretar
// el botón del mapa, se devuelve la FSM a su estado inicial y se le devuelve el control.
// La primera vez se vuelca la estructura de la FSM al log ("[Map fix] FSM dump") para conocer la causa real.
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class MapFix
{
	private static readonly Dictionary<HeroController, float> busySince = new Dictionary<HeroController, float>();
	private static bool dumped;
	internal static readonly System.Func<HeroController> P1 = MakeP1();

	private static System.Func<HeroController> MakeP1()
	{
		try
		{
			return HarmonyLib.AccessTools.MethodDelegate<System.Func<HeroController>>(HarmonyLib.AccessTools.PropertyGetter(HarmonyLib.AccessTools.TypeByName("SilksongCoop.PlayerContext"), "P1"));
		}
		catch
		{
			return null;
		}
	}

	private static float nextBlockerLog;
	private static float nextSkipLog;
	private static readonly Dictionary<HeroController, string> lastState = new Dictionary<HeroController, string>();

	public static void Tick()
	{
		var gm = GameManager.instance;
		if (gm == null)
		{
			busySince.Clear();
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		// Inventory closed but P2 still holds its input blocker (opened from P2 context): take it off.
		object blocker = InventoryBlockerOwnerPatch.Blocker;
		if (p2 != null && p2 != p1 && blocker != null && PlayerData.instance != null && !PlayerData.instance.isInventoryOpen && p2.IsInputBlocked())
		{
			p2.RemoveInputBlocker(blocker);
			if (Time.unscaledTime >= nextBlockerLog)
			{
				nextBlockerLog = Time.unscaledTime + 5f;
				Plugin.Log.LogInfo($"[Map fix] P2 had the inventory input blocker with the inventory closed; removed (still blocked: {p2.IsInputBlocked()})");
			}
		}
		Check(p1, "P1", InputHandler.Instance != null ? InputHandler.Instance.inputActions : null);
		InputHandler p2in = FloatFix.P2Input != null ? FloatFix.P2Input() : null;
		Check(p2, "P2", p2in != null ? p2in.inputActions : null);
	}

	private static PlayMakerFSM MapFsm(HeroController h)
	{
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			if (f != null && f.FsmName == "Map Control")
			{
				return f;
			}
		}
		return null;
	}

	private static void Dump(PlayMakerFSM f)
	{
		if (dumped)
		{
			return;
		}
		dumped = true;
		var sb = new System.Text.StringBuilder();
		sb.Append($"[Map fix] FSM dump '{f.FsmName}' on '{f.gameObject.name}', start '{f.Fsm.StartState}'; global events: ");
		sb.Append(string.Join(", ", f.FsmGlobalTransitions.Select(t => t.EventName + "->" + t.ToState)));
		foreach (var s in f.FsmStates)
		{
			sb.Append($"\n  state '{s.Name}': actions [{string.Join(", ", s.Actions.Select(a => a != null ? a.GetType().Name : "null"))}] transitions [{string.Join(", ", s.Transitions.Select(t => t.EventName + "->" + t.ToState))}]");
		}
		Plugin.Log.LogDebug(sb.ToString());
	}

	private static void Check(HeroController h, string who, HeroActions actions)
	{
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			return;
		}
		PlayMakerFSM f = MapFsm(h);
		if (f == null)
		{
			return;
		}
		// Rest is 'Inactive' (start 'Pause' -> 'Init' -> 'Reset Timer' -> 'Inactive'). States that show the quick
		// map while the button is held wait for it; the closing states ('Close Map' waits on a tk2d animation that
		// P2's never finishes) must end on their own, held or not.
		const string start = "Reset Timer";
		string st = f.ActiveStateName;
		bool resting = string.IsNullOrEmpty(st) || st == "Inactive" || st == "Pause" || st == "Init" || st == "Reset Timer" || st == "No Inv" || st == "Photo Ready" || st == "Game Freeze" || st == "Unfreeze";
		bool showing = st == "Open Map" || st == "Map Idle" || st == "Walk Left" || st == "Walk Right" || st == "Turn L?" || st == "Turn R?";
		var gm = GameManager.instance;
		bool frozen = gm.GameState != GlobalEnums.GameState.PLAYING || Time.timeScale <= Mathf.Epsilon || gm.isPaused;
		// While the quick map shows, the held button or a paused game (big map open) are legit waits.
		bool invOpen = PlayerData.instance != null && PlayerData.instance.isInventoryOpen;
		// 'Close Map' waits for the "Map Away" animation, which doesn't advance while the big map is open
		// (timeScale 0): a legit wait for any state, not a hang.
		// Never reset the states that show the quick map (Open Map, Map Idle, walking with it): P2's button can't be
		// read reliably from here, and resetting them skipped 'Close Map' so the simple map stayed open on screen.
		bool holding = frozen || invOpen || showing;
		if (st != lastState.GetValueOrDefault(h))
		{
			lastState[h] = st;
			Plugin.Log.LogDebug($"[Map fix] {who} 'Map Control' -> '{st}' (game {gm.GameState}, timeScale {Time.timeScale}, paused {gm.isPaused}, transitioning {h.cState.transitioning}, dead {h.cState.dead})");
		}
		if (!resting)
		{
			Dump(f);
		}
		if (!resting && (holding || h.cState.dead) && Time.unscaledTime >= nextSkipLog)
		{
			nextSkipLog = Time.unscaledTime + 10f;
			Plugin.Log.LogDebug($"[Map fix] {who} in '{st}', waiting: holding {holding}, dead {h.cState.dead}, transitioning {h.cState.transitioning}, paused {GameManager.instance.isPaused}");
		}
		if (resting || holding || h.cState.dead)
		{
			busySince.Remove(h);
			return;
		}
		if (!busySince.TryGetValue(h, out float since))
		{
			busySince[h] = Time.unscaledTime;
			return;
		}
		if (Time.unscaledTime - since < 3f)
		{
			return;
		}
		busySince.Remove(h);
		var inv = GameManager.instance.inventoryFSM;
		Plugin.Log.LogInfo($"[Map fix] {who}'s 'Map Control' stuck in '{st}' for 3s with the game running (relinquished {h.controlReqlinquished}, input {h.acceptingInput}, "
			+ $"isInventoryOpen {PlayerData.instance?.isInventoryOpen}, inventory FSM '{(inv != null ? inv.ActiveStateName : "?")}'); back to '{start}' and control given back");
		bool p2 = who == "P2" && FloatFix.EnterP2 != null;
		if (p2) FloatFix.EnterP2();
		try
		{
			f.Fsm.SetState(start);
			h.RegainControl();
			if (!h.acceptingInput)
			{
				h.AcceptInput();
			}
			h.StartAnimationControl();
		}
		finally
		{
			if (p2) FloatFix.ExitP2();
		}
	}
}
