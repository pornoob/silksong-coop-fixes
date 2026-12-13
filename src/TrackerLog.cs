// Diagnostic: the "aura" on P2 at room changes is TreasureTracker's ping (Tool Effects/treasure_tracker/ping group/halo).
// Log, per hero, which tool turns the tracker on and whether it is active, and the equipped state of that tool in
// each player's context.
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(TreasureTracker), "OnToolEquipsChanged")]
internal static class TrackerLog
{
	private static readonly AccessTools.FieldRef<TreasureTracker, ToolItem> Cond = AccessTools.FieldRefAccess<TreasureTracker, ToolItem>("toolCondition");
	private static readonly AccessTools.FieldRef<TreasureTracker, bool> Active = AccessTools.FieldRefAccess<TreasureTracker, bool>("isActive");
	private static string last;

	private static void Postfix(TreasureTracker __instance)
	{
		HeroController hc = __instance.GetComponentInParent<HeroController>();
		string who = !Coop.Bind() ? "?" : hc == Coop.P2Hero() ? "P2" : hc == Coop.P1Hero() ? "P1" : "other";
		ToolItem tool = Cond(__instance);
		string inP1 = "-", inP2 = "-";
		if (tool != null && Coop.Bind() && Coop.P2Exists())
		{
			bool wasP2 = Coop.InP2();
			if (wasP2) Coop.ExitP2();
			inP1 = tool.IsEquipped.ToString();
			Coop.EnterP2();
			inP2 = tool.IsEquipped.ToString();
			Coop.ExitP2();
			if (wasP2) Coop.EnterP2();
		}
		string line = $"[Tracker] {who}'s treasure tracker: tool '{(tool != null ? tool.name : "none")}', active {Active(__instance)} (ran in {(Coop.Bind() && Coop.InP2() ? "P2" : "P1")} context; tool equipped for P1 {inP1}, for P2 {inP2})";
		if (line != last)
		{
			last = line;
			Plugin.Log.LogInfo(line);
		}
	}
}
