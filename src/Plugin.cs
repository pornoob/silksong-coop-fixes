// Complemento para "True Local Co-op" (SilksongCoop): mirada hacia adelante por jugador en la cámara compartida.
//
// El mod original apaga la mirada hacia adelante del juego en co-op (LookAhead = valor * (1 - midpointWeight))
// y encuadra solo a las dos Hornets. Quien va en la orilla de la pantalla no ve lo que viene.
// Aquí el encuadre (zoom y centro) incluye, además de cada jugador, un punto delante de él:
// hacia donde mira y, si va cayendo, hacia abajo. Si no cabe todo con el zoom máximo, se recorta la mirada
// hacia adelante antes de dejar a alguien fuera de cuadro.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[BepInPlugin("silksongcoop.camera.lookahead", "Silksong Coop Fixes", "0.3.9")]
[BepInDependency("silksongcoop")]
public class Plugin : BaseUnityPlugin
{
	internal static BepInEx.Logging.ManualLogSource Log;

	internal static ConfigEntry<bool> CameraFocusButton;
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<float> AheadX;
	internal static ConfigEntry<float> AheadDown;
	internal static ConfigEntry<float> FallSpeed;
	internal static ConfigEntry<float> Smoothing;
	internal static ConfigEntry<bool> MemoryLog;
	internal static ConfigEntry<bool> GcGuard;

