// No game-wide pause when P2 falls into a hazard.
//
// The co-op mod's CoopHazard.P2Recover opens with GameManager.FreezeMoment(HeroDamage): time ramps to 0 for about 0.4 s,
// the same hit-stop the game gives the lone hero. For P1, who is mid-jump somewhere else, it is a hitch with a thud every
// time P2 sinks in the sand or lands on spikes. With Camera.NoHitStopWhenP2Falls every FreezeMoment asked while P2 is
// being taken by a hazard (held by a worm, sinking, just fell) is skipped (onFinish still runs); P2's fall keeps its
// sound, effect and respawn. Hit-stops from ordinary hits are untouched.
using System;
using System.Collections;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;

namespace SilksongCoopCamera;

internal static class P2HitStopFix
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<bool> LogOn;
	internal static bool Logging => LogOn != null && LogOn.Value;
	internal static bool InP2Recover;
	private static float lastFall = -100f;
	private static float nextHitch, nextScale;

	private const float AfterFall = 1.5f;

	internal static void FallStarted() => lastFall = UnityEngine.Time.unscaledTime;

	// P2 is being taken by a hazard right now: held by a sand worm, sinking/dying in one, or just fell.
	internal static bool P2Falling()
	{
		if (UnityEngine.Time.unscaledTime - lastFall <= AfterFall || WormContextPatch.HoldsP2())
		{
			return true;
		}
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return false;
		}
		HeroController p2 = Coop.P2Hero();
		return p2 != null && (p2.cState.hazardDeath || p2.cState.hazardRespawning);
	}

	internal static IEnumerator Nothing(Action onFinish)
	{
		onFinish?.Invoke();
		yield break;
	}

	// Diagnostic: with P2 falling, what still stalls the game? A real long frame, or time slowed by something else.
	internal static void Tick()
	{
		if (!Logging || Enabled == null || !Enabled.Value || !P2Falling())
		{
			return;
		}
		float now = UnityEngine.Time.unscaledTime;
		float dt = UnityEngine.Time.unscaledDeltaTime;
		if (dt > 0.06f && now >= nextHitch)
		{
			nextHitch = now + 0.5f;
			Plugin.Log.LogInfo($"[Hit-stop] long frame while P2 falls: {dt * 1000f:F0} ms (time scale {UnityEngine.Time.timeScale:F2})");
		}
		if (UnityEngine.Time.timeScale < 0.9f && now >= nextScale)
		{
			nextScale = now + 0.5f;
			Plugin.Log.LogInfo($"[Hit-stop] time scale {UnityEngine.Time.timeScale:F2} while P2 falls (something other than FreezeMoment slowed the game)");
		}
	}
}

// Marks the stretch of P2Recover that runs inside one MoveNext (the FreezeMoment call is in its first step).
[HarmonyPatch]
internal static class P2RecoverMarkPatch
{
	private static MethodBase TargetMethod()
	{
		MethodInfo m = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopHazard"), "P2Recover");
		return m != null ? AccessTools.EnumeratorMoveNext(m) : null;
	}

	private static bool Prepare() => TargetMethod() != null;

	private static void Prefix()
	{
		P2HitStopFix.InP2Recover = true;
		P2HitStopFix.FallStarted();
	}

	private static Exception Finalizer(Exception __exception)
	{
		P2HitStopFix.InP2Recover = false;
		return __exception;
	}
}

[HarmonyPatch(typeof(GameManager), nameof(GameManager.FreezeMoment), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Action))]
internal static class P2HitStopPatch
{
	private static bool Prefix(float rampDownTime, float waitTime, float rampUpTime, float targetSpeed, Action onFinish, ref IEnumerator __result)
	{
		if (P2HitStopFix.Enabled == null || !P2HitStopFix.Enabled.Value)
		{
			return true;
		}
		bool inP2 = false, falling = false;
		try
		{
			inP2 = Coop.InP2();
			falling = P2HitStopFix.InP2Recover || P2HitStopFix.P2Falling();
		}
		catch (Exception)
		{
			return true;
		}
		if (!falling && !inP2)
		{
			return true;
		}
		if (P2HitStopFix.Logging)
		{
			HutongGames.PlayMaker.Fsm exec = HutongGames.PlayMaker.FsmExecutionStack.ExecutingFsm;
			string who = exec != null ? $"FSM '{(exec.GameObject != null ? exec.GameObject.name : "?")}/{exec.Name}' state '{exec.ActiveStateName}'" : "code";
			Plugin.Log.LogInfo($"[Hit-stop] pause of {rampDownTime + waitTime + rampUpTime:F2}s (speed {targetSpeed:F2}) asked by {who}; P2 context {inP2}, P2 falling {falling}: {(falling ? "skipped" : "kept")}");
		}
		if (!falling)
		{
			return true; // an ordinary hit on P2: her hit-stop stays
		}
		__result = P2HitStopFix.Nothing(onFinish);
		return false;
	}
}
