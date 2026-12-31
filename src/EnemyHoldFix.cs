// An enemy's grab on P1 is not a cutscene. The rosary thieves (Slab_07, 2026-12-31) start 'Wound Start' on P1, whose own
// FSM then rests while the thief keeps her control; the mod's CoopCutscene took that for a scripted scene, dragged P2
// next to P1 without control, and when the last strike killed P1 its "scripted event" rule ran the vanilla death: both
// players died with P2 still up. Here: while P1's control was last taken by a wound/grab state of 'Roar and Wound
// States' (roars are left to the mod), the follow is held off, so P2 stays free and P1 goes into the cocoon.
using System;
using GlobalEnums;
using HarmonyLib;

namespace SilksongCoopCamera;

internal static class EnemyHoldFix
{
	internal static BepInEx.Configuration.ConfigEntry<bool> Enabled;

	// A hold longer than any grab: a scripted sequence that began as a wound. The mod's follow may have it.
	private const float MaxHold = 12f;

	private static readonly string[] States = { "Wound", "Multihit", "Damage Check", "Final Hit", "Hero Grab" };

	private static Func<string> lastRelinquish;
	private static bool resolved;
	private static string current; // the mod builds a new string per relinquish: same reference = same hold
	private static bool isWound;
	private static float since;

	// Called only while the mod would follow P1.
	internal static string FollowHoldReason(HeroController p1)
	{
		if (Enabled == null || !Enabled.Value || !p1.controlReqlinquished)
		{
			return null;
		}
		GameManager gm = GameManager.instance;
		if (gm == null || gm.GameState != GameState.PLAYING)
		{
			return null;
		}
		if (!resolved)
		{
			resolved = true;
			var getter = AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.Patches.ControlTracePatches"), "LastP1Relinquish");
			if (getter == null)
			{
				Plugin.Log.LogWarning("[Enemy hold] ControlTracePatches.LastP1Relinquish not found (different mod version?): enemy grabs on P1 still pull P2");
			}
			else
			{
				lastRelinquish = AccessTools.MethodDelegate<Func<string>>(getter);
			}
		}
		string last = lastRelinquish?.Invoke();
		if (last == null)
		{
			return null;
		}
		float now = UnityEngine.Time.time;
		if (!ReferenceEquals(last, current))
		{
			current = last;
			since = now;
			isWound = IsWound(last);
			if (isWound)
			{
				Plugin.Log.LogInfo("[Enemy hold] P1 held by an enemy (" + last + "): no cutscene follow, P2 stays free");
			}
		}
		return isWound && now - since < MaxHold ? "P1 held by an enemy (EnemyHoldFix)" : null;
	}

	// "FSM <object>/Roar and Wound States '<state>'"
	private static bool IsWound(string last)
	{
		const string fsm = "/Roar and Wound States '";
		int at = last.IndexOf(fsm, StringComparison.Ordinal);
		if (at < 0)
		{
			return false;
		}
		at += fsm.Length;
		foreach (string s in States)
		{
			if (string.CompareOrdinal(last, at, s, 0, s.Length) == 0)
			{
				return true;
			}
		}
		return false;
	}
}