	private void Awake()
	{
		Log = Logger;
		if (StartupWatch.ConfigSaysOn())
		{
			AllocDiag.Startup("Plugin.Awake start", Log);
		}
		Enabled = Config.Bind("Camera", "Enabled", true, "Frame what lies ahead of each player in co-op, not only the players.");
		AheadX = Config.Bind("Camera", "LookAheadX", 6f, new ConfigDescription("Units framed in front of each player, in the direction she faces.", new AcceptableValueRange<float>(0f, 14f)));
		AheadDown = Config.Bind("Camera", "LookAheadDown", 4f, new ConfigDescription("Units framed below a player while she falls.", new AcceptableValueRange<float>(0f, 10f)));
		FallSpeed = Config.Bind("Camera", "FallSpeed", 8f, new ConfigDescription("Downward speed from which a player counts as falling.", new AcceptableValueRange<float>(1f, 30f)));
		Smoothing = Config.Bind("Camera", "Smoothing", 14f, new ConfigDescription("Units per second the look-ahead point moves when a player turns or starts falling. Lower is smoother.", new AcceptableValueRange<float>(2f, 60f)));
		PadClaimPatch.Enabled = Config.Bind("Controllers", "ClaimPadWithButton", true, "If P2's pad goes quiet (or switches off and comes back as a new pad), a button pressed on any pad P1 isn't using gives that pad to P2.");
		PadClaimPatch.IdleSeconds = Config.Bind("Controllers", "ClaimAfterIdleSeconds", 3f, new ConfigDescription("Seconds without input on P2's pad before another pad can take over.", new AcceptableValueRange<float>(0.5f, 30f)));
		P1HazardReturnPatch.Always = Config.Bind("Hazards", "HazardReturnAlwaysSafeSpot", false, "false: after a hazard P1 comes back next to P2 when that spot is solid ground, and at the room's safe respawn point when it is quicksand or another hazard. true: always at the room's safe respawn point (can leave the players far apart).");
		Rescue.Enabled = Config.Bind("Camera", "OffscreenRescue", true, "If P2 stays off-screen for a few seconds, for any reason, bring P2 next to P1.");
		Rescue.Seconds = Config.Bind("Camera", "OffscreenRescueSeconds", 4f, new ConfigDescription("Seconds P2 may stay off-screen before being brought to P1.", new AcceptableValueRange<float>(1f, 30f)));
		Rescue.Init();
		CameraFocusButton = Config.Bind("Camera", "FocusButton", true, "A player clicks both sticks together (L3+R3) and the camera follows only her (normal zoom, no leash); click again, or the other player clicks hers, to change it.");
		TowerZoom.Enabled = Config.Bind("Camera", "TowerZoom", true, "In a narrow tall room (a tower about one screen wide) the shared camera may zoom out by the room's height, kept centred on its width (a little of what lies beside the tower shows). Off: the mod's cap by the narrower side (no zoom in towers).");
		TowerZoom.MaxTower = Config.Bind("Camera", "TowerMaxZoom", 1.8f, new ConfigDescription("Zoom cap in narrow tall rooms when TowerZoom is on (the mod's MaxZoom still applies).", new AcceptableValueRange<float>(1f, 2.4f)));
		HudSpool.OrbFollowsP2 = Config.Bind("HUD", "BindOrbFollowsP2Silk", true, "P2's binding circle shows P2's silk (white when P2 can bind). Off: it copies P1's circle live, as before 0.2.0.");
		HitFixPatch.Enabled = Config.Bind("Combat", "FixWrongPlayerHits", true, "An enemy hit that reaches a player who isn't touching the attack, while the other player is, goes to the other player.");
		WoundStartFix.Enabled = Config.Bind("Combat", "WoundGoesToToucher", true, "A multi-hit wound or grab started by an enemy goes to the player who touches its hitbox, not to the enemy's current target.");
		MemoryLog = Config.Bind("Debug", "MemoryLog", false, "Diagnosis: logs memory figures ([Mem]) every minute and after each room change, and managed allocations per plugin callback ([Alloc], [Alloc startup]), to hunt a leak. The object census after a room change can cause a short hitch. Off: nothing is patched or measured.");
		DarkDiag.On = Config.Bind("Debug", "DarkLog", false, "Diagnosis: log what dark covers hide the area around P2.");
		VignetteFix.LogOn = Config.Bind("Debug", "VignetteLog", false, "Diagnosis: dump P1's darkness vignette FSM once and log who switches it into its hazard-death state. The entry hook is applied at game start (turning it on needs a restart). The fix itself is Fixes.VignetteFix.");
		MapDiag.On = Config.Bind("Debug", "MapLog", false, "Diagnosis: log why a player can't open the quick map or the inventory ([Map diag]) and the quick map controller's state changes ([Map fix]). The [Map diag] hooks are applied at game start (needs a restart).");
		InverseMaskFix.On = Config.Bind("Fixes", "InverseMaskFix", true, "With one player inside a masked area and the other outside, hide the area's inverse mask so the player outside can see her part of the room.");
		VignetteFix.On = Config.Bind("Fixes", "VignetteFix", true, "Unstick P1's darkness vignette when its controller stays in its hazard-death state (the screen stayed mostly black outside dark zones).");
		TestBot.Mode = Config.Bind("Debug", "TestBot", BotMode.Off, "Debug only. A simple bot plays P2 through a fake pad: Follow walks after P1 and attacks nearby enemies; StayOnEnemy walks onto the nearest enemy and stands there without attacking. P2's real pad is ignored while this is on.");
		GcGuard = Config.Bind("Debug", "GcGuard", true, "If the game's own collector gets stuck (heap far above its threshold and no collection for a while), force a collection, so the heap can't balloon by gigabytes.");
		bool camera = Box.Init();
		var harmony = new Harmony("silksongcoop.camera.lookahead");
		foreach (Type type in typeof(Plugin).Assembly.GetTypes())
		{
			if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0)
			{
				continue;
			}
			if (!camera && (type == typeof(TickPatch) || type == typeof(FocusPatch)))
			{
				continue;
			}
			try
			{
				var applied = harmony.CreateClassProcessor(type).Patch();
				// Empty when its Prepare() said no (diagnostic hooks with their [Debug] option off) or it found no target.
				Log.LogInfo((applied == null || applied.Count == 0 ? "Patch skipped (option off or no target): " : "Patch applied: ") + type.Name);
			}
			catch (Exception e)
			{
				Log.LogError("Patch " + type.Name + " failed, that fix stays off: " + e.Message);
			}
		}
		ModPatchRescue.Apply(harmony);
		AllocDiag.Init();
	}

	private void LateUpdate()
	{
		if (AllocDiag.On)
		{
			AllocDiag.Mark m = AllocDiag.Begin();
			try
			{
				HudClone.LateTick();
			}
			finally
			{
				AllocDiag.End("HudClone late", m);
			}
		}
		else
		{
			HudClone.LateTick();
		}
		Run("P2 light", P2Light.LateTick);
		Run("Inverse mask", InverseMaskFix.LateTick);
	}

	private static readonly System.Collections.Generic.Dictionary<string, float> nextTickLog = new System.Collections.Generic.Dictionary<string, float>();

	// Each watchdog on its own: one failing doesn't stop the others; errors logged at most every 10 s.
	private static void Run(string name, System.Action tick)
	{
		if (AllocDiag.On)
		{
			AllocDiag.Mark m = AllocDiag.Begin();
			RunCore(name, tick);
			AllocDiag.End(name, m);
			return;
		}
		RunCore(name, tick);
	}

	private static void RunCore(string name, System.Action tick)
	{
		try
		{
			tick();
		}
		catch (System.Exception e)
		{
			if (!nextTickLog.TryGetValue(name, out float t) || Time.unscaledTime >= t)
			{
				nextTickLog[name] = Time.unscaledTime + 10f;
				Log.LogWarning($"[{name}] tick failed: {e}");
			}
		}
	}

	private void Update()
	{
		Run("Camera focus", CameraFocus.Tick);
		Run("Tracker ping", TrackerPingFix.Tick);
		// The mod's F5 re-reads only its own config file; re-read ours on the same key so edits here apply too.
		if (BepInEx.UnityInput.Current.GetKeyDown(KeyCode.F5))
		{
			Config.Reload();
			Logger.LogInfo("[Config] F5: reloaded " + Config.ConfigFilePath + $" (BindOrbFollowsP2Silk {HudSpool.OrbFollowsP2.Value})");
		}
		if (BellRider.P2Hero == null)
		{
			try
			{
				BellRider.P2Hero = AccessTools.MethodDelegate<System.Func<HeroController>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Hero"));
				FloatFix.P2Hero = BellRider.P2Hero;
				var ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
				FloatFix.EnterP2 = AccessTools.MethodDelegate<System.Action>(AccessTools.Method(ctx, "EnterP2"));
				FloatFix.ExitP2 = AccessTools.MethodDelegate<System.Action>(AccessTools.Method(ctx, "Exit"));
				FloatFix.P2Input = AccessTools.MethodDelegate<System.Func<InputHandler>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Input"));
			}
			catch (System.Exception e)
			{
				Log.LogWarning("[Setup] " + e.Message);
			}
		}
		Run("Rescue", Rescue.Tick);
		Run("Hit", HitFixPatch.TickFree);
		Run("Wound fix", WoundUnstick.Tick);
		Run("Wound start fix", WoundStartFix.Tick);
		Run("Cog unfreeze", CogUnfreeze.Tick);
		Run("Blackout", BlackoutFix.Tick);
		Run("Vignette fix", VignetteFix.Tick);
		Run("Dark diag", DarkDiag.Tick);
		Run("Bell ride", BellRider.Tick);
		Run("Float fix", FloatFix.Tick);
		Run("Inventory fix", P2MapShortcutPatch.Tick);
		Run("Map fix", MapFix.Tick);
		Run("Spa fix", SpaFix.Tick);
		Run("P2 smooth", P2Smooth.Tick);
		Run("Mem diag", MemDiag.Tick);
		Run("Alloc diag", AllocDiag.Tick);
		Run("GC guard", SilksongCoopCamera.GcGuard.Tick);
		Run("Test bot", TestBot.Tick);
		if (Input.GetKeyDown(KeyCode.F5))
		{
			Config.Reload();
		}
	}
}

