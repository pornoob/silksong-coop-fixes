// Pesca de P2 (Linecaster): la FSM 'Tool Attacks' de la heroína espera en 'Caster Fishing' los eventos NIBBLE y HOOK,
// que le manda algo de fuera (el señuelo 'Linecaster Lure' que ella misma lanza, o el agua). Eso corre en el contexto
// de la escena, donde "la heroína" es P1: a P2 no le llegaba ni un mordisqueo (visto en el log: 10 s y 30 s en
// 'Caster Fishing' sin un solo evento, y al pulsar solo recogía el sedal vacío). Dos medidas:
//  1) el señuelo que lanza P2 corre todas sus FSM en contexto de P2 hasta que se recoge (reclamo de GlobFix);
//  2) si aun así un evento de pesca llega a la 'Tool Attacks' de P1 mientras solo pesca P2, se le pasa a la de P2.
// Log: [Fishing] (y un volcado único de las FSM del señuelo).
using System;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class FishingFix
{
	internal static ConfigEntry<bool> Enabled;

	// True while P2 has a lure out. Read by the ProcessEvent prefix (hot path): one bool test when nobody fishes.
	internal static bool P2Fishing;

	private static HeroController p1Hero, p2Hero;
	private static Fsm p1Fsm, p2Fsm;
	private static FsmGameObject p1Lure, p2Lure;
	private static FsmBool p1Spawned, p2Spawned;
	private static GameObject claimed;
	private static float nextScan;
	private static bool warned;
	private static int logs;

	private static Fsm ToolAttacks(HeroController h)
	{
		foreach (PlayMakerFSM pm in h.GetComponents<PlayMakerFSM>())
		{
			if (pm != null && pm.FsmName == "Tool Attacks")
			{
				return pm.Fsm;
			}
		}
		return null;
	}

	// The lure variable keeps pointing at the pooled lure after it is reeled in (and the other player may be handed
	// the same instance): the FSM's own 'Linecaster Spawned' says whether this hero has it out.
	private static bool Out(FsmGameObject lure, FsmBool spawned)
	{
		GameObject go = lure != null ? lure.Value : null;
		return go != null && go.activeInHierarchy && spawned != null && spawned.Value;
	}

	private static void Bind(HeroController h, out Fsm fsm, out FsmGameObject lure, out FsmBool spawned)
	{
		fsm = ToolAttacks(h);
		lure = fsm != null ? fsm.Variables.FindFsmGameObject("Linecaster Lure") : null;
		spawned = fsm != null ? fsm.Variables.FindFsmBool("Linecaster Spawned") : null;
	}

	private static void Stop()
	{
		if (claimed != null)
		{
			claimed = null;
			GlobFix.ReleaseOwn("lure reeled in");
		}
	}

	internal static void Tick()
	{
		P2Fishing = false;
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || !Coop.P2Exists())
		{
			Stop();
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		if (p1 == null || p2 == null)
		{
			Stop();
			return;
		}
		if (p1Hero != p1 || p1Fsm == null)
		{
			p1Hero = p1;
			Bind(p1, out p1Fsm, out p1Lure, out p1Spawned);
		}
		if (p2Hero != p2 || p2Fsm == null)
		{
			Stop();
			p2Hero = p2;
			Bind(p2, out p2Fsm, out p2Lure, out p2Spawned);
			if (p2Fsm != null && (p2Lure == null || p2Spawned == null) && !warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Fishing] P2's 'Tool Attacks' has no 'Linecaster Lure' / 'Linecaster Spawned' variable: fishing fix off");
			}
		}
		if (p2Fsm == null || !Out(p2Lure, p2Spawned))
		{
			Stop();
			return;
		}
		P2Fishing = true;
		GameObject lure = p2Lure.Value;
		bool first = lure != claimed;
		if (!first && Time.time < nextScan)
		{
			return;
		}
		if (first)
		{
			Stop();
			claimed = lure;
		}
		// Scanned again twice a second: an FSM of the lure that is switched on later gets its claim too.
		nextScan = Time.time + 0.5f;
		int n = 0;
		foreach (PlayMakerFSM pm in lure.GetComponentsInChildren<PlayMakerFSM>(false))
		{
			if (pm == null || pm.Fsm == null || !pm.isActiveAndEnabled)
			{
				continue;
			}
			string name = (pm.gameObject == lure ? lure.name : lure.name + "/" + pm.gameObject.name) + "/" + pm.FsmName;
			if (GlobFix.ClaimForP2(pm.Fsm, name))
			{
				n++;
			}
			if (FishingDiag.Enabled != null && FishingDiag.Enabled.Value)
			{
				GlobFix.DumpFsm(pm.Fsm, name);
			}
		}
		if (first && logs < 80)
		{
			logs++;
			Plugin.Log.LogInfo($"[Fishing] P2 cast '{lure.name}': its {n} FSM(s) run in P2 context until it is reeled in (P2's 'Tool Attacks' in '{p2Fsm.ActiveStateName}')");
		}
	}

	// Prefix of Fsm.ProcessEvent: true drops the event (it has been given to P2's FSM instead).
	internal static bool Redirect(Fsm fsm, FsmEvent ev)
	{
		if (fsm != p1Fsm || ev == null || p2Fsm == null)
		{
			return false;
		}
		string n = ev.Name;
		if (n != "NIBBLE" && n != "HOOK" && n != "UNHOOK" && n != "HOOK FAIL" && n != "ATTACK WIN")
		{
			return false;
		}
		// P1 fishing herself: the event is hers.
		if (Out(p1Lure, p1Spawned) || FishingDiag.Fishy(p1Fsm.ActiveStateName))
		{
			return false;
		}
		if (logs < 80)
		{
			logs++;
			Plugin.Log.LogInfo($"[Fishing] '{n}' reached P1's 'Tool Attacks' (state '{p1Fsm.ActiveStateName}') while only P2 is fishing: given to P2's (state '{p2Fsm.ActiveStateName}')");
		}
		if (Coop.InP2())
		{
			// Sent by P2's own lure (already in P2 context) but aimed at P1's FSM.
			p2Fsm.Event(ev);
			return true;
		}
		Coop.EnterP2();
		try
		{
			p2Fsm.Event(ev);
		}
		finally
		{
			Coop.ExitP2();
		}
		return true;
	}
}

[HarmonyPatch(typeof(Fsm), "ProcessEvent")]
internal static class FishingEventPatch
{
	[HarmonyPriority(Priority.First)]
	private static bool Prefix(Fsm __instance, FsmEvent fsmEvent) => !FishingFix.P2Fishing || !FishingFix.Redirect(__instance, fsmEvent);
}
