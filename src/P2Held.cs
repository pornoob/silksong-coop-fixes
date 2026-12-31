// P2 retenida a propósito (deslizándose en un tobogán, atrapada por un glob): el "watchdog" del mod
// (CoopCamera.TickStuckWatchdog) la "desatascaba" a los 0,5 s sin control y la soltaba del glob o la dejaba sin
// gravedad a mitad del tobogán. Aquí el watchdog se salta mientras dura esa retención. Log: [Held].
using System;
using System.Reflection;
using HarmonyLib;

namespace SilksongCoopCamera;

internal static class P2Held
{
	// The one place that says P2 is legitimately without control: why (for the log), or null. No allocations.
	internal static string Reason(HeroController p2)
	{
		string slide = SlideFix.P2SlideName(p2);
		if (slide != null)
		{
			return slide;
		}
		return GlobFix.P2GlobName() ?? DoorP1Down.HeldName();
	}

	private static bool holding;

	// Prefix of the mod's watchdog: false skips it (its timer stays where it was; it restarts from 0 once P2 has control).
	internal static bool AllowWatchdog()
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			holding = false;
			return true;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || (!p2.controlReqlinquished && p2.acceptingInput))
		{
			holding = false;
			return true;
		}
		string why = Reason(p2);
		if (why == null)
		{
			holding = false;
			return true;
		}
		if (!holding)
		{
			holding = true;
			Plugin.Log.LogInfo($"[Held] P2 held by '{why}': the mod's stuck watchdog won't unstick her while it lasts");
		}
		return false;
	}
}

[HarmonyPatch]
internal static class P2HeldWatchdogPatch
{
	private static MethodBase target;

	private static bool Prepare()
	{
		target = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopCamera"), "TickStuckWatchdog");
		if (target == null)
		{
			Plugin.Log.LogWarning("[Held] CoopCamera.TickStuckWatchdog not found (different mod version?): the watchdog may free P2 from slides and globs");
		}
		return target != null;
	}

	private static MethodBase TargetMethod() => target;

	private static bool Prefix() => P2Held.AllowWatchdog();
}
