// No game-wide pause when P2 falls into a hazard.
//
// The co-op mod's CoopHazard.P2Recover opens with GameManager.FreezeMoment(HeroDamage): time ramps to 0 for about 0.4 s,
// the same hit-stop the game gives the lone hero. For P1, who is mid-jump somewhere else, it is a hitch with a thud every
// time P2 sinks in the sand or lands on spikes. With Camera.NoHitStopWhenP2Falls that one freeze is skipped (its
// onFinish still runs); P2's fall keeps its sound, effect and respawn. Hit-stops from ordinary hits are untouched.
using System;
using System.Collections;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;

namespace SilksongCoopCamera;

internal static class P2HitStopFix
{
	internal static ConfigEntry<bool> Enabled;
	internal static bool InP2Recover;
	private static float nextLog;

	internal static IEnumerator Nothing(Action onFinish)
	{
		onFinish?.Invoke();
		yield break;
	}

	internal static void Note()
	{
		if (UnityEngine.Time.unscaledTime >= nextLog)
		{
			nextLog = UnityEngine.Time.unscaledTime + 5f;
			Plugin.Log.LogInfo("[Hit-stop] P2 fell into a hazard: the game-wide pause is skipped");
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

	private static void Prefix() => P2HitStopFix.InP2Recover = true;

	private static Exception Finalizer(Exception __exception)
	{
		P2HitStopFix.InP2Recover = false;
		return __exception;
	}
}

[HarmonyPatch(typeof(GameManager), nameof(GameManager.FreezeMoment), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Action))]
internal static class P2HitStopPatch
{
	private static bool Prefix(Action onFinish, ref IEnumerator __result)
	{
		if (!P2HitStopFix.InP2Recover || P2HitStopFix.Enabled == null || !P2HitStopFix.Enabled.Value)
		{
			return true;
		}
		P2HitStopFix.Note();
		__result = P2HitStopFix.Nothing(onFinish);
		return false;
	}
}
