// P2 couldn't leave a room while P1 was swimming (e.g. P1 in Sinner's Road maggot water): the mod's P2GatePatch
// refuses with "P1 swimming" and pushes P2 back out of the gate, again and again. Swimming is not a reason to hold the
// party: the room change takes P1 out of the water like any other transition. Only that refusal is dropped.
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
}
