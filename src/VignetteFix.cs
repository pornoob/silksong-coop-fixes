// P1's darkness vignette stuck in its hazard-death state.
//
// Seen in Library_02 and Organ_01: P1's 'Darkness Control' FSM (HeroController.vignetteFSM) sat in 'In Hazard Death'
// with P1 alive and well, and there it doesn't resize the vignette on a darkness level change (level 0 kept the level 1
// size 2.70): the screen stayed mostly black outside dark zones, and P2's hole copies P1's scale. In the current session
// P1 never died: it followed P2's spike deaths; in Organ_01 it followed P1's lethal spike hit turned into the mod's
// 'P1 down' cocoon (no hazard respawn for P1 afterwards).
// The FSM (from the dump): SCENE RESET (sent by DarknessRegion.SetDarknessLevel) -> 'Reset Position If Parent' ->
// 'Hazard Death?' (GetLayer of the hero == 9? FINISHED -> 'Scene Reset', which reapplies the level's scale; else CANCEL ->
// 'In Hazard Death', a dead end left only by global events). So a level change at a moment the checked object isn't on
// layer 9 strands the vignette at the old size.
// Here, with [Debug] VignetteLog only: dump the FSM once and log who switches it into 'In Hazard Death' (Fsm.SwitchState
// hook, logging only; without the option the hook isn't applied). Always (with [Fixes] VignetteFix): when it stays
// there >= 0.5 s with P1 not in a hazard death, re-send the lost 'SCENE RESET' if the checked object is on layer 9.
// With the co-op mod the checked object is our rig under the hero (layer 0, never 9): then SetState("Scene Reset") right
// away, skipping the check. Only if it is the hero itself, wait up to 5 s for layer 9 before forcing; also forced if the
// 'SCENE RESET' doesn't take.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class VignetteFix
{
	internal const string StuckState = "In Hazard Death";
	internal static ConfigEntry<bool> On;
	internal static ConfigEntry<bool> LogOn; // [Debug] VignetteLog: FSM dump + entry log
	internal static Fsm WatchedFsm; // P1's Darkness Control, for the entry log

	private static bool dumped, warned, gaveUp;
	private static float nextCheck, stuckSince = -1f, lastFixAt = -100f, verifyAt = -1f, fallbackAt = -1f, waitSince = -1f;
	private static int scene = -1, failsInScene;
	private static bool waitLogged;

	internal static void Tick()
	{
		if (On == null || !On.Value) return;
		try
		{
			Inner();
		}
		catch (Exception e)
		{
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Vignette fix] failed (logged once): " + e);
			}
		}
	}

	private static void Inner()
	{
		HeroController p1 = HeroController.UnsafeInstance;
		PlayMakerFSM fsm = p1 != null ? p1.vignetteFSM : null;
		if (fsm == null || fsm.Fsm == null) return;
		WatchedFsm = fsm.Fsm;
		if (!dumped && LogOn != null && LogOn.Value)
		{
			dumped = true;
			Dump(fsm);
		}
		float now = Time.unscaledTime;
		if (now < nextCheck) return;
		nextCheck = now + 0.25f;
		int h = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
		if (h != scene)
		{
			scene = h;
			failsInScene = 0;
			gaveUp = false;
		}
		FsmState st = fsm.Fsm.ActiveState;
		if (fallbackAt > 0f && now >= fallbackAt)
		{
			fallbackAt = -1f;
			if (st != null && st.Name == StuckState)
			{
				Plugin.Log.LogInfo($"[Vignette fix] still in '{st.Name}' 0.5 s after 'SCENE RESET'; forcing 'Scene Reset'");
				ForceSceneReset(fsm);
				st = fsm.Fsm.ActiveState;
			}
		}
		if (verifyAt > 0f && now >= verifyAt)
		{
			verifyAt = -1f;
			Verify(p1, fsm, st);
		}
		GameManager gm = GameManager.instance;
		HeroControllerStates cs = p1.cState;
		bool bad = st != null && st.Name == StuckState && !cs.hazardDeath && !cs.hazardRespawning && !cs.dead && !cs.transitioning
			&& gm != null && gm.GameState == GlobalEnums.GameState.PLAYING && !gm.IsInSceneTransition;
		if (!bad)
		{
			stuckSince = -1f;
			waitSince = -1f;
			waitLogged = false;
			return;
		}
		if (stuckSince < 0f)
		{
			stuckSince = now;
			return;
		}
		if (now - stuckSince < 0.5f || now - lastFixAt < 3f || gaveUp || verifyAt > 0f || fallbackAt > 0f) return;
		if (failsInScene >= 5)
		{
			gaveUp = true;
			Plugin.Log.LogWarning("[Vignette fix] 5 failed tries in this room; not trying again here");
			return;
		}
		Fix(p1, fsm, st, now);
	}

	private static void Fix(HeroController p1, PlayMakerFSM fsm, FsmState st, float now)
	{
		string head = $"[Vignette fix] 'Darkness Control' stuck in '{st.Name}' for {now - stuckSince:0.0} s (level {Level(fsm)}, scale {Scale(p1):0.00})";
		GameObject target = LayerTarget(fsm, out string how);
		if (target == null)
		{
			Plugin.Log.LogInfo($"{head}; the 'Hazard Death?' GetLayer target not resolved ({how}); re-sending 'SCENE RESET'");
			fsm.SendEvent("SCENE RESET");
			fallbackAt = now + 0.5f;
			Done(now);
			return;
		}
		int layer = target.layer;
		string desc = $"GetLayer checks '{ShortPath(target.transform)}' ({how}), layer {layer} '{LayerMask.LayerToName(layer)}'";
		if (layer == 9)
		{
			Plugin.Log.LogInfo($"{head}; {desc}; re-sending 'SCENE RESET'");
			fsm.SendEvent("SCENE RESET");
			Done(now);
			return;
		}
		if (target != p1.gameObject)
		{
			Plugin.Log.LogInfo($"{head}; {desc}, not the hero and never layer 9; forcing 'Scene Reset'");
			ForceSceneReset(fsm);
			Done(now);
			return;
		}
		if (waitSince < 0f) waitSince = now;
		if (now - waitSince < 5f)
		{
			if (!waitLogged)
			{
				waitLogged = true;
				Plugin.Log.LogInfo($"{head}; {desc}, not 9: waiting before re-sending 'SCENE RESET' (up to 5 s)");
			}
			return; // not a try: checked again in 0.25 s
		}
		Plugin.Log.LogInfo($"{head}; forcing 'Scene Reset' (layer check still fails: '{ShortPath(target.transform)}' layer {layer} '{LayerMask.LayerToName(layer)}')");
		ForceSceneReset(fsm);
		Done(now);
	}

	private static void Done(float now)
	{
		lastFixAt = now;
		verifyAt = now + 2.5f; // Recover + Animate Scale take about 2 s
		stuckSince = -1f;
		waitSince = -1f;
		waitLogged = false;
	}

	private static void ForceSceneReset(PlayMakerFSM fsm)
	{
		if (fsm.Fsm.GetState("Scene Reset") != null)
		{
			fsm.Fsm.SetState("Scene Reset");
		}
		else
		{
			Plugin.Log.LogWarning("[Vignette fix] no 'Scene Reset' state in 'Darkness Control'");
		}
	}

	// The object the GetLayer action of 'Hazard Death?' examines.
	private static GameObject LayerTarget(PlayMakerFSM fsm, out string how)
	{
		FsmState s = fsm.Fsm.GetState("Hazard Death?");
		if (s == null)
		{
			how = "no 'Hazard Death?' state";
			return null;
		}
		foreach (FsmStateAction a in s.Actions ?? new FsmStateAction[0])
		{
			if (a == null || a.GetType().Name != "GetLayer") continue;
			FieldInfo f = a.GetType().GetField("gameObject", BindingFlags.Public | BindingFlags.Instance);
			object v = f?.GetValue(a);
			if (v is FsmGameObject g)
			{
				how = g.UseVariable ? "variable $" + g.Name : "fixed object";
				return g.Value;
			}
			if (v is FsmOwnerDefault od)
			{
				how = "owner default " + od.OwnerOption;
				return fsm.Fsm.GetOwnerDefaultTarget(od);
			}
			how = "GetLayer.gameObject is " + (v?.GetType().Name ?? "null");
			return null;
		}
		how = "no GetLayer action";
		return null;
	}

	private static string ShortPath(Transform t)
	{
		string p = t.name;
		for (int i = 0; i < 2 && t.parent != null; i++)
		{
			t = t.parent;
			p = t.name + "/" + p;
		}
		return p;
	}

	private static void Verify(HeroController p1, PlayMakerFSM fsm, FsmState st)
	{
		string name = st != null ? st.Name : "?";
		int level = Level(fsm);
		float scale = Scale(p1);
		Plugin.Log.LogInfo($"[Vignette fix] after: state '{name}', level {level}, scale {scale:0.00}");
		if (name == StuckState)
		{
			failsInScene++;
			return;
		}
		failsInScene = 0;
		if (name == "Idle" && P2Light.ScaleOf.TryGetValue(level, out float want) && Mathf.Abs(scale - want) > 0.3f)
		{
			Plugin.Log.LogInfo($"[Vignette fix] out of '{StuckState}' but the level was not reapplied: scale {scale:0.00}, level {level} wants {want:0.00} (not forced)");
		}
	}

	private static int Level(PlayMakerFSM fsm)
	{
		FsmInt v = fsm.FsmVariables.GetFsmInt("Darkness Level");
		return v != null ? v.Value : int.MinValue;
	}

	private static float Scale(HeroController p1) => p1.vignette != null ? p1.vignette.transform.localScale.x : -1f;

	// One-time dump: states, transitions, global transitions, actions with their simple fields.
	private static void Dump(PlayMakerFSM fsm)
	{
		try
		{
			var sb = new StringBuilder("[Vignette fix] FSM dump: '");
			sb.Append(fsm.FsmName).Append("' on '").Append(fsm.gameObject.name).Append("', active '").Append(fsm.ActiveStateName).Append("'\n  global:");
			foreach (FsmTransition t in fsm.Fsm.GlobalTransitions ?? new FsmTransition[0])
			{
				sb.Append(' ').Append(t.EventName).Append("->").Append(t.ToState).Append(';');
			}
			foreach (FsmState s in fsm.Fsm.States ?? new FsmState[0])
			{
				sb.Append("\n  state '").Append(s.Name).Append("': ");
				foreach (FsmTransition t in s.Transitions ?? new FsmTransition[0])
				{
					sb.Append(t.EventName).Append("->").Append(t.ToState).Append("; ");
				}
				sb.Append("actions [");
				FsmStateAction[] acts = s.Actions ?? new FsmStateAction[0];
				for (int i = 0; i < acts.Length; i++)
				{
					if (acts[i] == null) continue;
					if (i > 0) sb.Append(" | ");
					Type at = acts[i].GetType();
					sb.Append(at.Name);
					if (!acts[i].Enabled) sb.Append("(off)");
					AppendFields(sb, acts[i], at);
				}
				sb.Append(']');
			}
			FsmInt lvl = fsm.FsmVariables.GetFsmInt("Darkness Level");
			sb.Append("\n  variables: Darkness Level = ").Append(lvl != null ? lvl.Value.ToString() : "?");
			foreach (FsmFloat f in fsm.FsmVariables.FloatVariables ?? new FsmFloat[0]) sb.Append(", ").Append(f.Name).Append('=').Append(f.Value.ToString("0.###"));
			foreach (FsmInt f in fsm.FsmVariables.IntVariables ?? new FsmInt[0]) sb.Append(", ").Append(f.Name).Append('=').Append(f.Value);
			foreach (FsmBool f in fsm.FsmVariables.BoolVariables ?? new FsmBool[0]) sb.Append(", ").Append(f.Name).Append('=').Append(f.Value);
			Plugin.Log.LogInfo(sb.ToString());
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Vignette fix] FSM dump failed: " + e.Message);
		}
	}

	private static void AppendFields(StringBuilder sb, FsmStateAction a, Type at)
	{
		var parts = new List<string>();
		foreach (FieldInfo f in at.GetFields(BindingFlags.Public | BindingFlags.Instance))
		{
			if (f.DeclaringType == typeof(FsmStateAction)) continue;
			string v = Simple(f.GetValue(a));
			if (v != null) parts.Add(f.Name + "=" + v);
			if (parts.Count >= 10) break;
		}
		if (parts.Count > 0) sb.Append('{').Append(string.Join(", ", parts)).Append('}');
	}

	private static string Simple(object v)
	{
		switch (v)
		{
			case null: return null;
			case FsmFloat f: return f.UseVariable ? "$" + f.Name : f.Value.ToString("0.###");
			case FsmInt i: return i.UseVariable ? "$" + i.Name : i.Value.ToString();
			case FsmBool b: return b.UseVariable ? "$" + b.Name : b.Value.ToString();
			case FsmString s: return s.UseVariable ? "$" + s.Name : "'" + s.Value + "'";
			case FsmVector3 v3: return v3.UseVariable ? "$" + v3.Name : v3.Value.ToString();
			case FsmEvent e: return "ev:" + e.Name;
			case FsmEventTarget et: return "target:" + et.target;
			case FsmOwnerDefault od: return od.OwnerOption == OwnerDefaultOption.UseOwner ? "owner" : (od.GameObject != null && od.GameObject.Value != null ? od.GameObject.Value.name : "go");
			case string s2: return "'" + s2 + "'";
			case float fl: return fl.ToString("0.###");
			case int n: return n.ToString();
			case bool bo: return bo.ToString();
			case Enum en: return en.ToString();
			default: return null;
		}
	}
}

