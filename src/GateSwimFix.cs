// P2 couldn't leave a room while P1 was swimming (e.g. P1 in Sinner's Road maggot water): the mod's P2GatePatch
// refuses with "P1 swimming" and pushes P2 back out of the gate, again and again. That refusal is dropped here, with
// the two guards Fable found (review 2026-12-13):
// - Vanilla treats a swimming hero at a side gate as swimming through it (exitedSwimming -> EnterSceneSwimming, control
//   left to the next room's water). P1 swims elsewhere in the room, so she would arrive frozen on dry ground. While a
//   P2-triggered transition runs, P1's exitedSwimming is kept false: she walks in, and the game's own
//   enteredWaterDuringTransition handles water at the entrance.
// - Vanilla refuses top/bottom gates while the hero (P1, the transition runs in P1's context) swims: P1's swimming flag
//   is lowered during P2's TryDoTransition only.
using System.Reflection;
using HarmonyLib;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class GateSwimFix
{
	private static bool logged;

	private static MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.Patches.P2GatePatch"), "P1Refusal")
			?? throw new System.MissingMethodException("P2GatePatch.P1Refusal");
	}

	private static void Postfix(ref string __result)
	{
		if (__result != "P1 swimming")
		{
			return;
		}
		__result = null;
		if (!logged)
		{
			logged = true;
			Plugin.Log.LogInfo("[Gate fix] P2 at a gate while P1 swims: the party moves anyway (the mod refused with 'P1 swimming'; logged once)");
		}
	}

	internal static AccessTools.FieldRef<bool> P2Triggering;
	internal static bool Latch;

	internal static bool P2IsTriggering()
	{
		if (P2Triggering == null)
		{
			var f = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.Patches.P2GatePatch"), "P2Triggering");
			if (f == null)
			{
				return false;
			}
			P2Triggering = AccessTools.StaticFieldRefAccess<bool>(f);
		}
		return P2Triggering();
	}
}

[HarmonyPatch(typeof(TransitionPoint), "TryDoTransition")]
internal static class GateSwimVertical
{
	[HarmonyPriority(Priority.Low)]
	private static void Prefix(ref bool __state)
	{
		__state = false;
		if (!GateSwimFix.P2IsTriggering() || !Coop.Bind())
		{
			return;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 != null && p1.cState.swimming)
		{
			p1.cState.swimming = false;
			__state = true;
			GateSwimFix.Latch = true;
		}
	}

	private static void Finalizer(bool __state)
	{
		if (__state && Coop.Bind() && Coop.P1Hero() is HeroController p1 && p1 != null)
		{
			p1.cState.swimming = true; // the next scene's water controller takes her out of the water as usual
		}
	}
}

[HarmonyPatch(typeof(HeroController), "RecordLeaveSceneCState")]
internal static class GateSwimNoSwimEntry
{
	private static void Postfix(HeroController __instance)
	{
		if (!Coop.Bind() || __instance != Coop.P1Hero())
		{
			return;
		}
		if (GateSwimFix.P2IsTriggering())
		{
			GateSwimFix.Latch = true;
		}
		if (GateSwimFix.Latch && __instance.exitedSwimming)
		{
			__instance.exitedSwimming = false;
			Plugin.Log.LogInfo("[Gate fix] P2 moved the party while P1 swam: P1 enters the next room walking, not swimming");
		}
	}
}

[HarmonyPatch(typeof(HeroController), "FinishedEnteringScene")]
internal static class GateSwimLatchRelease
{
	private static void Postfix()
	{
		GateSwimFix.Latch = false;
	}
}
