// Camera focus on demand: a player clicks both sticks together (L3+R3) on her controller and the camera follows only her
// (normal zoom, no shared view, no leash pulling the other one back). Clicking again, or the other player clicking hers,
// changes it. It turns off by itself when the followed player is parked, down or dead.
using System;
using System.Reflection;
using HarmonyLib;
using InControl;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class CameraFocus
{
	public static int Focus; // 0 shared, 1 P1, 2 P2 (asked with L3+R3)
	// What the camera does: the asked focus, or P1 alone while P2 is out of play for a moment (held by a sand worm,
	// dying to a hazard or coming back from it). Without this the shared view stretches towards P2 being dragged
	// away and snaps back when she reappears next to P1.
	public static int Effective => Focus != 0 ? Focus : (autoP1 ? 1 : 0);
	internal static BepInEx.Configuration.ConfigEntry<bool> AutoP1Enabled;
	private static bool autoP1;
	private static float autoUntil;

	private static void TickAuto(HeroController h1, HeroController h2)
	{
		bool want = false;
		if (AutoP1Enabled != null && AutoP1Enabled.Value && Focus == 0 && h1 != null && h2 != null && !p1Down() && !h1.cState.dead
			&& !h1.cState.hazardDeath && !h1.cState.hazardRespawning && !parked() && !p2Down())
		{
			bool out2 = h2.cState.hazardDeath || h2.cState.hazardRespawning || WormContextPatch.HoldsP2();
			if (out2)
			{
				autoUntil = Time.unscaledTime + 0.4f; // a moment more after she is back
			}
			want = out2 || Time.unscaledTime < autoUntil;
		}
		if (want != autoP1)
		{
			autoP1 = want;
			Plugin.Log.LogInfo(want ? "[Camera focus] P2 is out of play for a moment: the camera stays on P1" : "[Camera focus] P2 is back: shared view again");
		}
	}
	private static Func<InputDevice> p2Device;
	private static Func<bool> parked, p1Down, p2Down;
	private static bool failed;

	private static bool Bind()
	{
		if (p2Device != null)
		{
			return true;
		}
		if (failed)
		{
			return false;
		}
		try
		{
			p2Device = AccessTools.MethodDelegate<Func<InputDevice>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopInput"), "P2Device"));
			parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			return true;
		}
		catch (Exception e)
		{
			failed = true;
			p2Device = null;
			Plugin.Log.LogWarning("[Camera focus] the mod's input or state not found, focus button off: " + e.Message);
			return false;
		}
	}

	public static void Tick()
	{
		if (!Plugin.CameraFocusButton.Value || !Bind() || !Coop.Bind() || !Coop.P2Exists())
		{
			Set(0, "off or no P2");
			autoP1 = false;
			return;
		}
		HeroController h1 = Coop.P1Hero(), h2 = Coop.P2Hero();
		TickAuto(h1, h2);
		if (Focus == 2 && (h2 == null || parked() || p2Down() || h2.cState.dead))
		{
			Set(0, "P2 parked, down or dead");
		}
		if (Focus == 1 && (h1 == null || p1Down() || h1.cState.dead))
		{
			Set(0, "P1 down or dead");
		}
		GameManager gm = GameManager.instance;
		if (gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.isPaused)
		{
			return;
		}
		InputDevice d2 = p2Device();
		foreach (InputDevice d in InputManager.Devices)
		{
			// both sticks held, one of them just clicked: a single stick click happens by accident while playing
			if (d == null || !d.LeftStickButton.IsPressed || !d.RightStickButton.IsPressed
				|| !(d.LeftStickButton.WasPressed || d.RightStickButton.WasPressed))
			{
				continue;
			}
			int who = d == d2 ? 2 : 1;
			Set(Focus == who ? 0 : who, $"L3+R3 on {d.Name} ({(who == 2 ? "P2's" : "P1's")} controller)");
			break;
		}
	}

	private static void Set(int f, string why)
	{
		if (f == Focus)
		{
			return;
		}
		Focus = f;
		Plugin.Log.LogInfo($"[Camera focus] {(f == 0 ? "shared view again" : $"camera follows only P{f}")} ({why})");
	}
}

internal static class CameraFocusPatches
{
	private static readonly Type Cam = AccessTools.TypeByName("SilksongCoop.CoopCamera");

	[HarmonyPatch]
	private static class ViewOff
	{
		private static MethodBase TargetMethod() => AccessTools.Method(Cam, "IsCoopViewActive");

		private static bool Prefix(ref bool __result, ref HeroController p1)
		{
			if (CameraFocus.Effective == 0)
			{
				return true;
			}
			p1 = HeroController.UnsafeInstance;
			__result = false; // no shared view: zoom back to normal, the camera on one hero
			return false;
		}
	}

	[HarmonyPatch]
	private static class OnP2
	{
		private static MethodBase TargetMethod() => AccessTools.Method(Cam, "FocusPosition");

		[HarmonyPriority(Priority.Last)]
		private static void Postfix(Transform heroTransform, ref Vector3 __result)
		{
			// Only the asked focus jumps to P1; the automatic one lets the mod's own midpoint weight slide to P1 (no snap).
			if (CameraFocus.Focus == 1)
			{
				__result = heroTransform.position;
			}
			else if (CameraFocus.Effective == 2 && Coop.P2Hero() is HeroController h2 && h2 != null)
			{
				Vector3 p = h2.transform.position;
				__result = new Vector3(p.x, p.y, heroTransform.position.z);
			}
		}
	}

	[HarmonyPatch]
	private static class NoLeash
	{
		private static MethodBase TargetMethod() => AccessTools.Method(Cam, "TickLeash");

		private static bool Prefix() => CameraFocus.Effective == 0;
	}
}
