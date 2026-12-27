// Diagnóstico de la pesca (Linecaster): P2 dice que no pesca aunque pulse cuando salpica. La pesca vive en la FSM
// 'Tool Attacks' de cada heroína y no deja nada en el log. Aquí se anota, para P1 y P2, cada cambio de estado de esa
// FSM mientras pesca (con el tiempo que duró el estado anterior), cuándo se encienden los efectos de "mordisqueo" y
// de "anzuelo", y una vez el volcado de los estados de pesca (transiciones y acciones). No cambia nada del juego.
// Log: [Fishing].
using System;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class FishingDiag
{
	internal static ConfigEntry<bool> Enabled;

	private sealed class Watch
	{
		public HeroController Hero;
		public Fsm Fsm;
		public GameObject Nibble, Hook;
		public bool NibbleOn, HookOn;
		public string Last;
		public float Since, NextFind;
	}

	private static readonly Watch[] watches = { new Watch(), new Watch() };
	private static bool dumped;
	private static int logs;

	// True while a hero is in a fishing state: the EnterState postfix below only works then.
	internal static bool Watching;
	private static float watchUntil;

	// Every state the rod (hero 'Tool Attacks') and the lure enter while someone fishes: the per-frame poll above
	// misses states that last less than a frame (who won the tug, why it ended).
	internal static void OnEnterState(Fsm fsm, FsmState state)
	{
		if (state == null || logs > 1500)
		{
			return;
		}
		string who = null;
		if (fsm == watches[0].Fsm)
		{
			who = "P1 rod";
		}
		else if (fsm == watches[1].Fsm)
		{
			who = "P2 rod";
		}
		else if (GlobFix.IsLure(fsm))
		{
			who = "lure";
		}
		if (who == null)
		{
			return;
		}
		logs++;
		string ev = fsm.LastTransition != null ? fsm.LastTransition.EventName : "-";
		string extra = "";
		if (who == "lure")
		{
			string n = state.Name;
			if (n == "Wait Start" || n == "Hooked" || n == "Attack" || n == "Attack Win" || n == "Hook Fail" || n == "Catch" || n == "Depleted" || n == "No Catch Fail" || n == "Set Reelbug")
			{
				FsmVariables v = fsm.Variables;
				FsmObject bug = v.FindFsmObject("Reelbug");
				extra = $"; difficulty '{v.FindFsmString("Catch Difficulty")?.Value}', behaviour '{v.FindFsmString("Reelbug Behaviour")?.Value}', nibbles {v.FindFsmInt("Nibbles")?.Value}, attack HP {v.FindFsmInt("Attack HP")?.Value}, attack timeout {v.FindFsmFloat("Attack Timeout")?.Value:0.##}, hooked time {v.FindFsmFloat("Hooked Time")?.Value:0.##}, reelbugs remaining {v.FindFsmInt("Reelbugs Remaining")?.Value}, hooked {v.FindFsmBool("Reelbug Hooked")?.Value}, reelbug '{(bug != null && bug.Value != null ? bug.Value.name : "-")}'";
			}
		}
		Plugin.Log.LogInfo($"[Fishing] {who} enters '{state.Name}' (event '{ev}', context {(Coop.InP2() ? "P2" : "P1")}){extra}; t {Time.time:0.00}");
	}

	internal static bool Fishy(string s)
	{
		return s != null && (s.IndexOf("Caster", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Linecast", StringComparison.OrdinalIgnoreCase) >= 0
			|| s.IndexOf("Reel", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Fishing", StringComparison.OrdinalIgnoreCase) >= 0);
	}

	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || logs > 1500 || !Coop.Bind())
		{
			Watching = false;
			return;
		}
		Watching = Time.time < watchUntil;
		Look(watches[0], Coop.P1Hero(), "P1");
		if (Coop.P2Exists())
		{
			Look(watches[1], Coop.P2Hero(), "P2");
		}
	}

	private static void Look(Watch w, HeroController hero, string who)
	{
		if (hero == null)
		{
			return;
		}
		bool changed = w.Hero != hero;
		// Looked up again once a second while something is missing (the effects may not exist before the first cast).
		if (changed || ((w.Fsm == null || w.Nibble == null || w.Hook == null) && Time.time >= w.NextFind))
		{
			w.NextFind = Time.time + 1f;
			if (changed)
			{
				w.Hero = hero;
				w.Fsm = null;
				w.Nibble = w.Hook = null;
				w.Last = null;
				w.Since = Time.time;
			}
			foreach (PlayMakerFSM pm in hero.GetComponents<PlayMakerFSM>())
			{
				if (pm != null && pm.FsmName == "Tool Attacks")
				{
					w.Fsm = pm.Fsm;
				}
			}
			foreach (Transform t in hero.GetComponentsInChildren<Transform>(true))
			{
				if (t.name == "Linecaster Nibble Effect")
				{
					w.Nibble = t.gameObject;
				}
				else if (t.name == "Linecaster Hook Effect")
				{
					w.Hook = t.gameObject;
				}
			}
		}
		if (w.Fsm == null)
		{
			return;
		}
		string state = w.Fsm.ActiveStateName;
		if (Fishy(state))
		{
			watchUntil = Time.time + 3f;
		}
		if (state != w.Last)
		{
			if (Fishy(state) || Fishy(w.Last))
			{
				logs++;
				Plugin.Log.LogInfo($"[Fishing] {who}: '{w.Last}' -> '{state}' after {Time.time - w.Since:0.00}s (last event '{(w.Fsm.LastTransition != null ? w.Fsm.LastTransition.EventName : "-")}'); t {Time.time:0.00}");
				if (!dumped)
				{
					dumped = true;
					Dump(w.Fsm, who);
				}
			}
			w.Last = state;
			w.Since = Time.time;
		}
		if (!Fishy(state))
		{
			w.NibbleOn = w.HookOn = false;
			return;
		}
		Edge(w.Nibble, ref w.NibbleOn, who, "nibble effect", w);
		Edge(w.Hook, ref w.HookOn, who, "HOOK effect", w);
	}

	private static void Edge(GameObject go, ref bool was, string who, string what, Watch w)
	{
		bool on = go != null && go.activeInHierarchy;
		if (on == was)
		{
			return;
		}
		was = on;
		if (on)
		{
			logs++;
			Plugin.Log.LogInfo($"[Fishing] {who}: {what} shown, {Time.time - w.Since:0.00}s into '{w.Last}'; t {Time.time:0.00}");
		}
	}

	private static void Dump(Fsm fsm, string who)
	{
		try
		{
			var sb = new StringBuilder();
			sb.Append("[Fishing] dump of the fishing states of ").Append(who).Append("'s 'Tool Attacks'");
			foreach (FsmState s in fsm.States)
			{
				if (!Fishy(s.Name))
				{
					continue;
				}
				sb.Append("\n  state '").Append(s.Name).Append('\'');
				foreach (FsmTransition t in s.Transitions)
				{
					sb.Append(" [").Append(t.EventName).Append(" -> ").Append(t.ToState).Append(']');
				}
				foreach (FsmStateAction a in s.Actions)
				{
					sb.Append("\n    ").Append(a.GetType().Name);
					if (!a.Enabled)
					{
						sb.Append(" (off)");
					}
					GlobFix.AppendFields(sb, a);
				}
			}
			Plugin.Log.LogInfo(sb.ToString());
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Fishing] dump failed: " + e.Message);
		}
	}
}

[HarmonyPatch(typeof(Fsm), "EnterState")]
internal static class FishingDiagStatePatch
{
	private static void Postfix(Fsm __instance, FsmState state)
	{
		if (!FishingDiag.Watching)
		{
			return;
		}
		try
		{
			FishingDiag.OnEnterState(__instance, state);
		}
		catch (Exception)
		{
			// diagnostics must never reach the game's FSM code
		}
	}
}
