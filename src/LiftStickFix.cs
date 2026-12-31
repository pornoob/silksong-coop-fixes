// Ascensores grandes que no llevan a P2 (p. ej. 'Platform Stick' de 'under_lift_large' en Ward_01).
//
// HeroPlatformStick con 'insideTracker' (TrackTriggerObjects) emparenta a la heroína al entrar en la zona; el mod
// solo maneja a P2 en los sticks por colisión, y además hace que los trackers ignoren a P2. P2 caía y aterrizaba sin parar.
// Aquí, cada cuadro, si P2 (en el suelo) está dentro de la zona del tracker, se mete el stick en el conjunto 'p2On' del
// mod y se llama a su propio Refresh: el código del mod emparenta a P2. Al salir, se quita. El log lo marca con "[Lift]".
//
// Jaulas pequeñas ('Hornet_cage_rect_lift_*', LiftControl con puertas): su 'Inside Trigger' es a la vez el
// TriggerEnterEvent que arranca el viaje (MoveToNextStop: puertas cerradas al instante) y el tracker del stick. Si P2
// viene un paso detrás, la puerta se le cierra en la cara. Al arrancar un viaje con P1 dentro, si P2 está cerca (|dx| ≤ 6,
// |dy| ≤ 2) y fuera, se la pone de pie dentro junto a P1 (CoopPlacement.MoveHero del mod); el bucle de arriba la emparenta.
//
// Si P2 entra primero, el mod deja pasar su cuerpo al disparador ("let through", SceneTriggerGuard) y el ascensor se iba
// sin P1, con la puerta cerrada; el "Event pull" no salta porque solo actúa cuando un FSM le quita el control a P1, y
// aquí nadie lo hace. Ahora, con P1 de pie y fuera, el cuerpo de P2 no cuenta para el disparador de puertas de una jaula
// (LiftControl.doorCloseTrigger): el ascensor espera a P1 y, cuando P1 entra, P2 ya está dentro y viaja.
// El ascensor grande del Understore (Under_01, 'Understore_lift', FSM 'Control'): su 'Hero Detector' actúa sobre "el
// héroe" (= P1: lo emparenta al ascensor y cierra), así que el cuerpo de P2 no lo dispara nunca mientras P1 esté de pie;
// cuando P1 queda emparentada al ascensor (subió), si P2 está cerca y fuera, se la pone dentro junto a P1.
// Con P1 caída (capullo), muerta o en reaparición, P2 usa los ascensores sola como antes.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

