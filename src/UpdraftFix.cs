// Corrientes de aire (Updraft Region): el juego cuenta entradas y salidas de P1 (HeroController.updraftsEntered) y
// solo apaga cState.inUpdraft cuando la cuenta vuelve a cero. Si P1 muere por pinchos dentro de la corriente, el mod
// la devuelve junto a P2 en vez de usar el respawn del juego, la salida nunca se cuenta y P1 queda "en corriente"
// (planeando/flotando) hasta cambiar de sala. Aquí, si P1 figura en corriente pero su cuerpo no toca ninguna de las
// corrientes que el mod conoce durante medio segundo, se llama al ResetUpdraft del propio juego. Log: [Updraft fix].
//
// Al revés también: la FSM de la corriente ('Updraft Region/Control') llama a EnterUpdraft UNA vez, al pasar a su estado
// 'Enter', y sobre una sola heroína (la global 'Hero'). Si 'Hero' es P2 en ese momento, o el paso ya se gastó, P1 está
// dentro y nadie la levanta
// (conchas de Bay_Island_Clam). Aquí, si P1 toca una corriente cuya FSM ya está en 'Enter' y no figura en corriente, se
// la mete con la misma llamada. Y la llamada de esa FSM sobre P2 se descarta: a P2 ya la lleva el mod, y contarla dos
// veces la dejaría "en corriente" al salir.
using System;
using System.Collections;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(HeroController), "EnterUpdraft")]
internal static class UpdraftFix
{
	internal static ConfigEntry<bool> Enabled;

	private const float OutsideBeforeReset = 0.5f;

