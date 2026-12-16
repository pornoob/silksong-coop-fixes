// Los gusanos de la arena (Sand Centipede) no son "enemigos" para el mod (no tienen HealthManager), así que sus
// FSM siempre actúan sobre "el héroe" = P1: el agarre deja a P1 inmóvil, sin gravedad o sin cuerpo, aunque la
// atrapada sea P2. Aquí: mientras P2 es la que está en la arena (o la más cercana al gusano si las dos lo están),
// los estados de las FSM del gusano corren en contexto de P2, igual que el mod hace con los enemigos que la
// persiguen; así el agarre, la animación y el daño son de P2.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class WormContextPatch
{
	private static Action enterP2, exitP2;
	private static Func<bool> p2Exists, p1Down;
	private static Func<HeroController> p2Hero;
	private static readonly Dictionary<Fsm, Transform> worms = new Dictionary<Fsm, Transform>();
	private static readonly HashSet<Fsm> notWorms = new HashSet<Fsm>();
	private sealed class Choice
	{
		public bool OnP2;
		public float DecidedAt = -100f;
		public float HoldUntil = -100f;
		public int Frame = -1;
	}

	// Per worm: who it goes for. Once a worm acts (its FSM changes state), the choice is held so a grab
	// doesn't switch players halfway (the release must reach the one that was grabbed); at most 6 s.
	private static readonly Dictionary<Transform, Choice> choices = new Dictionary<Transform, Choice>();
	internal static string DiagCounts() => $"worms {worms.Count}, notWorms {notWorms.Count}, choices {choices.Count}";
	private static string scene;
	private static Func<HeroController> p1Of;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
		enterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
		exitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		p1Of = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
		// The caches hold every FSM seen; empty them whenever a scene goes away, or they keep every room's FSMs
		// (and all they reference) alive for the whole session: a growing heap and ever longer GC pauses.
		UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= ClearCaches;
		UnityEngine.SceneManagement.SceneManager.sceneUnloaded += ClearCaches;
		foreach (string m in new[] { "OnEnter", "OnUpdate", "OnFixedUpdate", "OnLateUpdate", "OnExit" })
		{
			yield return AccessTools.Method(typeof(FsmState), m);
		}
	}

	private static void ClearCaches(UnityEngine.SceneManagement.Scene _)
	{
		worms.Clear();
		notWorms.Clear();
		// keep the 6 s hold of live worms (an additive sub-scene can unload mid-grab); drop destroyed ones
		foreach (Transform k in new List<Transform>(choices.Keys))
		{
			if (k == null) choices.Remove(k);
		}
	}

	private static Transform WormOf(Fsm fsm)
	{
		if (fsm == null || notWorms.Contains(fsm))
		{
			return null;
		}
		if (worms.TryGetValue(fsm, out Transform t))
		{
			return t;
		}
		GameObject go = fsm.GameObject;
		Transform w = null;
		for (Transform x = go != null ? go.transform : null; x != null; x = x.parent)
		{
			if (x.name.Contains("Sand Centipede"))
			{
				w = x;
			}
		}
		if (w == null)
		{
			notWorms.Add(fsm);
			return null;
		}
		worms[fsm] = w;
		Plugin.Log.LogInfo($"[Worm] FSM '{go.name}/{fsm.Name}' belongs to worm '{w.name}'; it acts on whichever player is in the sand");
		return w;
	}

	private static bool Decide(Transform worm, out string why)
	{
		HeroController p1 = p1Of();
		HeroController p2 = p2Hero();
		if (p2 == null || !p2.gameObject.activeInHierarchy)
		{
			why = "P2 absent";
			return false;
		}
		if (p1 == null || p1Down())
		{
			why = "P1 down";
			return true;
		}
		bool s1 = HitFixPatch.InSand(p1);
		bool s2 = HitFixPatch.InSand(p2);
		if (s2 != s1)
		{
			why = s2 ? "only P2 in the sand" : "only P1 in the sand";
			return s2;
		}
		why = s1 ? "both in the sand, nearest to the worm" : "nobody in the sand, nearest to the worm";
		return Vector2.Distance(p2.transform.position, worm.position) < Vector2.Distance(p1.transform.position, worm.position);
	}

	private static bool OnP2(Transform worm, bool stateChange)
	{
		string now = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
		if (now != scene)
		{
			scene = now;
			choices.Clear();
			worms.Clear();
			notWorms.Clear();
		}
		if (!choices.TryGetValue(worm, out Choice c))
		{
			c = new Choice();
			choices[worm] = c;
		}
		float t = Time.unscaledTime;
		if (c.Frame != Time.frameCount && t >= c.HoldUntil)
		{
			bool before = c.OnP2;
			c.OnP2 = Decide(worm, out string why);
			c.DecidedAt = t;
			if (c.OnP2 != before)
			{
				Plugin.Log.LogInfo($"[Worm] '{worm.name}' now acts on {(c.OnP2 ? "P2" : "P1")} ({why})");
			}
		}
		c.Frame = Time.frameCount;
		if (stateChange)
		{
			c.HoldUntil = Mathf.Min(t + 2f, c.DecidedAt + 6f);
		}
		return c.OnP2;
	}

	private static void Prefix(FsmState __instance, MethodBase __originalMethod, out bool __state)
	{
		__state = false;
		try
		{
			if (!p2Exists())
			{
				return;
			}
			Transform worm = WormOf(__instance.Fsm);
			if (worm == null || !OnP2(worm, __originalMethod.Name == "OnEnter"))
			{
				return;
			}
			enterP2();
			__state = true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] " + e.Message);
		}
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			exitP2();
		}
		return __exception;
	}
}