internal static class LiftStickFix
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<bool> CageTakesP2;
	internal static ConfigEntry<float> CageWait;

	private struct Entry
	{
		public HeroPlatformStick Stick;
		public Collider2D[] Colliders;
		public LiftControl Cage; // the stick's LiftControl when it has doors, else null
		public bool RideSeen;    // this ride (LiftControl moving with P1 inside) already handled
	}

	private const float CageReachX = 6f, CageReachY = 2f, CageBeside = 0.9f, CageMargin = 0.5f;

	private const float RebuildSeconds = 2f;

	private static bool looked, broken;
	private static AccessTools.FieldRef<HeroPlatformStick, TrackTriggerObjects> insideTracker;
	private static HashSet<HeroPlatformStick> p2On;
	private static Action<HeroPlatformStick> modRefresh;
	private static Func<bool> p2Parked, p2Down, p1Down;

	private static Entry[] sticks = new Entry[0];
	private static readonly HashSet<HeroPlatformStick> ours = new HashSet<HeroPlatformStick>();
	private static readonly List<HeroPlatformStick> scratch = new List<HeroPlatformStick>();
	private static int sceneHandle = -1;
	private static float nextRebuild;

	private static HeroController bodyHero;
	private static Collider2D body;
	private static HeroController p1BodyHero;
	private static Collider2D p1Body;

	private static bool cageLooked, cageBroken;
	private static AccessTools.FieldRef<LiftControl, Coroutine> liftMoving;
	private static AccessTools.FieldRef<LiftControl, Animator> doorLeft, doorRight;
	private static Action<HeroController, Vector3> moveHero;
	private static Func<HeroController, bool> fxVisible;
	private static Action<HeroController, Vector3, bool> fxPlay;
	private static AccessTools.FieldRef<LiftControl, TriggerEnterEvent> doorTrigger;
	private static AccessTools.FieldRef<LiftControl, SimpleButton> doorButton;

	// Door-lift triggers P2's body touched, by receiver instance id (reset per scene); classified once each.
	private enum GateKind : byte { None, Cage, Understore }

	private struct Gate
	{
		public GateKind Kind;
		public Collider2D[] Zone;
		public string Name;
	}

	private const string UnderstoreLift = "Understore_lift", UnderstoreScene = "Understore Lift Scene";
	private static readonly Dictionary<int, Gate> gates = new Dictionary<int, Gate>();
	private static int gatesScene = -1;
	private static int warnedGate; // receiver id already logged for this approach (reset by P2's exit)
	private static HeroController gateP1Hero;
	private static Collider2D gateP1Body;
	private static Transform p1LastParent;

	private static bool LookCage()
	{
		if (cageLooked)
		{
			return !cageBroken;
		}
		cageLooked = true;
		try
		{
			liftMoving = AccessTools.FieldRefAccess<LiftControl, Coroutine>("moveRoutine");
			doorLeft = AccessTools.FieldRefAccess<LiftControl, Animator>("doorLeft");
			doorRight = AccessTools.FieldRefAccess<LiftControl, Animator>("doorRight");
			doorTrigger = AccessTools.FieldRefAccess<LiftControl, TriggerEnterEvent>("doorCloseTrigger");
			doorButton = AccessTools.FieldRefAccess<LiftControl, SimpleButton>("doorCloseButton");
			Type placement = AccessTools.TypeByName("SilksongCoop.CoopPlacement") ?? throw new MissingMemberException("SilksongCoop.CoopPlacement");
			moveHero = AccessTools.MethodDelegate<Action<HeroController, Vector3>>(
				AccessTools.Method(placement, "MoveHero", new[] { typeof(HeroController), typeof(Vector3) })
				?? throw new MissingMethodException("CoopPlacement.MoveHero(HeroController, Vector3)"));
			// The teleport puff is cosmetic: without it the move still happens.
			Type fx = AccessTools.TypeByName("SilksongCoop.CoopTeleportFx");
			MethodInfo vis = fx != null ? AccessTools.Method(fx, "IsVisible", new[] { typeof(HeroController) }) : null;
			MethodInfo play = fx != null ? AccessTools.Method(fx, "Play", new[] { typeof(HeroController), typeof(Vector3), typeof(bool) }) : null;
			if (vis != null && play != null)
			{
				fxVisible = AccessTools.MethodDelegate<Func<HeroController, bool>>(vis);
				fxPlay = AccessTools.MethodDelegate<Action<HeroController, Vector3, bool>>(play);
			}
		}
		catch (Exception e)
		{
			cageBroken = true;
			Plugin.Log.LogWarning("[Lift] cage lift internals not found, cages won't take P2 along: " + e.Message);
		}
		return !cageBroken;
	}

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			insideTracker = AccessTools.FieldRefAccess<HeroPlatformStick, TrackTriggerObjects>("insideTracker");
			Type patches = AccessTools.TypeByName("SilksongCoop.Patches.HeroPlatformStickPatches")
				?? throw new MissingMemberException("SilksongCoop.Patches.HeroPlatformStickPatches");
			FieldInfo set = AccessTools.Field(patches, "p2On") ?? throw new MissingFieldException("HeroPlatformStickPatches.p2On");
			p2On = set.GetValue(null) as HashSet<HeroPlatformStick> ?? throw new MissingFieldException("HeroPlatformStickPatches.p2On is null or of another type");
			MethodInfo refresh = AccessTools.Method(patches, "Refresh", new[] { typeof(HeroPlatformStick) })
				?? throw new MissingMethodException("HeroPlatformStickPatches.Refresh(HeroPlatformStick)");
			modRefresh = AccessTools.MethodDelegate<Action<HeroPlatformStick>>(refresh);
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Lift] SilksongCoop internals not found (different mod version?), lifts won't carry P2: " + e.Message);
		}
		return !broken;
	}

	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind() || !Look())
		{
			return;
		}
		int handle = SceneManager.GetActiveScene().handle;
		if (handle != sceneHandle || Time.unscaledTime >= nextRebuild)
		{
			sceneHandle = handle;
			nextRebuild = Time.unscaledTime + RebuildSeconds;
			Rebuild();
		}

		WaitTick(handle);

		// Tracked every frame (one reference compare) so a boarding seen while P2 was away is never acted on late.
		Transform boardedLift = P1BoardedUnderstore();
		HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		if (p1Down())
		{
			// The mod lets the trackers see P2 itself then: leave the parenting to the game and the mod.
			DropAll(refresh: false);
			return;
		}
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2Parked() || p2Down() || p2.cState.dead || p2.cState.hazardDeath)
		{
			DropAll(refresh: p2 != null);
			return;
		}
		Vector2 point = P2Point(p2);
		bool cages = CageTakesP2 != null && CageTakesP2.Value && LookCage();
		if (cages && boardedLift != null)
		{
			UnderstoreRide(boardedLift, p2, point);
		}
		if (sticks.Length == 0)
		{
			return;
		}

		for (int i = 0; i < sticks.Length; i++)
		{
			HeroPlatformStick stick = sticks[i].Stick;
			if (stick == null)
			{
				continue; // destroyed: purged at the next rebuild
			}
			// With the wait on, the cage gave P2 her chance to walk in: no pulling her inside afterwards.
			if (cages && sticks[i].Cage != null && !(CageWait != null && CageWait.Value > 0f))
			{
				CageRide(ref sticks[i], p2, point);
			}
			bool mine = ours.Contains(stick);
			if (mine && !p2On.Contains(stick))
			{
				// The mod cleared its set (P2 leaving, parked...): forget ours so it can be added again.
				ours.Remove(stick);
				mine = false;
			}
			if (!stick.isActiveAndEnabled)
			{
				if (mine)
				{
					Leave(stick);
				}
				continue;
			}
			bool inside = false;
			Collider2D[] cols = sticks[i].Colliders;
			for (int j = 0; j < cols.Length; j++)
			{
				Collider2D c = cols[j];
				if (c != null && c.enabled && c.OverlapPoint(point))
				{
					inside = true;
					break;
				}
			}
			if (inside && !mine && p2.cState.onGround)
			{
				p2On.Add(stick);
				ours.Add(stick);
				modRefresh(stick);
				Plugin.Log.LogInfo($"[Lift] P2 now rides '{Name(stick)}' (stick active {stick.IsActive})");
			}
			else if (!inside && mine)
			{
				Leave(stick);
			}
		}
	}

	// ---- Cage lifts wait a moment for the other player ------------------------------------------------------------
	// In the game a door cage shuts and leaves the instant the hero steps in. With two players: whoever steps in first,
	// the cage holds for CageWait seconds; it leaves at once when the other one is in too, and when the time is up it
	// leaves with whoever is inside (P2 alone: without the lift's camera pan, which belongs to P1's ride). Stepping out
	// cancels. P1's boarding arrives as LiftControl.MoveToNextStop (prefix below); P2's is seen here, because her body is
	// kept away from the cage's trigger while P1 is outside (KeepP2Out).
	private static LiftControl waitCage;
	private static Collider2D[] waitZone;
	private static float waitUntil;
	private static bool waitBypass, waitNoCamera;
	private static readonly HashSet<LiftControl> p2InCage = new HashSet<LiftControl>();
	private static int waitScene = -1;
	private static float waitSeedUntil;
	private static HeroController waitP1Hero;
	private static Collider2D waitP1Body;

	internal static bool WaitBypass => waitBypass;
	internal static bool WaitNoCamera => waitNoCamera;

	// Both players up and about, option on: only then is there anyone to wait for.
	private static bool WaitUsable(out HeroController p1, out HeroController p2)
	{
		p1 = null;
		p2 = null;
		if (Enabled == null || !Enabled.Value || CageWait == null || CageWait.Value <= 0f || !Coop.Bind() || !Look() || !LookCage() || !Coop.P2Exists())
		{
			return false;
		}
		p1 = HeroController.UnsafeInstance;
		p2 = Coop.P2Hero();
		if (p1 == null || p2 == null || p1 == p2 || !p2.gameObject.activeInHierarchy || p1Down() || p2Parked() || p2Down())
		{
			return false;
		}
		return !p1.cState.dead && !p1.cState.hazardDeath && !p1.cState.hazardRespawning && !p2.cState.dead && !p2.cState.hazardDeath && !p2.cState.hazardRespawning;
	}

	private static Collider2D[] CageZone(LiftControl cage)
	{
		for (int i = 0; i < sticks.Length; i++)
		{
			if (sticks[i].Cage == cage && sticks[i].Colliders != null)
			{
				return sticks[i].Colliders;
			}
		}
		return null;
	}

	// From the prefix on LiftControl.MoveToNextStop: false = the cage holds, WaitTick sends it off later.
	internal static bool WaitAllows(LiftControl cage)
	{
		if (waitBypass || cage == null || !WaitUsable(out HeroController p1, out HeroController p2))
		{
			return true;
		}
		Collider2D[] zone = CageZone(cage);
		if (zone == null || liftMoving(cage) != null)
		{
			return true;
		}
		// By touch, not by body centre: the trigger fires on first contact, with the centre still outside.
		Vector2 p1Point = BodyPoint(p1, ref waitP1Hero, ref waitP1Body);
		bool p1In = Touches(zone, p1Point, waitP1Body);
		Vector2 p2Pt = P2Point(p2);
		bool p2In = Touches(zone, p2Pt, body);
		// Only cages that leave by themselves when stepped into hold for the other player. A lever or a call plate is a
		// deliberate order: it goes at once, as in the game (the 3 s hold gave no sign of life, and the next lever hit
		// stopped the trip and sent it back). P2 riding alone does not take the camera from P1.
		if (doorTrigger(cage) == null && doorButton(cage) == null)
		{
			if (waitCage == cage)
			{
				waitCage = null;
			}
			waitNoCamera = p2In && !p1In; // cleared by LiftWaitPatch.Finalizer
			if (p1In != p2In)
			{
				Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': ordered by hand with only {(p1In ? "P1" : "P2")} inside: leaving at once from y {cage.transform.position.y:F1}");
			}
			return true;
		}
		if (p1In == p2In)
		{
			if (waitCage == cage)
			{
				waitCage = null; // both in: off it goes
			}
			return true; // both in, or nobody (called by something else): as the game does it
		}
		if (waitCage != cage)
		{
			WaitStart(cage, zone, p1In ? "P1" : "P2");
		}
		return false;
	}

	// After every LiftControl.MoveToNextStop: the "no camera" mark of an order given by hand ends with it.
	internal static void OrderDone()
	{
		if (!waitBypass)
		{
			waitNoCamera = false;
		}
	}

	private static float nextPlateLog;

	// From the prefix on PressurePlateBase.OnCollisionEnter2D. A call plate comes back up once the lift is a few units
	// away; a player waiting on it is bounced, lands on it again and so calls the lift straight back, with the other
	// one inside (alone the hero is in the lift, so nobody is on the plate). true = this landing does not count: while
	// the lift travels with someone inside, its plates don't turn it round. Once it has arrived, stepping on calls it.
	internal static bool IgnorePlate(PressurePlateBase plate, Collision2D collision)
	{
		if (Enabled == null || !Enabled.Value || !(plate is TempPressurePlate) || collision == null || !collision.collider.CompareTag("Player")
			|| !Coop.Bind() || !Look() || !LookCage() || !Coop.P2Exists())
		{
			return false;
		}
		HeroController p1 = HeroController.UnsafeInstance, p2 = Coop.P2Hero();
		if (p1 == null || p2 == null || p1 == p2)
		{
			return false;
		}
		if (plateForced == null)
		{
			plateForced = AccessTools.FieldRefAccess<PressurePlateBase, float>("forceTouchedTime");
		}
		if (Time.fixedTime <= plateForced(plate))
		{
			return false; // the game's own bounce off a rising plate
		}
		for (int i = 0; i < sticks.Length; i++)
		{
			LiftControl cage = sticks[i].Cage;
			Collider2D[] zone = sticks[i].Colliders;
			if (cage == null || zone == null || liftMoving(cage) == null || !HasPlate(cage, plate))
			{
				continue;
			}
			Vector2 a = BodyPoint(p1, ref waitP1Hero, ref waitP1Body);
			bool p1In = !p1Down() && Touches(zone, a, waitP1Body);
			Vector2 b = P2Point(p2);
			bool p2In = p2.gameObject.activeInHierarchy && !p2Down() && !p2Parked() && Touches(zone, b, body);
			if (!p1In && !p2In)
			{
				return false; // empty lift: as in the game
			}
			if (Time.unscaledTime >= nextPlateLog)
			{
				nextPlateLog = Time.unscaledTime + 1f;
				Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': call plate '{plate.name}' touched at y {cage.transform.position.y:F1} while travelling with {(p1In && p2In ? "both" : p1In ? "P1" : "P2")} inside: not called back");
			}
			return true;
		}
		return false;
	}

	private static AccessTools.FieldRef<PressurePlateBase, float> plateForced;

	private static bool HasPlate(LiftControl cage, PressurePlateBase plate)
	{
		if (!(AccessTools.Field(typeof(LiftControl), "stops").GetValue(cage) is Array stops))
		{
			return false;
		}
		foreach (object stop in stops)
		{
			if (stop != null && AccessTools.Field(stop.GetType(), "CallPlates").GetValue(stop) is System.Collections.IList plates && plates.Contains(plate))
			{
				return true;
			}
		}
		return false;
	}

	private const float DoubleHitSeconds = 1.5f;
	private static LiftControl orderedCage;
	private static float orderedAt;

	// From the prefix on LiftControl.MoveToStop: when a resting lift was last sent off.
	internal static void NoteOrder(LiftControl cage)
	{
		if (cage != null && LookCage() && liftMoving(cage) == null)
		{
			orderedCage = cage;
			orderedAt = Time.time;
		}
	}

	// From the prefix on LiftControl.StopMoving. Each hit on a lift's lever stops it and sends it the other way: with
	// two players hitting it once each, the second hit cancelled the first. false = hit right after the lift was sent
	// off: it does not count (the MoveToNextStop that follows does nothing while the lift moves).
	internal static bool AllowStop(LiftControl cage)
	{
		if (cage == null || !LookCage() || liftMoving(cage) == null)
		{
			return true;
		}
		bool ignore = Enabled != null && Enabled.Value && orderedCage == cage && Time.time - orderedAt < DoubleHitSeconds
			&& doorTrigger(cage) == null && doorButton(cage) == null && Coop.Bind() && Coop.P2Exists();
		Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': lever hit while moving at y {cage.transform.position.y:F1}: " + (ignore ? "just sent off, ignored" : "stopped; the next order goes the other way"));
		return !ignore;
	}

	private static void WaitStart(LiftControl cage, Collider2D[] zone, string who)
	{
		waitCage = cage;
		waitZone = zone;
		waitUntil = Time.time + CageWait.Value;
		Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': {who} stepped in, waiting {CageWait.Value:F1}s for the other player");
	}

	private static void WaitGo(LiftControl cage, bool p1In, string why)
	{
		waitCage = null;
		Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': leaving ({why}; P1 {(p1In ? "inside" : "outside")}) from y {cage.transform.position.y:F1}");
		waitBypass = true;
		waitNoCamera = !p1In;
		try
		{
			cage.MoveToNextStop();
		}
		finally
		{
			waitBypass = false;
			waitNoCamera = false;
		}
	}

	private static void WaitTick(int scene)
	{
		if (scene != waitScene)
		{
			waitScene = scene;
			waitCage = null;
			p2InCage.Clear();
			waitSeedUntil = Time.time + 1f; // whoever starts the scene inside a cage did not just step in
		}
		bool usable = WaitUsable(out HeroController p1, out HeroController p2);
		if (waitCage != null)
		{
			LiftControl cage = waitCage;
			if (cage == null || !cage.isActiveAndEnabled || liftMoving(cage) != null)
			{
				waitCage = null; // gone, or something else moved it
			}
			else
			{
				HeroController h1 = HeroController.UnsafeInstance;
				bool p1In = false, p2In = false;
				if (h1 != null)
				{
					Vector2 pt = BodyPoint(h1, ref waitP1Hero, ref waitP1Body);
					p1In = Touches(waitZone, pt, waitP1Body);
				}
				if (usable)
				{
					Vector2 pt = P2Point(p2);
					p2In = Touches(waitZone, pt, body);
				}
				if (!usable)
				{
					// The other player is no longer there to wait for (down, parked, gone): what the game would have done.
					if (p1In)
					{
						WaitGo(cage, true, "nobody to wait for");
					}
					else
					{
						waitCage = null;
					}
				}
				else if (!p1In && !p2In)
				{
					waitCage = null;
					Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': wait cancelled, nobody inside");
				}
				else if (p1In && p2In)
				{
					WaitGo(cage, true, "both inside");
				}
				else if (Time.time >= waitUntil)
				{
					WaitGo(cage, p1In, "waited long enough");
				}
			}
		}
		if (!usable)
		{
			// Not a reason to forget who is standing where: when both are back, the first moments only take note,
			// so a P2 already inside a cage does not count as just stepping in.
			waitSeedUntil = Time.time + 0.5f;
			return;
		}
		// P2 stepping into a still cage with P1 outside: nothing in the game sees it (KeepP2Out), so it is seen here.
		Vector2 p2Point = P2Point(p2);
		bool seeding = Time.time < waitSeedUntil;
		for (int i = 0; i < sticks.Length; i++)
		{
			LiftControl cage = sticks[i].Cage;
			if (cage == null || sticks[i].Colliders == null || doorTrigger(cage) == null)
			{
				continue; // only cages that leave by themselves when stepped into
			}
			bool inNow = InZone(sticks[i].Colliders, p2Point);
			if (!inNow)
			{
				p2InCage.Remove(cage);
				continue;
			}
			if (!p2InCage.Add(cage) || seeding)
			{
				continue; // was in already (rode here, or the scene started so)
			}
			if (waitCage != null || !cage.isActiveAndEnabled || liftMoving(cage) != null || !p2.cState.onGround)
			{
				if (!p2.cState.onGround)
				{
					p2InCage.Remove(cage); // counted once she lands inside
				}
				continue;
			}
			if (InZone(sticks[i].Colliders, BodyPoint(p1, ref waitP1Hero, ref waitP1Body)))
			{
				continue; // P1 is in: her own boarding handles it
			}
			WaitStart(cage, sticks[i].Colliders, "P2");
		}
	}

	// Once per ride of a door cage: when it is moving (doors shut at once on boarding) with P1 inside the zone and P2
	// outside but close, P2 is set down inside next to P1; the loop in Tick parents her once she is grounded there.
	private static void CageRide(ref Entry e, HeroController p2, Vector2 p2Point)
	{
		LiftControl cage = e.Cage;
		if (liftMoving(cage) == null)
		{
			e.RideSeen = false;
			return;
		}
		if (e.RideSeen || !cage.isActiveAndEnabled)
		{
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		if (p1 == null || p1.cState.dead || p1.cState.hazardDeath || !InZone(e.Colliders, BodyPoint(p1, ref p1BodyHero, ref p1Body)))
		{
			return; // called from outside (plates), or P1 not in yet: decided once P1's body is in the zone
		}
		e.RideSeen = true;
		if (InZone(e.Colliders, p2Point))
		{
			return; // boarded together already
		}
		Vector3 p1Pos = p1.transform.position;
		Vector3 p2Pos = p2.transform.position;
		float dx = p2Pos.x - p1Pos.x, dy = p2Pos.y - p1Pos.y;
		float d = Mathf.Sqrt(dx * dx + dy * dy);
		if (Mathf.Abs(dx) > CageReachX || Mathf.Abs(dy) > CageReachY)
		{
			Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': P1 boarded, P2 {d:F1} away: too far, left to the mod");
			return;
		}
		Vector3 spot = CageSpot(e.Colliders, p1Pos, dx, p1.cState.facingRight, p2, p2Pos, p2Point);
		bool wasVisible = fxVisible != null && fxVisible(p2);
		if (p2.transform.parent != null)
		{
			p2.SetHeroParent(null); // off whatever platform held her; the cage's stick takes her once grounded inside
		}
		moveHero(p2, spot);
		fxPlay?.Invoke(p2, p2Pos, wasVisible);
		Plugin.Log.LogInfo($"[Lift] cage '{CageName(cage)}': P1 boarded, P2 {d:F1} away: brought inside (to {spot})");
	}

	// Beside P1 on P2's side (behind P1 if level), kept inside the zone and out of the terrain; else P1's own spot.
	private static Vector3 CageSpot(Collider2D[] cols, Vector3 p1Pos, float dx, bool p1FacingRight, HeroController p2, Vector3 p2Pos, Vector2 p2Point)
	{
		float minX = float.MaxValue, maxX = float.MinValue;
		for (int j = 0; j < cols.Length; j++)
		{
			Collider2D c = cols[j];
			if (c != null && c.enabled)
			{
				Bounds b = c.bounds;
				minX = Mathf.Min(minX, b.min.x);
				maxX = Mathf.Max(maxX, b.max.x);
			}
		}
		Vector3 fallback = new Vector3(p1Pos.x, p1Pos.y, p2Pos.z);
		if (minX > maxX)
		{
			return fallback;
		}
		float side = dx > 0.01f ? 1f : dx < -0.01f ? -1f : (p1FacingRight ? -1f : 1f);
		float x = Mathf.Clamp(p1Pos.x + side * CageBeside, minX + CageMargin, maxX - CageMargin);
		Vector3 spot = new Vector3(x, p1Pos.y, p2Pos.z);
		Vector2 centre = p2Point - (Vector2)p2Pos; // body centre relative to her pivot
		if (InZone(cols, (Vector2)spot + centre) && !SafeSpot.InSolid(p2, spot))
		{
			return spot;
		}
		return fallback;
	}

	// The Understore lift P1 has just been parented under (its 'Hero Detector' parents "the hero" when boarding), or null.
	// Names are only read when P1's parent changes.
	private static Transform P1BoardedUnderstore()
	{
		HeroController p1 = HeroController.UnsafeInstance;
		Transform parent = p1 != null ? p1.transform.parent : null;
		if (ReferenceEquals(parent, p1LastParent))
		{
			return null;
		}
		Transform before = p1LastParent;
		p1LastParent = parent;
		Transform lift = UnderstoreOf(parent);
		return lift != null && UnderstoreOf(before) != lift ? lift : null;
	}

	private static Transform UnderstoreOf(Transform t)
	{
		for (; t != null; t = t.parent)
		{
			if (t.name == UnderstoreLift)
			{
				return t;
			}
		}
		return null;
	}

	// P1 just boarded the Understore lift: if P2 is close and outside, she is set down inside next to P1 (the lift's
	// floor carries her down unparented, as it did when she rode it alone; the mod's cutscene follow covers the crash).
	private static void UnderstoreRide(Transform lift, HeroController p2, Vector2 p2Point)
	{
		HeroController p1 = HeroController.UnsafeInstance;
		if (p1 == null || p1.cState.dead || p1.cState.hazardDeath || p1.cState.hazardRespawning)
		{
			return;
		}
		Vector2 p1Point = BodyPoint(p1, ref p1BodyHero, ref p1Body);
		// The zone: the trigger under the lift P1 is standing in (preferably the one with a trigger proxy, the detector).
		Collider2D zone = null;
		Collider2D[] all = lift.GetComponentsInChildren<Collider2D>(false);
		for (int i = 0; i < all.Length; i++)
		{
			Collider2D c = all[i];
			if (c == null || !c.enabled || !c.isTrigger || c.transform.IsChildOf(p1.transform) || c.transform.IsChildOf(p2.transform))
			{
				continue;
			}
			if (!c.OverlapPoint(p1Point) && (p1Body == null || !c.Distance(p1Body).isOverlapped))
			{
				continue;
			}
			if (c.GetComponent<PlayMakerTriggerEnter2D>() != null || c.GetComponent<TriggerEnterEvent>() != null)
			{
				zone = c;
				break;
			}
			if (zone == null)
			{
				zone = c;
			}
		}
		Collider2D[] cols = zone != null ? new[] { zone } : new Collider2D[0];
		string name = lift.parent != null ? lift.name + " < " + lift.parent.name : lift.name;
		if (InZone(cols, p2Point))
		{
			Plugin.Log.LogInfo($"[Lift] '{name}': P1 boarded, P2 already inside");
			return;
		}
		Vector3 p1Pos = p1.transform.position;
		Vector3 p2Pos = p2.transform.position;
		float dx = p2Pos.x - p1Pos.x, dy = p2Pos.y - p1Pos.y;
		float d = Mathf.Sqrt(dx * dx + dy * dy);
		if (Mathf.Abs(dx) > CageReachX || Mathf.Abs(dy) > CageReachY)
		{
			Plugin.Log.LogInfo($"[Lift] '{name}': P1 boarded, P2 {d:F1} away: too far, left to the mod");
			return;
		}
		Vector3 spot = CageSpot(cols, p1Pos, dx, p1.cState.facingRight, p2, p2Pos, p2Point);
		bool wasVisible = fxVisible != null && fxVisible(p2);
		if (p2.transform.parent != null)
		{
			p2.SetHeroParent(null);
		}
		moveHero(p2, spot);
		fxPlay?.Invoke(p2, p2Pos, wasVisible);
		Plugin.Log.LogInfo($"[Lift] '{name}': P1 boarded, P2 {d:F1} away: brought inside (to {spot}; zone '{(zone != null ? zone.name : "none, P1's spot")}')");
	}

	// From the prefix on the mod's SceneTriggerGuard.ShouldIgnore: true = P2's body must not reach this trigger.
	// Door cages: while P1 is up and not in the trigger. The Understore lift (acts on "the hero" = P1): while P1 is up.
	internal static bool KeepP2Out(Component receiver, Collider2D other, string kind)
	{
		if (Enabled == null || !Enabled.Value || CageTakesP2 == null || !CageTakesP2.Value || receiver == null || other == null)
		{
			return false;
		}
		int layer = other.gameObject.layer;
		if (layer != 9 && layer != 20) // Player, Hero Box: what the mod's guard looks at
		{
			return false;
		}
		if (!Coop.Bind() || !Look() || !Coop.P2Exists())
		{
			return false;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || !other.transform.IsChildOf(p2.transform))
		{
			return false;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 == null || p1Down() || p1.cState.dead || p1.cState.hazardDeath || p1.cState.hazardRespawning || p2Parked())
		{
			return false;
		}
		Gate g = GateOf(receiver);
		if (g.Kind == GateKind.None)
		{
			return false;
		}
		Vector2 p1Point = BodyPoint(p1, ref gateP1Hero, ref gateP1Body);
		bool p1In = Touches(g.Zone, p1Point, gateP1Body);
		if (g.Kind == GateKind.Cage && p1In)
		{
			return false; // P1 is in: the lift goes with her anyway (CageRide)
		}
		int id = receiver.GetInstanceID();
		if (kind != null && kind.EndsWith("exit", StringComparison.Ordinal))
		{
			if (warnedGate == id)
			{
				warnedGate = 0;
			}
		}
		else if (!p1In && warnedGate != id)
		{
			warnedGate = id;
			Plugin.Log.LogInfo($"[Lift] '{g.Name}': P2 stepped in first, P1 outside: the lift waits for P1 (P2's body not counted)");
		}
		return true;
	}

	private static Gate GateOf(Component receiver)
	{
		int scene = SceneManager.GetActiveScene().handle;
		if (scene != gatesScene)
		{
			gatesScene = scene;
			gates.Clear();
			warnedGate = 0;
		}
		int id = receiver.GetInstanceID();
		if (gates.TryGetValue(id, out Gate g))
		{
			return g;
		}
		g = Classify(receiver);
		gates[id] = g;
		if (g.Kind != GateKind.None)
		{
			Plugin.Log.LogInfo($"[Lift] door-lift trigger '{Chain(receiver.transform)}' ({receiver.GetType().Name}, {g.Kind}): P2's body counts for it only while P1 is down");
		}
		else if (receiver.name == "Hero Detector" && receiver is PlayMakerTriggerEnter2D)
		{
			Plugin.Log.LogInfo($"[Lift] trigger '{Chain(receiver.transform)}' is not a door lift (logged once per scene)"); // diagnostic
		}
		return g;
	}

	private static Gate Classify(Component receiver)
	{
		if (receiver.GetComponentInParent<HeroController>(true) != null)
		{
			return default; // the heroes' own triggers (P1 rides as a child of the Understore lift)
		}
		if (receiver is TriggerEnterEvent tee && LookCage())
		{
			LiftControl lift = tee.GetComponentInParent<LiftControl>(true);
			if (lift == null || doorTrigger(lift) != tee)
			{
				lift = null;
				LiftControl[] lifts = UnityEngine.Object.FindObjectsByType<LiftControl>(FindObjectsInactive.Include, FindObjectsSortMode.None);
				for (int i = 0; i < lifts.Length; i++)
				{
					if (lifts[i] != null && doorTrigger(lifts[i]) == tee)
					{
						lift = lifts[i];
						break;
					}
				}
			}
			if (lift != null && (doorLeft(lift) != null || doorRight(lift) != null))
			{
				return new Gate { Kind = GateKind.Cage, Zone = ZoneOf(receiver), Name = "cage " + CageName(lift) };
			}
		}
		for (Transform t = receiver.transform; t != null; t = t.parent)
		{
			string n = t.name;
			if (n == UnderstoreLift || n == UnderstoreScene)
			{
				return new Gate { Kind = GateKind.Understore, Zone = ZoneOf(receiver), Name = Chain(receiver.transform) };
			}
		}
		return default;
	}

	private static Collider2D[] ZoneOf(Component receiver)
	{
		Collider2D[] cols = receiver.GetComponents<Collider2D>();
		return cols.Length > 0 ? cols : receiver.GetComponentsInChildren<Collider2D>(true);
	}

	private static bool Touches(Collider2D[] cols, Vector2 point, Collider2D body)
	{
		for (int j = 0; j < cols.Length; j++)
		{
			Collider2D c = cols[j];
			if (c != null && c.enabled && (c.OverlapPoint(point) || (body != null && c.Distance(body).isOverlapped)))
			{
				return true;
			}
		}
		return false;
	}

	private static string Chain(Transform t)
	{
		var sb = new System.Text.StringBuilder();
		for (; t != null; t = t.parent)
		{
			sb.Append(sb.Length > 0 ? " < " : "").Append(t.name);
		}
		return sb.ToString();
	}

	private static bool InZone(Collider2D[] cols, Vector2 point)
	{
		for (int j = 0; j < cols.Length; j++)
		{
			Collider2D c = cols[j];
			if (c != null && c.enabled && c.OverlapPoint(point))
			{
				return true;
			}
		}
		return false;
	}

	private static void Leave(HeroPlatformStick stick)
	{
		p2On.Remove(stick);
		ours.Remove(stick);
		modRefresh(stick);
		Plugin.Log.LogInfo($"[Lift] P2 left '{Name(stick)}'");
	}

	// Removes our marks from the mod's set; with refresh, the mod's Refresh deparents P2 if a lift still holds her.
	private static void DropAll(bool refresh)
	{
		if (ours.Count == 0)
		{
			return;
		}
		scratch.Clear();
		scratch.AddRange(ours);
		ours.Clear();
		for (int i = 0; i < scratch.Count; i++)
		{
			HeroPlatformStick stick = scratch[i];
			p2On.Remove(stick);
			if (refresh && stick != null)
			{
				modRefresh(stick);
			}
		}
		scratch.Clear();
	}

	// Every 2 s and on a scene change: the scene's tracker-based sticks, with their tracker's colliders.
	private static void Rebuild()
	{
		if (ours.Count > 0)
		{
			scratch.Clear();
			foreach (HeroPlatformStick s in ours)
			{
				if (s == null)
				{
					scratch.Add(s);
				}
			}
			for (int i = 0; i < scratch.Count; i++)
			{
				ours.Remove(scratch[i]);
				p2On.Remove(scratch[i]);
			}
			scratch.Clear();
		}
		HeroPlatformStick[] all = UnityEngine.Object.FindObjectsByType<HeroPlatformStick>(FindObjectsInactive.Include, FindObjectsSortMode.None);
		int n = 0;
		for (int i = 0; i < all.Length; i++)
		{
			if (all[i] != null && insideTracker(all[i]) != null)
			{
				n++;
			}
		}
		if (n == sticks.Length && Same(all))
		{
			return;
		}
		var next = new Entry[n];
		n = 0;
		for (int i = 0; i < all.Length; i++)
		{
			TrackTriggerObjects tracker = all[i] != null ? insideTracker(all[i]) : null;
			if (tracker != null)
			{
				next[n++] = new Entry { Stick = all[i], Colliders = tracker.GetComponents<Collider2D>(), Cage = DoorCage(all[i]) };
			}
		}
		sticks = next;
	}

	// True when the cached array already holds exactly these tracker-based sticks with live colliders.
	private static bool Same(HeroPlatformStick[] all)
	{
		int k = 0;
		for (int i = 0; i < all.Length; i++)
		{
			if (all[i] == null || insideTracker(all[i]) == null)
			{
				continue;
			}
			Entry e = sticks[k++];
			if (!ReferenceEquals(e.Stick, all[i]) || e.Stick == null)
			{
				return false;
			}
			for (int j = 0; j < e.Colliders.Length; j++)
			{
				if (e.Colliders[j] == null)
				{
					return false;
				}
			}
		}
		return true;
	}

	// The LiftControl that drives this stick, if it has doors (the small cages); null for open lifts or if not looked up.
	private static LiftControl DoorCage(HeroPlatformStick stick)
	{
		if (CageTakesP2 == null || !LookCage())
		{
			return null;
		}
		LiftControl lift = stick.GetComponentInParent<LiftControl>(true);
		return lift != null && (doorLeft(lift) != null || doorRight(lift) != null) ? lift : null;
	}

	private static Vector2 P2Point(HeroController hero) => BodyPoint(hero, ref bodyHero, ref body);

	private static Vector2 BodyPoint(HeroController hero, ref HeroController cachedHero, ref Collider2D cachedBody)
	{
		if (!ReferenceEquals(hero, cachedHero) || cachedBody == null)
		{
			cachedHero = hero;
			cachedBody = hero.GetComponent<Collider2D>();
		}
		return cachedBody != null ? (Vector2)cachedBody.bounds.center : (Vector2)hero.transform.position;
	}

	private static string CageName(LiftControl cage)
	{
		Transform parent = cage.transform.parent;
		return parent != null ? cage.name + " < " + parent.name : cage.name;
	}

	private static string Name(HeroPlatformStick stick)
	{
		Transform parent = stick.transform.parent;
		return parent != null ? stick.name + " < " + parent.name : stick.name;
	}
}

