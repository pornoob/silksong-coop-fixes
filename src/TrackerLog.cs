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

// The fix: TreasureTracker.Start sets its animator to the end of "Ping" (animator.Play(Ping, 0, 1f)) so nothing shows.
// The mod parks P2 at each room change by turning her object off and on again; an Animator that is re-enabled restarts
// its default state, which is "Ping" from the beginning, so P2's halo played once on every room change even with the
// tracker tool not equipped. After any re-enable, an inactive tracker's ping is sent back to its end.
internal static class TrackerPingFix
{
	private static readonly AccessTools.FieldRef<TreasureTracker, bool> Active = AccessTools.FieldRefAccess<TreasureTracker, bool>("isActive");
	private static readonly AccessTools.FieldRef<TreasureTracker, Animator> Anim = AccessTools.FieldRefAccess<TreasureTracker, Animator>("animator");
	private static readonly int PingId = Animator.StringToHash("Ping");
	private static TreasureTracker tracker;
	private static HeroController owner;
	private static bool logged;

	public static void Tick()
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController h2 = Coop.P2Hero();
		if (h2 == null || !h2.gameObject.activeInHierarchy)
		{
			return;
		}
		if (owner != h2 || tracker == null)
		{
			owner = h2;
			tracker = h2.GetComponentInChildren<TreasureTracker>(true);
		}
		if (tracker == null || Active(tracker))
		{
			return;
		}
		Animator a = Anim(tracker);
		if (a == null || !a.isActiveAndEnabled)
		{
			return;
		}
		AnimatorStateInfo st = a.GetCurrentAnimatorStateInfo(0);
		if (st.shortNameHash == PingId && st.normalizedTime < 1f)
		{
			a.Play(PingId, 0, 1f);
			if (!logged)
			{
				logged = true;
				Plugin.Log.LogInfo($"[Tracker] P2's tracker is off but its ping restarted (at {st.normalizedTime:0.00}), sent to its end (logged once)");
			}
		}
	}
}
