// Corrientes de aire (Updraft Region): el juego cuenta entradas y salidas de P1 (HeroController.updraftsEntered) y
// solo apaga cState.inUpdraft cuando la cuenta vuelve a cero. Si P1 muere por pinchos dentro de la corriente, el mod
// la devuelve junto a P2 en vez de usar el respawn del juego, la salida nunca se cuenta y P1 queda "en corriente"
// (planeando/flotando) hasta cambiar de sala. Aquí, si P1 figura en corriente pero su cuerpo no toca ninguna de las
// corrientes que el mod conoce durante medio segundo, se llama al ResetUpdraft del propio juego. Log: [Updraft fix].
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
			if (regions == null || regionFsm == null || regionTriggers == null)
			{
				throw new Exception("CoopUpdraft.regions / Region.Fsm / Region.Triggers");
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
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || Coop.InP2() || __instance != Coop.P1Hero() || !Look())
		{
			return;
		}
		PlayMakerFSM fsm = FsmExecutionStack.ExecutingFsm?.Owner as PlayMakerFSM;
		if (fsm == null || !Known(fsm))
		{
			unknownSource = true;
		}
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
			outsideSince = -1f;
			return;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 == null || !p1.cState.inUpdraft)
		{
			outsideSince = -1f;
			unknownSource = false;
			return;
		}
		if (unknownSource || Coop.InP2() || p1.cState.dead || p1.cState.hazardDeath || p1.cState.hazardRespawning || p1.cState.transitioning || !Look())
		{
			outsideSince = -1f;
			return;
		}
		if (bodyOwner != p1)
		{
			bodyOwner = p1;
			body = p1.GetComponent<Collider2D>();
		}
		if (body == null || !body.enabled || Inside())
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

	private static bool Inside()
	{
		for (int i = 0; i < regions.Count; i++)
		{
			object r = regions[i];
			PlayMakerFSM fsm = regionFsm.GetValue(r) as PlayMakerFSM;
			if (fsm == null || !fsm.isActiveAndEnabled || !(regionTriggers.GetValue(r) is Collider2D[] cols))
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
					return true;
				}
			}
		}
		return false;
	}
}