// P2's body kept out of door-lift triggers while P1 is up (see LiftStickFix.KeepP2Out). The mod routes every scene
// trigger (TriggerEnterEvent and PlayMaker proxies; enter, exit, stay) through ShouldIgnore; true = the game never sees it.
[HarmonyPatch]
internal static class LiftGateP2Patch
{
	private static bool failedOnce;

	private static MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.Patches.SceneTriggerGuard"), "ShouldIgnore");
	}

	private static bool Prefix(Component receiver, Collider2D other, string kind, ref bool __result)
	{
		try
		{
			if (!LiftStickFix.KeepP2Out(receiver, other, kind))
			{
				return true;
			}
		}
		catch (Exception e)
		{
			if (!failedOnce)
			{
				failedOnce = true;
				Plugin.Log.LogWarning("[Lift] door-lift gate failed, P2's body goes through as before: " + e);
			}
			return true;
		}
		__result = true;
		return false;
	}
}

// Cage lifts hold a moment for the other player (see LiftStickFix.WaitAllows / WaitTick).
[HarmonyPatch(typeof(LiftControl), nameof(LiftControl.MoveToNextStop))]
internal static class LiftWaitPatch
{
	private static bool failedOnce;

	private static bool Prefix(LiftControl __instance)
	{
		try
		{
			return LiftStickFix.WaitAllows(__instance);
		}
		catch (Exception e)
		{
			if (!failedOnce)
			{
				failedOnce = true;
				Plugin.Log.LogWarning("[Lift] cage wait failed, cages leave at once as in the game: " + e);
			}
			return true;
		}
	}