	private static bool looked, broken;
	private static IList regions;
	private static FieldInfo regionFsm, regionTriggers;
	private static PropertyInfo regionSpeed;
	private const float InsideBeforeLift = 0.1f;
	private static float insideSince = -1f;
	private static bool lifting;
	private static HeroController bodyOwner;
	private static Collider2D body;
	private static float outsideSince = -1f;
	private static bool unknownSource;
	private static int logs;

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			Type t = AccessTools.TypeByName("SilksongCoop.CoopUpdraft");
			regions = (IList)AccessTools.Field(t, "regions").GetValue(null);
			Type r = AccessTools.Inner(t, "Region");
			regionFsm = AccessTools.Field(r, "Fsm");
			regionTriggers = AccessTools.Field(r, "Triggers");
			regionSpeed = AccessTools.Property(r, "Speed");
			if (regions == null || regionFsm == null || regionTriggers == null || regionSpeed == null)
			{
				throw new Exception("CoopUpdraft.regions / Region.Fsm / Region.Triggers / Region.Speed");
			}
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Updraft fix] SilksongCoop internals not found, fix off: " + e.Message);
		}
		return !broken;
	}

	// After the mod's own prefix has learned the region: an updraft P1 enters from something the mod doesn't know
	// (a hero FSM, code) can't be checked by overlap, so it is left alone until it ends by itself.
	private static void Postfix(HeroController __instance)
	{
		if (lifting || Enabled == null || !Enabled.Value || !Coop.Bind() || Coop.InP2() || __instance != Coop.P1Hero() || !Look())
		{
			return;
		}
		PlayMakerFSM fsm = FsmExecutionStack.ExecutingFsm?.Owner as PlayMakerFSM;
		if (fsm == null || !Known(fsm))
		{
			unknownSource = true;
		}
	}

	// True when a scene updraft's own FSM is calling Enter/ExitUpdraft on P2: CoopUpdraft already does that for her.
	internal static bool SceneCallOnP2(HeroController hero)
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || Coop.InP2() || !Coop.P2Exists() || hero != Coop.P2Hero() || !Look())
		{
			return false;
		}
		PlayMakerFSM fsm = FsmExecutionStack.ExecutingFsm?.Owner as PlayMakerFSM;
		return fsm != null && Known(fsm);
	}

	private static bool Known(PlayMakerFSM fsm)
	{
		for (int i = 0; i < regions.Count; i++)
		{
			if (ReferenceEquals(regionFsm.GetValue(regions[i]), fsm))
			{
				return true;
			}
		}
		return false;
	}

	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || !Coop.P2Exists())
		{
			outsideSince = insideSince = -1f;
			return;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 == null || !p1.cState.inUpdraft)
		{
			outsideSince = -1f;
			unknownSource = false;
			Lift(p1);
			return;
		}
		insideSince = -1f;
		if (unknownSource || Coop.InP2() || p1.cState.dead || p1.cState.hazardDeath || p1.cState.hazardRespawning || p1.cState.transitioning || !Look())
		{
			outsideSince = -1f;
			return;
		}
		FindBody(p1);
		if (body == null || !body.enabled || Inside(false) != null)
		{
			outsideSince = -1f;
			return;
		}
		if (outsideSince < 0f)
		{
			outsideSince = Time.time;
			return;
		}
		if (Time.time - outsideSince < OutsideBeforeReset)
		{
			return;
		}
		outsideSince = -1f;
		p1.ResetUpdraft();
		if (logs < 40)
		{
			logs++;
			Vector3 at = p1.transform.position;
			Plugin.Log.LogInfo($"[Updraft fix] P1 was still marked as inside an updraft {OutsideBeforeReset:0.0}s after leaving every updraft of the room ({regions.Count} known), at ({at.x:0.00}, {at.y:0.00}), on ground {p1.cState.onGround}: updraft state reset");
		}
	}

	private static void FindBody(HeroController p1)
	{
		if (bodyOwner != p1)
		{
			bodyOwner = p1;
			body = p1.GetComponent<Collider2D>();
		}
	}

	// P1 stands in an updraft whose FSM already spent its one EnterUpdraft call without lifting her (it went to P2).
	private static void Lift(HeroController p1)
	{
		object region = null;
		if (p1 != null && !Coop.InP2() && !p1.cState.dead && !p1.cState.hazardDeath && !p1.cState.hazardRespawning && !p1.cState.transitioning && Look() && regions.Count > 0)
		{
			FindBody(p1);
			if (body != null && body.enabled)
			{
				region = Inside(true);
			}
		}
		if (region == null)
		{
			insideSince = -1f;
			return;
		}
		if (insideSince < 0f)
		{
			insideSince = Time.time;
			return;
		}
		if (Time.time - insideSince < InsideBeforeLift)
		{
			return;
		}
		insideSince = -1f;
		float speed = (float)regionSpeed.GetValue(region);
		if (!(speed > 0f))
		{
			return;
		}
		lifting = true;
		try
		{
			p1.EnterUpdraft(speed);
		}
		finally
		{
			lifting = false;
		}
		if (logs < 40)
		{
			logs++;
			Vector3 at = p1.transform.position;
			Plugin.Log.LogInfo($"[Updraft fix] P1 is in an updraft whose one lift call was already spent without her: lifted too (speed {speed:0.##}), at ({at.x:0.00}, {at.y:0.00})");
		}
	}

	// The region P1's body overlaps, or null. spent: only regions whose FSM is in 'Enter' (its call already made).
	private static object Inside(bool spent)
	{
		for (int i = 0; i < regions.Count; i++)
		{
			object r = regions[i];
			PlayMakerFSM fsm = regionFsm.GetValue(r) as PlayMakerFSM;
			if (fsm == null || !fsm.isActiveAndEnabled || (spent && fsm.ActiveStateName != "Enter") || !(regionTriggers.GetValue(r) is Collider2D[] cols))
			{
				continue;
			}
			for (int j = 0; j < cols.Length; j++)
			{
				Collider2D c = cols[j];
				if (c == null || !c.isActiveAndEnabled)
				{
					continue;
				}
				ColliderDistance2D d = c.Distance(body);
				if (d.isValid && d.isOverlapped)
				{
					return r;
				}
			}
		}
		return null;
	}
}

[HarmonyPatch(typeof(HeroController), "EnterUpdraft")]
internal static class UpdraftSceneEnterP2Patch
{
	private static bool Prefix(HeroController __instance) => !UpdraftFix.SceneCallOnP2(__instance);
}

[HarmonyPatch(typeof(HeroController), "ExitUpdraft")]
internal static class UpdraftSceneExitP2Patch
{
	// The scene FSM only counts P1 (the mod's trackers ignore P2), so an exit it sends to P2 is P1's.
	private static bool Prefix(HeroController __instance)
	{
		if (!UpdraftFix.SceneCallOnP2(__instance))
		{
			return true;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 != null && p1.cState.inUpdraft)
		{
			p1.ExitUpdraft();
		}
		return false;
	}
}