// Logging only: who switches P1's Darkness Control into 'In Hazard Death'. Applied only with [Debug] VignetteLog on at
// game start (Prepare runs when Plugin.Awake patches, after the option is bound): Fsm.SwitchState is a hot method.
[HarmonyPatch(typeof(Fsm), nameof(Fsm.SwitchState))]
internal static class VignetteEnterLog
{
	private static int logged;

	private static bool Prepare() => VignetteFix.LogOn != null && VignetteFix.LogOn.Value;

	private static void Prefix(Fsm __instance, FsmState toState)
	{
		if (logged >= 8 || !VignetteFix.LogOn.Value || toState == null || !ReferenceEquals(__instance, VignetteFix.WatchedFsm) || toState.Name != VignetteFix.StuckState) return;
		try
		{
			logged++;
			FsmEventData ed = Fsm.EventData;
			FsmTransition lt = __instance.LastTransition;
			HeroController p1 = HeroController.UnsafeInstance;
			HeroController p2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
			bool inP2 = Coop.InP2 != null && Coop.InP2();
			var sb = new StringBuilder();
			sb.Append($"[Vignette fix] 'Darkness Control' '{__instance.ActiveStateName}' -> '{toState.Name}' (#{logged}) by event '{lt?.EventName}'");
			sb.Append($"; sent by fsm '{ed?.SentByFsm?.GameObjectName}/{ed?.SentByFsm?.Name}' state '{ed?.SentByState?.Name}' go '{(ed?.SentByGameObject != null ? ed.SentByGameObject.name : "")}'");
			sb.Append($"; context {(inP2 ? "P2" : "P1")}, P1 hazardDeath {p1?.cState.hazardDeath} dead {p1?.cState.dead}, P2 hazardDeath {p2?.cState.hazardDeath} dead {p2?.cState.dead}; stack:");
			StackFrame[] frames = new StackTrace(1, false).GetFrames() ?? new StackFrame[0];
			for (int i = 0; i < frames.Length && i < 16; i++)
			{
				MethodBase m = frames[i].GetMethod();
				sb.Append(i == 0 ? " " : " < ").Append(m?.DeclaringType?.Name).Append('.').Append(m?.Name);
			}
			Plugin.Log.LogInfo(sb.ToString());
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Vignette fix] entry log: " + e.Message);
		}
	}
}