	private static void Finalizer()
	{
		LiftStickFix.OrderDone();
	}
}

[HarmonyPatch(typeof(PressurePlateBase), "OnCollisionEnter2D")]
internal static class LiftPlatePatch
{
	private static bool failedOnce;

	private static bool Prefix(PressurePlateBase __instance, Collision2D collision)
	{
		try
		{
			return !LiftStickFix.IgnorePlate(__instance, collision);
		}
		catch (Exception e)
		{
			if (!failedOnce)
			{
				failedOnce = true;
				Plugin.Log.LogWarning("[Lift] call plate check failed, plates work as in the game: " + e);
			}
			return true;
		}
	}
}

[HarmonyPatch(typeof(LiftControl), nameof(LiftControl.StopMoving))]
internal static class LiftStopPatch
{
	private static bool Prefix(LiftControl __instance)
	{
		try
		{
			return LiftStickFix.AllowStop(__instance);
		}
		catch (Exception)
		{
			return true;
		}
	}
}

// The cage leaving with P2 alone must not pan the camera away with it: that pan is for the ride P1 is on.
[HarmonyPatch(typeof(LiftControl), nameof(LiftControl.MoveToStop), typeof(int), typeof(bool))]
internal static class LiftWaitCameraPatch
{
	private static void Prefix(LiftControl __instance, int stopIndex, ref bool isControllingCamera)
	{
		LiftStickFix.NoteOrder(__instance);
		Plugin.Log.LogInfo($"[Lift] '{__instance.name}': ordered to stop {stopIndex} from y {__instance.transform.position.y:F1}");
		if (LiftStickFix.WaitNoCamera)
		{
			isControllingCamera = false;
		}
	}
}