internal static class Box
{
	private static Type coopCamera;
	private static Func<bool> p2Exists;
	private static Func<bool> p2Parked;
	private static Func<HeroController> p2Hero;
	private static Func<float> marginX;
	private static Func<float> marginY;
	private static Func<float> midpointWeight;
	private static FieldInfo allowedZoom;

	private const float BaseHalfWidth = 14.6f;
	private const float BaseHalfHeight = 8.3f;

	private static int frame = -1;
	private static Vector2 min, max;
	private static bool valid;
	private static Vector2 ahead1, ahead2;

	public static Type CoopCameraType => coopCamera;

	public static bool Init()
	{
		try
		{
			coopCamera = AccessTools.TypeByName("SilksongCoop.CoopCamera");
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
			p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
			marginX = AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(coopCamera, "MarginX"));
			marginY = AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(coopCamera, "MarginY"));
			midpointWeight = AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(coopCamera, "MidpointWeight"));
			allowedZoom = AccessTools.Field(coopCamera, "allowedZoom") ?? throw new MissingFieldException("CoopCamera.allowedZoom");
			return true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogError("SilksongCoop internals not found (different mod version?), look-ahead disabled: " + e.Message);
			return false;
		}
	}

	private static float AllowedZoom => (float)allowedZoom.GetValue(null);

	private static Vector2 AheadTarget(HeroController h)
	{
		HeroControllerStates s = h.cState;
		float x = (s.facingRight ? 1f : -1f) * Plugin.AheadX.Value;
		float y = (!s.onGround && h.current_velocity.y < 0f - Plugin.FallSpeed.Value) ? (0f - Plugin.AheadDown.Value) : 0f;
		return new Vector2(x, y);
	}

	// Recomputes the framing box once per frame: both players plus a point ahead of each.
	private static void Update()
	{
		if (frame == Time.frameCount)
		{
			return;
		}
		frame = Time.frameCount;
		valid = false;
		HeroController h1 = HeroController.UnsafeInstance;
		HeroController h2 = p2Exists() && !p2Parked() ? p2Hero() : null;
		if (!Plugin.Enabled.Value || h1 == null || h2 == null)
		{
			ahead1 = ahead2 = Vector2.zero;
			return;
		}
		float step = Plugin.Smoothing.Value * Time.deltaTime;
		ahead1 = Vector2.MoveTowards(ahead1, AheadTarget(h1), step);
		ahead2 = Vector2.MoveTowards(ahead2, AheadTarget(h2), step);
		Vector2 p1 = h1.transform.position;
		Vector2 p2 = h2.transform.position;
		float zoom = AllowedZoom;
		Axis(p1.x, p2.x, ahead1.x, ahead2.x, 2f * Mathf.Max(0f, BaseHalfWidth * zoom - marginX()), out min.x, out max.x);
		Axis(p1.y, p2.y, ahead1.y, ahead2.y, 2f * Mathf.Max(0f, BaseHalfHeight * zoom - marginY()), out min.y, out max.y);
		valid = true;
	}

	// One axis of the box. If the look-ahead points do not fit the widest view, shrink them toward the players.
	private static void Axis(float a, float b, float da, float db, float fit, out float lo, out float hi)
	{
		float r0 = Mathf.Min(a, b);
		float r1 = Mathf.Max(a, b);
		float x0 = Mathf.Min(r0, Mathf.Min(a + da, b + db));
		float x1 = Mathf.Max(r1, Mathf.Max(a + da, b + db));
		float real = r1 - r0;
		float ext = x1 - x0;
		if (ext > fit && ext > real)
		{
			float k = Mathf.Clamp01((fit - real) / (ext - real));
			x0 = r0 + k * (x0 - r0);
			x1 = r1 + k * (x1 - r1);
		}
		lo = x0;
		hi = x1;
	}

	// Replaces the two hero position reads in CoopCamera.Tick: P1 gets the box corner, P2 the opposite one,
	// so |P1 - P2| becomes the box size and the zoom covers the look-ahead too.
	public static Vector3 TickPosition(Transform t)
	{
		Vector3 pos = t.position;
		Update();
		if (!valid)
		{
			return pos;
		}
		HeroController h1 = HeroController.UnsafeInstance;
		if (h1 != null && (object)t == h1.transform)
		{
			return new Vector3(min.x, min.y, pos.z);
		}
		HeroController h2 = p2Hero();
		if (h2 != null && (object)t == h2.transform)
		{
			return new Vector3(max.x, max.y, pos.z);
		}
		return pos;
	}

	// Centres the camera on the box instead of the players' midpoint, with the same limit as the mod
	// (P1 never closer than the margin to the screen edge).
	public static Vector3 Focus(Vector3 original, Transform heroTransform)
	{
		Update();
		float w = midpointWeight();
		HeroController h2 = p2Hero();
		if (!valid || w <= 0f || h2 == null)
		{
			return original;
		}
		Vector3 p2 = h2.transform.position;
		if (original.x == p2.x && original.y == p2.y)
		{
			return original; // P1 down or returning from a hazard: the mod follows P2, leave it.
		}
		Vector3 p1 = heroTransform.position;
		float zoom = AllowedZoom;
		float limX = Mathf.Max(0f, BaseHalfWidth * zoom - marginX());
		float limY = Mathf.Max(0f, BaseHalfHeight * zoom - marginY());
		Vector2 c = (min + max) * 0.5f;
		p1.x += Mathf.Clamp(c.x - p1.x, 0f - limX, limX) * w;
		p1.y += Mathf.Clamp(c.y - p1.y, 0f - limY, limY) * w;
		return p1;
	}
}

[HarmonyPatch]
internal static class TickPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(Box.CoopCameraType, "Tick");

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo getPos = AccessTools.PropertyGetter(typeof(Transform), "position");
		MethodInfo mine = AccessTools.Method(typeof(Box), nameof(Box.TickPosition));
		int n = 0;
		foreach (CodeInstruction ins in code)
		{
			if (ins.Calls(getPos))
			{
				ins.opcode = OpCodes.Call;
				ins.operand = mine;
				n++;
			}
			yield return ins;
		}
		if (n != 2)
		{
			Plugin.Log.LogWarning($"CoopCamera.Tick: expected 2 hero position reads, patched {n}. The mod may have changed.");
		}
	}
}

[HarmonyPatch]
internal static class FocusPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(Box.CoopCameraType, "FocusPosition");

	private static void Postfix(Transform heroTransform, ref Vector3 __result)
	{
		__result = Box.Focus(__result, heroTransform);
	}
}
