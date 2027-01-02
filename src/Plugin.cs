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

[BepInPlugin("silksongcoop.camera.lookahead", "Silksong Coop Fixes", "0.4.4")]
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
		useGUILayout = false;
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
		DialogueSharePatch.Enabled = Config.Bind("Controllers", "P2PassesAnyDialogue", true, "P2's pad can also pass the text (and choose Yes/No) of talks that start on their own or that P1 started, not only of those P2 started with Up. Off: as in the mod, only P1 passes those.");
		PadClaimPatch.LockP1Pad = Config.Bind("Controllers", "LockP1Pad", false, "Once both players are playing on their own pads, P1 only listens to P1's pad (and the keyboard). A pad that wakes up or connects later can't move P1; a button on it gives it to P2 once P2's own pad has been silent for ClaimAfterIdleSeconds. To change which pad is P1's, reorder the controllers in Steam Input. If another pad moves P1 for over a minute while P1's own stays silent (Steam Input moved the controller), that one becomes P1's.");
		P1HazardReturnPatch.Always = Config.Bind("Hazards", "HazardReturnAlwaysSafeSpot", false, "false: after a hazard P1 comes back next to P2 when that spot is solid ground, and at the room's safe respawn point when it is quicksand or another hazard. true: always at the room's safe respawn point (can leave the players far apart).");
		Rescue.Enabled = Config.Bind("Camera", "OffscreenRescue", true, "If P2 stays off-screen for a few seconds, for any reason, bring P2 next to P1.");
		Rescue.Seconds = Config.Bind("Camera", "OffscreenRescueSeconds", 4f, new ConfigDescription("Seconds P2 may stay off-screen before being brought to P1.", new AcceptableValueRange<float>(1f, 30f)));
		Rescue.Init();
		CameraFocus.AutoP1Enabled = Config.Bind("Camera", "StayOnP1WhileP2IsOut", true, "While P2 is held by a sand worm, dying to a hazard or coming back from it, the camera follows P1 alone instead of stretching the shared view towards P2.");
		DeliveryComfort.Enabled = Config.Bind("Comfort", "DeliveriesDontBreak", false, "Courier deliveries (Bellhart) take no damage from hits or from their timer, so they can be walked at any pace. Off by default: it makes those quests easier than intended.");
		P2HitStopFix.Enabled = Config.Bind("Camera", "NoHitStopWhenP2Falls", true, "When P2 falls into a hazard (sand, spikes, acid) the co-op mod pauses the whole game for about 0.4 s, like the hit-stop of the lone hero. For P1 it is a hitch in the middle of whatever she is doing. On: that pause is skipped; P2's fall keeps its sound, effect and respawn. Off: as the mod does it.");
		CocoonBuildFix.Enabled = Config.Bind("Fixes", "CocoonWithoutPrefabCopy", true, "When a player goes down the co-op mod copies the game's big cocoon prefab, strips it, finds it unusable and draws its own cocoon instead; that wasted copy is a jolt every time a cocoon appears. On: the drawn cocoon (the one shown anyway) is built directly. Off: as the mod does it.");
		P2FreezeFix.Enabled = Config.Bind("Camera", "NoFreezeForP2", true, "Something that happens to P2 (a sand worm grabbing her, a hazard) can't freeze the camera while P1 is up: the camera keeps following P1 (and the shared view, lock zones included). Off: the game freezes it as for P1, until the rescue unfreezes it.");
		OutOfRoom.Enabled = Config.Bind("Fixes", "OutOfRoomRescue", true, "A player who stays outside the room's bounds for 1.5 s (fell under the floor) or 3 s buried under quicksand (below the sand, where the game no longer counts her as in it) goes back to the last safe footing in the room (or next to the other player on firm ground, or the room's hazard respawn), with control and gravity back; never during a transition, cutscene, death, respawn, while down or parked. While P1 is outside the room P2 is not teleported to her (no teleport loop), and a remembered safe footing is never outside the room or under sand.");
		GrabGuard.Enabled = Config.Bind("Fixes", "ReleaseWhenHolderDies", true, "A player whose control an enemy took (a grab, a suck-in) is let go when that enemy dies, disappears or its grab went to the other player (after 1 s), with control, gravity and her body shown again; also a player who stays without control and motionless for 20 s in the air, or 60 s on the ground while neither player has control (never at a bench, NPC, dialogue, item message, inventory, map, lift or memory, nor while the mod itself holds P2), and a player hidden for 2 s while she has control. Off: such a player stays stuck until the manual unstick.");
		HeldCocoon.Enabled = Config.Bind("Fixes", "CocoonAtFootingWhenHeld", true, "A player who dies held in the air by an enemy (carried up by a ceiling barnacle) gets her cocoon at the last safe footing she stood on in the room, not on whatever lies under the spot she died. Off: the mod's spot (the floor under her, possibly a ledge out of reach).");
		CameraFocusButton = Config.Bind("Camera", "FocusButton", true, "A player clicks both sticks together (L3+R3) and the camera follows only her (normal zoom, no leash); click again, or the other player clicks hers, to change it.");
		TowerZoom.Enabled = Config.Bind("Camera", "TowerZoom", true, "In a narrow tall room (a tower about one screen wide) the shared camera may zoom out by the room's height, kept centred on its width (a little of what lies beside the tower shows). Off: the mod's cap by the narrower side (no zoom in towers).");
		TowerZoom.MaxTower = Config.Bind("Camera", "TowerMaxZoom", 1.8f, new ConfigDescription("Zoom cap in narrow tall rooms when TowerZoom is on (the mod's MaxZoom still applies).", new AcceptableValueRange<float>(1f, 2.4f)));
		HudSpool.OrbFollowsP2 = Config.Bind("HUD", "BindOrbFollowsP2Silk", true, "P2's binding circle shows P2's silk (white when P2 can bind). Off: it copies P1's circle live, as before 0.2.0.");
		HitFixPatch.Enabled = Config.Bind("Combat", "FixWrongPlayerHits", true, "An enemy hit that reaches a player who isn't touching the attack, while the other player is, goes to the other player.");
		EnemyHoldFix.Enabled = Config.Bind("Fixes", "EnemyGrabIsNoCutscene", true, "An enemy grabbing P1 (rosary thieves...) no longer counts as a scripted scene: P2 is not dragged next to P1, and if the grab kills P1 she goes into the cocoon instead of both players dying.");
		P1DownHazardFix.MemoryCocoon = Config.Bind("Fixes", "CocoonInMemoryRooms", true, "P1 dying in a memory room (some boss fights) with P2 still up goes into the cocoon, as P2 already does there. Off: both players die, as in the mod.");
		DoorP1Down.Enabled = Config.Bind("Fixes", "DoorsWhileP1Down", true, "With P1 down, P2 can go through doors entered by pressing Up (P1 goes along hidden, as through the walk-through exits), e.g. to reach a bench and bring P1 back.");
		GrabOwner.Enabled = Config.Bind("Fixes", "GrabBelongsToToucher", true, "A grab (Swamp Barnacle...) belongs from start to end to the player who touched it: the enemy acts on her, reads her buttons for the struggle, and the off-screen rescue waits.");
		WoundStartFix.Enabled = Config.Bind("Combat", "WoundGoesToToucher", true, "A multi-hit wound or grab started by an enemy goes to the player who touches its hitbox, not to the enemy's current target.");
		WormContextPatch.CopyEnabled = Config.Bind("Combat", "WormDamagerForP2", true, "Sand worms: P2 gets her own copy of the scene's worm grab (it runs in P2's context), so each player is grabbed by her own and both can be grabbed at once. Needs WoundGoesToToucher. Off: one grab for both players, by turns (whoever touches a worm while it is free).");
		SilkToHitter.Enabled = Config.Bind("Combat", "SilkGoesToHitter", true, "Silk from a world object (thread spool, silkcatcher plant, breakable) goes to the player whose attack hit it, not always to P1.");
		GlobFix.Enabled = Config.Bind("Combat", "TrapGoesToToucher", true, "A trapping glob (the slab flies' spit) traps only the player who touched it, where she is: P1 is not pulled to P2, and the other player keeps her control and is not moved.");
		MemoryLog = Config.Bind("Debug", "MemoryLog", false, "Diagnosis: logs memory figures ([Mem]) every minute and after each room change, and managed allocations per plugin callback ([Alloc], [Alloc startup]), to hunt a leak. The object census after a room change can cause a short hitch. Off: nothing is patched or measured.");
		DarkDiag.On = Config.Bind("Debug", "DarkLog", false, "Diagnosis: log what dark covers hide the area around P2.");
		VignetteFix.LogOn = Config.Bind("Debug", "VignetteLog", false, "Diagnosis: dump P1's darkness vignette FSM once and log who switches it into its hazard-death state. The entry hook is applied at game start (turning it on needs a restart). The fix itself is Fixes.VignetteFix.");
		HeroTrace.Enabled = Config.Bind("Debug", "HeroPhysicsTrace", false, "Diagnosis: trace what changes each player's body, collider, gravity and control ([Trace]): rare changes (body type, collider, layer overrides, teleports), suspicious callers (the other player's FSM, a menu or map open, the wrong player context) and who opens/closes the quick map, inventory or pause menu are logged live (at most 10 lines a minute besides the menu events); the rest goes to a ring of 80 events dumped when a player is rescued out of the room, from under the sand or out of the terrain. The hooks are applied at game start (turning it on needs a restart).");
		P2HitStopFix.LogOn = Config.Bind("Debug", "HitchLog", false, "Diagnosis: while P2 is being taken by a hazard, log every game pause asked for ([Hit-stop]), frames longer than 60 ms and a slowed time scale; and how long each cocoon takes to build ([Cocoon]). The cocoon timing hook is applied at game start (turning it on needs a restart).");
		MapDiag.On = Config.Bind("Debug", "MapLog", false, "Diagnosis: log why a player can't open the quick map or the inventory ([Map diag]) and the quick map controller's state changes ([Map fix]). The [Map diag] hooks are applied at game start (needs a restart).");
		InverseMaskFix.On = Config.Bind("Fixes", "InverseMaskFix", true, "With one player inside a masked area and the other outside, hide the area's inverse mask so the player outside can see her part of the room.");
		VignetteFix.On = Config.Bind("Fixes", "VignetteFix", true, "Unstick P1's darkness vignette when its controller stays in its hazard-death state (the screen stayed mostly black outside dark zones).");
		LiftStickFix.Enabled = Config.Bind("Fixes", "LiftCarriesP2", true, "Big lifts (platforms that carry whoever stands in a zone above them) carry P2 too: P2 standing in the zone is parented to the lift by the mod's own platform code. Off: P2 falls and lands over and over while the lift moves.");
		LiftStickFix.CageWait = Config.Bind("Fixes", "CageLiftWaitSeconds", 3f, "Small cage lifts wait this many seconds for the other player after one steps in: they leave at once when both are inside, and with whoever is inside when the time is up. Stepping out cancels. 0 = as in the game (leave the instant P1 steps in; P2 alone never moves them). Needs LiftCarriesP2.");
		LiftStickFix.CageTakesP2 = Config.Bind("Fixes", "CageLiftTakesP2", true, "Small cage lifts (they shut their doors as soon as P1 steps in): if P2 is right behind (within 6 units across, 2 up/down) she is set down inside next to P1 and rides along. Needs LiftCarriesP2. Off: the door closes on P2 and the mod brings her later.");
		GateLockout.Enabled = Config.Bind("Fixes", "GateLockout", true, "Gates shut by a trigger zone (boss pits): P2's body does not shut them while P1 is up (P1 is pulled in instead), and P2 is brought to P1 if a gate closes between them.");
		FrostFix.Enabled = Config.Bind("Fixes", "FrostPerPlayer", true, "In the cold peaks each player is warmed only by the heat lamps she stands in. Off: P2 shares P1's warmth (P2 freezes in a lamp while P1 is away, and is warm anywhere while P1 is in one).");
		HeroActionCache.Enabled = Config.Bind("Fixes", "HeroActionsFollowThePlayer", true, "The game's 'HeroControllerMethods' FSM action remembers for good the first hero it acted on. Pooled objects (the slab flies' spit) then took the control of the player they trapped last time instead of the one they just hit: both players stuck together, one left without control. On: in a hero's own FSMs and in trapping globs the action acts on the player it belongs to each time its state starts; elsewhere a mismatch is only reported ([Hero action] in the log).");
		FishingFix.Enabled = Config.Bind("Fixes", "P2CanFish", true, "P2's Linecaster lure talks to P2: nibbles and bites reach P2's rod instead of going to P1 (P2 never got a bite).");
		FishingDiag.Enabled = Config.Bind("Diagnostics", "FishingLog", false, "Log what each player's Linecaster does while fishing ([Fishing] lines). Changes nothing in the game.");
		UpdraftFix.Enabled = Config.Bind("Fixes", "P1UpdraftStateEnds", true, "P1 stops being treated as inside an updraft (gliding/floating) once her body is out of every updraft of the room. The count got stuck when she died to a hazard inside one and came back next to P2. Also lifts P1 when she is in an updraft whose single lift call went to P2 (clam shells).");
		BenchSilkFix.Enabled = Config.Bind("Fixes", "P2BenchSilkWithEva", true, "Once Eva is bound to Hornet (Sylphsong), P2 resting at a bench gets her silk back little by little under the same glow as P1, until she gets up or is full. Before Eva is bound nothing changes. Off: P2 only gets the small regeneration every bench gives.");
		BoatSeatFix.Enabled = Config.Bind("Fixes", "P2SeatFollowsBench", true, "P2 sitting on a bench that moves (the raft, up and down with the tide) moves with it. Off: she stays where the bench was when she sat down.");
		BellBeastRangeP2Patch.Enabled = Config.Bind("Fixes", "BellBeastSeesP2", true, "The Bell Beast (fast travel) notices P2 standing next to it, not only P1. Off: with P1 away from the beast, P2's 'Travel' press does nothing.");
		BellRideP2.Enabled = Config.Bind("Fixes", "BellRideShowsP2", true, "In co-op P2 rides the Bell Beast too: she is drawn on the travel video, seated behind P1. Off or alone: the game's own ride.");
		BellRideP2.Melody = Config.Bind("Fixes", "BellRideMelody", true, "With BellRideShowsP2: P2 softly plays the Needolin tune for the beast during the ride.");
		CogStay.Enabled = Config.Bind("Fixes", "CogHitsP2Inside", true, "Spinning cog blades only look at the moment a hero enters them. When the game misses that moment for P2 she can stand inside the blade unhurt. On: if P2's hit box stays inside a cog with no touch from the game, the game's own touch is run again ([Cog stay] in the log).");
		InkFix.Enabled = Config.Bind("Fixes", "InkEndsForBoth", true, "The ink status (Sea of Sorrow) runs on one timer that only remembers the last hero inked: when both get inked, the first one stays black and dripping for good. On: the timer ends the ink on every inked hero, and a hero left black with no ink timer running is cleared ([Ink] in the log).");
		P2OwnTint.Enabled = Config.Bind("Fixes", "P2KeepsColourOnOwnSprites", true, "Hornet sprites drawn from P2's own objects (e.g. while fishing with the Linecaster) get P2's colours too. Off: only P2's main body is recoloured.");
		StandInTint.Enabled = Config.Bind("Fixes", "P2KeepsColour", true, "When a scene sequence hides a hero's body and draws its own Hornet in her place (the crest shrines' 'Crest Get Hornet' that stabs and binds the crest), that Hornet gets the colours the hidden hero has at that moment: P2's blue when P2 pressed the shrine and the mod swapped the two players. Off: that Hornet is always red.");
		P2DeathTint.Enabled = Config.Bind("Fixes", "P2DeathEffectTint", true, "When P2 dies on spikes, acid, lava and other hazards, the game's death effect (a separate Hornet drawing) gets P2's colours too, and P1's colours back when the pooled effect is used for P1. Off: the effect shows P1's red for P2.");
		SlideFix.Enabled = Config.Bind("Fixes", "SlideOnePlayer", true, "Snow slides, safety guard: a slide carries one hero and is never handed to the other mid-slide; the slides themselves serve P1 (while P1 is up they ignore P2's body, unless SlideP2Own gives P2 her own), the mod's cutscene follow doesn't pull P2 to P1 while P1 slides, and the mod's stuck watchdog doesn't free P2 while she slides. Off: game and mod behaviour (P2 reaching P1's slide could leave both players stuck without control); SlideP2Own is then off too.");
		SlideFix.P2Own = Config.Bind("Fixes", "SlideP2Own", true, "Snow slides: P2 slides on her own, with her pad steering and jumping off, also on the same slide as P1 at the same time (each slide gets an invisible copy that serves only P2, in P2's context). Interrupts from one player don't end the other's slide, and the game's slide checks (wall jump, mantle, float) answer per player. Needs SlideOnePlayer. Off: P2 walks over slides while P1 is up.");
		MapCompassP2.P1Colour = Config.Bind("HUD", "MapMarkerP1", MapCompassP2.P1Default, "P1's marker on the map in co-op (RRGGBBAA, multiplied over the game's white marker; FFFFFFFF = as in the game). Needs CompassPerPlayer.");
		MapCompassP2.P2Colour = Config.Bind("HUD", "MapMarkerP2", MapCompassP2.P2Default, "P2's marker on the map (RRGGBBAA, multiplied over the game's white marker). Needs CompassPerPlayer.");
		MapCompassP2.Enabled = Config.Bind("Fixes", "CompassPerPlayer", true, "The map marks the player who wears the Compass: P1 as in the game, each in a soft tone of her colour (the game's marker moves onto P2 when only she wears it; with both wearing it each gets her own). Needs the mod's P2OwnBuild. Off: only P1's compass counts and the marker is always on P1.");
		ToolModeP2.Enabled = Config.Bind("Fixes", "OwnToolModeForP2", true, "Tools with modes (the electric tool transformed with X in the inventory, and the like) keep a separate mode for P2, saved with P2's build for each save slot; needs the mod's P2OwnBuild and applies at game start (needs a restart). Off: one mode shared by both players, as in the game.");
		TestBot.Mode = Config.Bind("Debug", "TestBot", BotMode.Off, "Debug only. A simple bot plays P2 through a fake pad: Follow walks after P1 and attacks nearby enemies; StayOnEnemy walks onto the nearest enemy and stands there without attacking. P2's real pad is ignored while this is on.");
		TestBot.ToggleKey = Config.Bind("Debug", "TestBotKey", KeyCode.None, "Key that switches the test bot between Off and Follow (None = no key). It writes SilksongCoopFixes.testbot.txt, so the choice survives a restart.");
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
		ToolModeP2.Install(harmony);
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
		Run("Bell ride P2", BellRideP2.LateTick);
		Run("Inverse mask", InverseMaskFix.LateTick);
		Run("Stand-in tint", StandInTint.LateTick);
		Run("P2 own tint", P2OwnTint.LateTick);
		Run("Hero trace", HeroTrace.LateTick);
	}

	// Only the test bot's toast; returns at once when there is none (no Run: no delegate per GUI event).
	private void OnGUI()
	{
		try
		{
			TestBot.OnGUI();
		}
		catch (System.Exception e)
		{
			if (Time.unscaledTime >= nextGuiLog)
			{
				nextGuiLog = Time.unscaledTime + 10f;
				Log.LogWarning("[Test bot] OnGUI failed: " + e);
			}
		}
	}

	private static float nextGuiLog;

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
		Run("Gate lockout", GateLockout.Tick);
		Run("Out of room", OutOfRoom.Tick);
		Run("Grab guard", GrabGuard.Tick);
		Run("Hit", HitFixPatch.TickFree);
		Run("Wound fix", WoundUnstick.Tick);
		Run("Wound start fix", WoundStartFix.Tick);
		Run("Grab owner", GrabOwner.Tick);
		Run("Worm copies", WormContextPatch.Tick);
		Run("Hit-stop", P2HitStopFix.Tick);
		Run("Cog unfreeze", CogUnfreeze.Tick);
		Run("Cog stay", CogStay.Tick);
		Run("Ink", InkFix.Tick);
		Run("Blackout", BlackoutFix.Tick);
		Run("Vignette fix", VignetteFix.Tick);
		Run("Dark diag", DarkDiag.Tick);
		Run("Bell ride", BellRider.Tick);
		Run("Float fix", FloatFix.Tick);
		Run("Updraft fix", UpdraftFix.Tick);
		Run("Bench silk", BenchSilkFix.Tick);
		Run("Fishing fix", FishingFix.Tick);
		Run("Fishing diag", FishingDiag.Tick);
		Run("Inventory fix", P2MapShortcutPatch.Tick);
		Run("Map fix", MapFix.Tick);
		Run("Spa fix", SpaFix.Tick);
		Run("Lift stick fix", LiftStickFix.Tick);
		Run("P2 smooth", P2Smooth.Tick);
		Run("Mem diag", MemDiag.Tick);
		Run("Alloc diag", AllocDiag.Tick);
		Run("GC guard", SilksongCoopCamera.GcGuard.Tick);
		Run("Test bot", TestBot.Tick);
		Run("Unstick", SlideFix.Tick);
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
