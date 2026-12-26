// La acción PlayMaker 'HeroControllerMethods' (RelinquishControl, RegainControl...) guarda para siempre la primera
// heroína que usó. Los objetos reciclados (el escupitajo 'Slab Fly Glob' sale de un pool) conservan esa copia: un
// glob que atrapó a P2 y luego toca a P1 escondía a P1 (acciones con la global 'Hero') pero le quitaba el control a
// P2, y al revés; con P1 sin control el "cutscene follow" del mod traía a P2 encima (las dos pegadas) y el
// 'Burst Out' devolvía el control solo a una. Aquí la acción vuelve a mirar quién es la heroína en cada entrada al
// estado, pero solo en FSM con dueña conocida (las de una heroína y los globs); en las demás solo avisa. Log: [Hero action] cuando la copia guardada era de la otra jugadora.
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(HeroControllerMethods), "OnEnter")]
internal static class HeroActionCache
{
	internal static ConfigEntry<bool> Enabled;

	private static AccessTools.FieldRef<HeroControllerMethods, HeroController> cached;
	private static bool failed;
	private static readonly HashSet<string> logged = new HashSet<string>();

	private static bool Prepare()
	{
		try
		{
			cached = AccessTools.FieldRefAccess<HeroControllerMethods, HeroController>("heroController");
		}
		catch (System.Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Hero action] HeroControllerMethods.heroController not found (different game version?): pooled objects may act on the wrong player: " + e.Message);
		}
		return !failed;
	}

	private static void Prefix(HeroControllerMethods __instance)
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController had = cached(__instance);
		if (had == null)
		{
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		if (p1 == null || p2 == null)
		{
			return;
		}
		// A hero's own FSMs always act on that hero, whatever the context of the call.
		Fsm fsm = __instance.Fsm;
		GameObject go = fsm != null ? fsm.GameObject : null;
		HeroController want;
		bool change = true;
		if (go != null && go.transform.IsChildOf(p2.transform))
		{
			want = p2;
		}
		else if (go != null && go.transform.IsChildOf(p1.transform))
		{
			want = p1;
		}
		else if (GlobFix.TrapOwner(fsm, out bool trapP2))
		{
			want = trapP2 ? p2 : p1;
		}
		else
		{
			// Other FSMs have no known owner (a state entered from P2's context may be followed by one entered from
			// P1's): left as the game has them, only reported.
			want = Coop.InP2() ? p2 : p1;
			change = false;
		}
		if ((object)had == want)
		{
			return;
		}
		if (change)
		{
			cached(__instance) = want;
		}
		if (logged.Count >= 200)
		{
			return;
		}
		string key = (go != null ? go.name : "?") + "/" + (fsm != null ? fsm.Name : "?");
		if (logged.Add(key))
		{
			Plugin.Log.LogInfo($"[Hero action] '{key}' state '{(fsm != null ? fsm.ActiveStateName : "?")}': {__instance.method} was kept for {((object)had == p2 ? "P2" : "P1")}, "
				+ (change ? "now acts on " : "left alone (no known owner); the context says ") + ((object)want == p2 ? "P2" : "P1") + " (logged once per FSM)");
		}
	}
}
