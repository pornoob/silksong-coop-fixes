// Respaldo para la "cámara perdida": si P2 lleva unos segundos fuera de la pantalla, por la razón que sea,
// se lo trae junto a P1. La correa del mod (CoopCamera.TickLeash) se salta muchos casos (P2 corriendo, en un
// movimiento especial, cámara congelada...) y entonces P2 puede quedar fuera de cuadro para siempre.
// También deja en el log por qué la vista compartida se apaga (coop view off), para encontrar la causa.
using System;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class Rescue
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<float> Seconds;

	private static Func<bool> p2Exists;
	private static Func<bool> p2Parked;
	private static Func<HeroController> p2Hero;
	private static Func<bool> p2Down;
	private static Func<bool> p1Down;
	private static Action<bool> teleport;
	private static bool ready;

	private static float offscreen;
	private static float cooldownUntil;
	private static string lastViewState;
	private static float frozenFor;
	private static float frozenOut;
	private static string lastWhyNot;

	public static void Init()
	{
		try
		{
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
			p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			teleport = AccessTools.MethodDelegate<Action<bool>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner"), "TeleportToP1"));
			ready = true;
			Plugin.Log.LogInfo("[Rescue] off-screen rescue ready");
		}
		catch (Exception e)
		{
			Plugin.Log.LogError("[Rescue] SilksongCoop internals not found, off-screen rescue off: " + e.Message);
		}
	}

	private static bool Busy(HeroControllerStates s) => s.dead || s.hazardDeath || s.hazardRespawning || s.transitioning;

	public static void Tick()
	{
		if (!ready || !p2Exists())
		{
			offscreen = 0f;
			return;
		}
		if (p2Parked())
		{
			// P2 cocooned or away: the camera is P1's alone, and it must not stay frozen either.
			offscreen = 0f;
			HeroController hp1 = HeroController.UnsafeInstance;
			GameManager gm0 = GameManager.instance;
			GameCameras gc0 = GameCameras.instance;
			if (hp1 != null && gm0 != null && gc0 != null && gc0.cameraController != null)
			{
				Unfreeze(gc0.cameraController, hp1, null, gm0);
			}
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		HeroController p2 = p2Hero();
		GameManager gm = GameManager.instance;
		GameCameras gc = GameCameras.instance;
		if (p1 == null || p2 == null || gm == null || gc == null || gc.mainCamera == null || gc.cameraController == null)
		{
			offscreen = 0f;
			return;
		}
		LogViewState(gc.cameraController, p1, p2);
		if (gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition)
		{
			SafeSpot.Track(p1, p2);
		}
		Unfreeze(gc.cameraController, p1, p2, gm);
		if (!Enabled.Value || gm.GameState != GameState.PLAYING || gm.IsInSceneTransition || Time.timeScale <= Mathf.Epsilon
			|| !p2.gameObject.activeInHierarchy || Busy(p1.cState) || Busy(p2.cState) || p1Down() || p2Down()
			|| GrabOwner.PausesRescue() // held by an enemy: pulling P2 out mid-grab left the enemy's FSM half way
			|| CameraFocus.Effective != 0) // a player asked for the camera (L3+R3): the other may be off-screen on purpose
		{
			offscreen = 0f;
			return;
		}
		// Looking up/down moves the camera ~6 units: pause the count like the mod's leash does, but at most 8 s
		// (a look flag could stay stuck, and P2 must not be left stranded).
		if (Looking(p1.cState) || Looking(p2.cState))
		{
			lookWait += Time.unscaledDeltaTime;
			if (lookWait < 8f)
			{
				return;
			}
		}
		else
		{
			lookWait = 0f;
		}
		Vector3 v = gc.mainCamera.WorldToViewportPoint(p2.transform.position);
		bool out_ = v.x < -0.05f || v.x > 1.05f || v.y < -0.05f || v.y > 1.05f;
		if (!out_)
		{
			offscreen = 0f;
			return;
		}
		offscreen += Time.unscaledDeltaTime;
		if (offscreen < Seconds.Value || Time.unscaledTime < cooldownUntil)
		{
			return;
		}
		Plugin.Log.LogInfo($"[Rescue] P2 off-screen for {offscreen:F1}s (P1 {p1.transform.position}, P2 {p2.transform.position}, viewport {v}); bringing P2 to P1. "
			+ $"P2 states: sprinting={p2.cState.isSprinting} fsmMove={p2.cState.isInCancelableFSMMove} mantling={p2.cState.mantling} acceptingInput={p2.acceptingInput} controlRelinquished={p2.controlReqlinquished}; camera mode {gc.cameraController.mode}");
		offscreen = 0f;
		cooldownUntil = Time.unscaledTime + 3f;
		teleport(true);
	}

	private static float lookWait;

	private static bool Looking(HeroControllerStates s) => s.lookingUp || s.lookingDown || s.lookingUpRing || s.lookingDownRing;

	// A hazard death (P2's especially: the mod brings P2 back itself) can leave the camera FROZEN for good;
	// the mod's RestoreCamera only fixes FREE targets and LOCKED without a zone. Unfreeze it when nobody is
	// dying, respawning, in a transition or in a cutscene.
	private static void Unfreeze(CameraController cc, HeroController p1, HeroController p2, GameManager gm)
	{
		// With P1 down the camera follows P2 and P1's own states don't matter (P1 is hidden, without input).
		bool p1Down_ = p1Down();
		bool p1Calm = p1Down_ || (!Busy(p1.cState) && p1.acceptingInput && !p1.controlReqlinquished);
		// P2 down (cocooned) or parked doesn't hold the camera: it's P1's then.
		bool p2Out = p2 == null || !p2.gameObject.activeInHierarchy || p2Down();
		bool p2Calm = p2Out || !Busy(p2.cState);
		bool calm = cc.mode == CameraController.CameraMode.FROZEN && gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition
			&& !CameraController.IsPositioningCamera && p1Calm && p2Calm && !(p1Down_ && p2Out)
			&& Time.timeScale > Mathf.Epsilon;
		// Second rule: frozen while a living player is off the screen for 2.5 s is never a cutscene shot worth keeping.
		bool frozen = cc.mode == CameraController.CameraMode.FROZEN && gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition
			&& Time.timeScale > Mathf.Epsilon && !p1.cState.dead && !p1.cState.hazardDeath && (p2Out || (!p2.cState.dead && !p2.cState.hazardDeath));
		bool someoneOut = frozen && ((!p1Down_ && Off(p1)) || (!p2Out && Off(p2)));
		frozenOut = someoneOut ? frozenOut + Time.unscaledDeltaTime : 0f;
		if (frozenOut >= 2.5f)
		{
			frozenOut = 0f;
			calm = true;
			frozenFor = 99f;
			Plugin.Log.LogInfo($"[Rescue] camera frozen with a player off-screen for 2.5s (P1 input {p1.acceptingInput}, relinquished {p1.controlReqlinquished}, P1 respawning {p1.cState.hazardRespawning}, P2 respawning {(p2 != null && p2.cState.hazardRespawning)}); forcing it free");
		}
		if (!calm)
		{
			frozenFor = 0f;
			return;
		}
		frozenFor += Time.unscaledDeltaTime;
		// P2 just back from a hazard death with P1 down: nobody else releases the worm's freeze, and she must see where she is.
		if (frozenFor < (p1Down_ && Time.unscaledTime - P2ReturnedAt < 4f ? 0.25f : 1.5f))
		{
			return;
		}
		frozenFor = 0f;
		CameraTarget t = cc.camTarget;
		bool locked = cc.CurrentLockArea != null;
		string before = $"mode {cc.mode}, target {(t != null ? t.mode.ToString() : "none")}";
		cc.StopFreeze(stopFreezeTarget: false);
		if (t != null && t.mode == CameraTarget.TargetMode.FREE && !t.IsFreeModeManual)
		{
			t.mode = locked ? CameraTarget.TargetMode.LOCK_ZONE : CameraTarget.TargetMode.FOLLOW_HERO;
		}
		if (locked)
		{
			cc.SetMode(CameraController.CameraMode.LOCKED);
		}
		Plugin.Log.LogInfo($"[Rescue] camera was frozen with nobody dying or in a cutscene ({before}; P1 down {p1Down_}); unfrozen -> mode {cc.mode}, target {(t != null ? t.mode.ToString() : "none")}, lock zone {(locked ? cc.CurrentLockArea.name : "none")}");
	}

	internal static float P2ReturnedAt = -100f;

	private static bool Off(HeroController h)
	{
		Camera cam = GameCameras.instance != null ? GameCameras.instance.mainCamera : null;
		if (cam == null || h == null)
		{
			return false;
		}
		Vector3 v = cam.WorldToViewportPoint(h.transform.position);
		return v.x < -0.02f || v.x > 1.02f || v.y < -0.02f || v.y > 1.02f;
	}

	// Logs every change of the things that make the mod turn the shared view off.
	// The values the line is made of, compared first: building the string every frame (enums and bools boxed by the
	// interpolation) was ~0.6 KB of garbage per frame; it is built only when one of them changed.
	private struct ViewState
	{
		public CameraController.CameraMode Mode;
		public bool HasTarget;
		public CameraTarget.TargetMode TargetMode;
		public bool AllowExit, P1Transitioning, P2Active, P2Down, P1Down;
		public GameState Game;
	}

	private static ViewState lastView;
	private static bool haveView;

	private static void LogViewState(CameraController cc, HeroController p1, HeroController p2)
	{
		CameraTarget t = cc.camTarget;
		var v = new ViewState
		{
			Mode = cc.mode, HasTarget = t != null, TargetMode = t != null ? t.mode : default, AllowExit = cc.AllowExitingSceneBounds,
			P1Transitioning = p1.cState.transitioning, P2Active = p2.gameObject.activeInHierarchy, P2Down = p2Down(), P1Down = p1Down(),
			Game = GameManager.instance.GameState,
		};
		if (haveView && v.Mode == lastView.Mode && v.HasTarget == lastView.HasTarget && v.TargetMode == lastView.TargetMode
			&& v.AllowExit == lastView.AllowExit && v.P1Transitioning == lastView.P1Transitioning && v.P2Active == lastView.P2Active
			&& v.P2Down == lastView.P2Down && v.P1Down == lastView.P1Down && v.Game == lastView.Game)
		{
			return;
		}
		haveView = true;
		lastView = v;
		string s = $"camera mode {cc.mode}, target mode {(t != null ? t.mode.ToString() : "none")}, allowExitBounds {cc.AllowExitingSceneBounds}, "
			+ $"P1 transitioning {v.P1Transitioning}, P2 active {v.P2Active}, P2 down {v.P2Down}, P1 down {v.P1Down}, game {v.Game}";
		if (s != lastViewState)
		{
			lastViewState = s;
			Plugin.Log.LogInfo("[Rescue] view state: " + s);
		}
	}
}
