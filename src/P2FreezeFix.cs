// La cámara se congelaba cuando el gusano de la arena agarraba a P2 (Coral_27, 2026-12-20): la FSM 'Sand Centipede Hero
// Damager/Control' (estado 'Hit', en contexto P2 gracias a WormContext) congela la cámara con CameraFreezeInPlace
// (freezeTarget: el objetivo pasa a FREE). La FSM no la suelta nunca: la muerte por peligro de P2 no pasa por
// GameManager.PlayerDeadFromHazard (el mod la cambia por CoopHazard.P2Recover, que no toca la cámara) y RestoreCamera
// del mod solo corre en la vuelta de P1. Así la cámara quedaba parada (vista compartida apagada) hasta que
// Rescue.Unfreeze la soltaba tras 1,5 s de calma, y P1 jugaba sin verse.
//
// Aquí: un congelado pedido en contexto P2 mientras P1 está en pie, sin transición ni secuencia de P1, se ignora (la
// cámara sigue con P1 y la vista compartida, lock zones incluidas). Su StopFreeze emparejado (si llega con la cámara
// sin congelar) también se ignora, para no sacarla de una lock zone. FadeOut y el posicionamiento de cámara
// (SetMode(FROZEN) directo) no pasan por aquí. Rescue.Unfreeze sigue de red de seguridad.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class P2FreezeFix
{
	internal static ConfigEntry<bool> Enabled;

	private static Func<bool> p1Down, cutscene;
	private static float nextLog = -100f;
	private static float skippedAt = -100f;

	// A StopFreeze within this time of an ignored freeze, with the camera not frozen, is that freeze's pair.
	private const float PairWindow = 20f;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		cutscene = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"));
		yield return AccessTools.Method(typeof(CameraController), nameof(CameraController.FreezeInPlace));
		yield return AccessTools.Method(typeof(CameraController), nameof(CameraController.StopFreeze));
	}

	// P2's context, P2 out, P1 up and playing, a normal gameplay moment: P1 keeps the camera.
	private static bool P1KeepsCamera()
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || !Coop.P2Exists() || !Coop.InP2())
		{
			return false;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		if (p1 == null || p2 == null || !p1.gameObject.activeInHierarchy || p1Down())
		{
			return false;
		}
		HeroControllerStates s = p1.cState;
		if (s.dead || s.hazardDeath || s.hazardRespawning || s.transitioning)
		{
			return false;
		}
		GameManager gm = GameManager.instance;
		return gm != null && gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition && !CameraController.IsPositioningCamera && !cutscene();
	}

	private static bool Prefix(CameraController __instance, MethodBase __originalMethod)
	{
		try
		{
			if (!P1KeepsCamera())
			{
				return true;
			}
			bool freeze = __originalMethod.Name == nameof(CameraController.FreezeInPlace);
			if (freeze)
			{
				skippedAt = Time.unscaledTime;
				Log("[Camera] freeze asked for P2 ignored (P1 keeps the camera); asked by ");
				return false;
			}
			// StopFreeze: only the pair of a freeze we ignored, with the camera not frozen (it would only take the
			// camera out of LOCKED, a lock zone, into FOLLOWING).
			if (__instance.mode != CameraController.CameraMode.FROZEN && Time.unscaledTime - skippedAt < PairWindow)
			{
				Log("[Camera] stop-freeze asked for P2 ignored (its freeze was ignored; the camera stays as it is); asked by ");
				return false;
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Camera] P2 freeze fix: " + e.Message);
		}
		return true;
	}

	// At most one line every 5 s.
	private static void Log(string head)
	{
		float now = Time.unscaledTime;
		if (now < nextLog)
		{
			return;
		}
		nextLog = now + 5f;
		Plugin.Log.LogInfo(head + Caller());
	}

	// The executing FSM (the usual caller, through a CameraFreezeInPlace action) and 3 useful stack frames.
	private static string Caller()
	{
		var sb = new StringBuilder();
		Fsm f = FsmExecutionStack.ExecutingFsm;
		if (f != null)
		{
			GameObject go = f.GameObject;
			sb.Append("FSM '").Append(go != null ? go.name : "?").Append('/').Append(f.Name).Append("' state '")
				.Append(FsmExecutionStack.ExecutingStateName ?? "?").Append("'; ");
		}
		var st = new System.Diagnostics.StackTrace(2, false);
		int n = 0;
		for (int i = 0; i < st.FrameCount && n < 3; i++)
		{
			MethodBase m = st.GetFrame(i)?.GetMethod();
			if (m == null)
			{
				continue;
			}
			Type t = m.DeclaringType;
			string name = m.Name;
			if ((t != null && (t == typeof(P2FreezeFix) || t.Namespace == "HarmonyLib")) || name.Contains("FreezeInPlace") || name.Contains("StopFreeze"))
			{
				continue;
			}
			if (n++ > 0)
			{
				sb.Append(" < ");
			}
			if (t != null)
			{
				sb.Append(t.Name).Append('.');
			}
			sb.Append(name);
		}
		if (n == 0)
		{
			sb.Append("(no stack)");
		}
		return sb.ToString();
	}
}
