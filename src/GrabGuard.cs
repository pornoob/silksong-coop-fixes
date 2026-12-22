// Una heroína retenida por algo que ya no la suelta.
//
// Aqueduct_01: un 'Swamp Ductsucker' (FSM de escena 'Control') le quitó el control a P1 (RelinquishControl,
// StopAnimationControl, AffectedByGravity(false)) y la escondió; P2 lo mató con la aguja a mitad del agarre. A solas
// la presa no puede atacar y el enemigo siempre termina y la suelta; en co-op murió antes y P1 quedó para siempre sin
// control, sin gravedad, quieta e invisible. Aqueduct_07: el agarre de un 'Swamp Barnacle' se redirigió a P2 (la que
// tocó) pero la FSM del enemigo siguió escondiendo a P1 (usa HeroController.instance). Aqueduct_05: al recoger una
// herramienta el "cutscene follow" del mod empezó y las dos quedaron 70 s quietas sin control.
//
// Aquí (Fixes.ReleaseWhenHolderDies), para cada heroína en pie (mismas guardas que OutOfRoom; P2 además no en el
// banco del mod, ni agarrada por una ventana de agarre del mod, ni entrando por una puerta, ni interactuando en lugar
// de P1, ni en el cutscene follow):
//  - Se recuerda quién le quitó el control (una FSM de escena viva, no de las heroínas). Si esa FSM es de un enemigo
//    y el enemigo murió o se desactivó (y su FSM no cambia de estado durante 1 s), desapareció, o su agarre resultó
//    ser de la otra heroína: se la suelta (control, animación, gravedad y cuerpo visible; desenganchada si colgaba
//    del enemigo). Si no es de un enemigo, solo cuenta que su objeto se destruya, y además 5 s sin moverse.
//  - Red lenta sin dueño conocido: en el aire, sin gravedad, quieta 20 s; o en el suelo, quieta 60 s sin que NINGUNA
//    de las dos haya tenido control, sin diálogo, mensaje de objeto esperando botón, banco, interacción, inventario
//    ni mapa; en ambos casos sin que la FSM que la retiene cambie de estado.
//  - Con control pero invisible 2 s (no por el viaje en la Bestia Campana): se la vuelve a mostrar.
//  - Si su control está bloqueado (HeroLockStates.ControlLocked) no se toca nada más; se avisa una vez.
// Además, para Fixes.CocoonAtFootingWhenHeld, se anota cuándo estuvo cada una sin control por última vez (al morir
// un golpe le devuelve el control justo antes de Die, así que hay que mirar un poco atrás). Log: [Grab guard].
using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class GrabGuard
{
	internal static ConfigEntry<bool> Enabled;

	internal static bool On => Enabled != null && Enabled.Value;

	private const float GoneSeconds = 1f;
	private const float SceneHolderGoneSeconds = 5f;
	private const float HiddenSeconds = 2f;
	private const float HungAirSeconds = 20f;
	private const float HungGroundSeconds = 60f;
	private const float StillDistance = 0.05f;

	private sealed class Hold
	{
		public Fsm Fsm;
		public GameObject Go; // a destroyed object reads as null
		public bool HadGo;
		public string Name, FsmName, State;
		public HealthManager Hm;
		public bool Enemy;
		public int Scene;
		public float GoneFor;
		public string GoneState; // the holder FSM's state while the "dead / switched off" second is counted
		public bool Split; // the holder's grab turned out to be the other hero's
	}

	private sealed class Watch
	{
		public HeroController Hero;
		public Rigidbody2D Rb;
		public MeshRenderer Mr;
		public Hold Hold;
		public float LastRelinquished = -100f;
		public float HungFor, HiddenFor;
		public Vector3 Anchor;
		public string HolderState;
		public bool Locked; // a release found her control locked: wait until she has it again
	}

	private static readonly Watch w1 = new Watch(), w2 = new Watch();

	// The co-op mod's own reasons to hold P2 (all verified in the decomp as static properties/methods).
	private static bool modLooked, modOk;
	private static Func<Fsm, bool> grabWindowHolds;
	private static Func<bool> p2OnBench, holdingP2, inGateWalk, interactActive;
	private static Func<DialogueBox> dialogueInstance;
	private static AccessTools.FieldRef<DialogueBox, bool> dialogueRunning;
	private static bool dialogueLooked;

	private static bool BindMod()
	{
		if (modLooked)
		{
			return modOk;
		}
		modLooked = true;
		try
		{
			Type grab = AccessTools.TypeByName("SilksongCoop.CoopGrab");
			grabWindowHolds = AccessTools.MethodDelegate<Func<Fsm, bool>>(AccessTools.Method(grab, "Holds", new[] { typeof(Fsm) }));
			holdingP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(grab, "HoldingP2"));
			p2OnBench = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopBench"), "P2OnBench"));
			inGateWalk = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner"), "InGateWalk"));
			interactActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopInteract"), "Active"));
			modOk = true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab guard] SilksongCoop internals not found, grab guard off: " + e.Message);
		}
		return modOk;
	}

	// The mod holds P2 on purpose (its bench sit, an enemy grab window on P2, a gate walk-in, P2 interacting in P1's
	// place, the cutscene follow, a slide or a glob): why, or null.
	private static string ModHoldsP2(HeroController p2)
	{
		if (p2OnBench()) return "on a bench";
		if (holdingP2()) return "held by an enemy grab window";
		if (inGateWalk()) return "walking in through a gate";
		if (interactActive()) return "interacting in P1's place";
		if (OutOfRoom.CutsceneFollow()) return "cutscene follow";
		return P2Held.Reason(p2);
	}

	private static Watch For(HeroController h, out bool isP2)
	{
		isP2 = false;
		if (h == null || !Coop.Bind())
		{
			return null;
		}
		if (h == Coop.P1Hero())
		{
			return w1;
		}
		if (Coop.P2Exists() && h == Coop.P2Hero())
		{
			isP2 = true;
			return w2;
		}
		return null;
	}

	private static void Refresh(Watch w, HeroController h)
	{
		if (ReferenceEquals(w.Hero, h) && w.Rb != null)
		{
			return;
		}
		w.Hero = h;
		w.Rb = h != null ? h.GetComponent<Rigidbody2D>() : null;
		w.Mr = h != null ? h.GetComponent<MeshRenderer>() : null;
		w.Hold = null;
		w.HungFor = 0f;
		w.HiddenFor = 0f;
		w.Locked = false;
	}

	// Postfix of RelinquishControl / RelinquishControlNotVelocity: remember a live scene FSM that took her control.
	internal static void OnRelinquish(HeroController h)
	{
		try
		{
			if (!On || h == null || !h.controlReqlinquished || h.cState.dead)
			{
				return;
			}
			Fsm f = FsmExecutionStack.ExecutingFsm;
			if (f == null)
			{
				return; // code, not an FSM (the co-op mod, the game's own C#): not ours to judge
			}
			Watch w = For(h, out bool isP2);
			if (w == null)
			{
				return;
			}
			GameObject go = null;
			for (Fsm x = f; x != null && go == null; x = x.Host)
			{
				go = x.GameObject;
			}
			HeroController p1 = Coop.P1Hero();
			HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
			if (go != null && ((p1 != null && go.transform.IsChildOf(p1.transform)) || (p2 != null && go.transform.IsChildOf(p2.transform))))
			{
				return; // a hero's own FSM (wound, grab, map...): keeps an earlier scene holder, if any
			}
			HealthManager hm = go != null ? go.GetComponentInParent<HealthManager>() : null;
			if ((go != null && !go.activeInHierarchy) || (hm != null && (hm.GetIsDead() || !hm.gameObject.activeInHierarchy)))
			{
				return; // already dead or switched off (a boss's death or phase-change scene): not a grab to watch
			}
			Refresh(w, h);
			w.Hold = new Hold
			{
				Fsm = f,
				Go = go,
				HadGo = go != null,
				Name = go != null ? go.name : "?",
				FsmName = f.Name,
				State = FsmExecutionStack.ExecutingStateName,
				Hm = hm,
				Enemy = hm != null,
				Scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle,
			};
			w.HolderState = f.ActiveStateName;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab guard] recording the holder failed: " + e.Message);
		}
	}

	internal static void OnRegain(HeroController h)
	{
		if (h == null || h.controlReqlinquished)
		{
			return;
		}
		Watch w = ReferenceEquals(h, w1.Hero) ? w1 : ReferenceEquals(h, w2.Hero) ? w2 : null;
		if (w != null)
		{
			w.Hold = null;
			w.HungFor = 0f;
			w.Locked = false;
		}
	}

	// ---- Bug 2 support: was this hero held (no control) up to a moment ago? ----

	// Seconds since the hero last had her control taken (0 if she has none now); large if never or unknown.
	internal static float SinceRelinquished(HeroController h)
	{
		if (h == null)
		{
			return 999f;
		}
		if (h.controlReqlinquished)
		{
			return 0f;
		}
		Watch w = ReferenceEquals(h, w1.Hero) ? w1 : ReferenceEquals(h, w2.Hero) ? w2 : null;
		return w != null ? Time.unscaledTime - w.LastRelinquished : 999f;
	}

	// ---- Per frame ----

	private static bool InControl(HeroController h, bool isP2)
	{
		return h != null && h.gameObject.activeInHierarchy && !h.controlReqlinquished && h.acceptingInput && !OutOfRoom.DownOrParked(isP2);
	}

	internal static void Tick()
	{
		bool guard = On;
		bool cocoon = HeldCocoon.On;
		if ((!guard && !cocoon) || !Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		Refresh(w1, p1);
		Refresh(w2, p2);
		float now = Time.unscaledTime;
		if (p1 != null && p1.controlReqlinquished)
		{
			w1.LastRelinquished = now;
		}
		if (p2 != null && p2.controlReqlinquished)
		{
			w2.LastRelinquished = now;
		}
		if (!guard || !OutOfRoom.Bind() || !BindMod())
		{
			return;
		}
		GameManager gm = GameManager.instance;
		if (gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition || gm.isPaused || Time.timeScale <= Mathf.Epsilon)
		{
			return; // counts paused, not reset
		}
		int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
		float dt = Time.unscaledDeltaTime;
		bool someoneInControl = InControl(p1, false) || InControl(p2, true);
		Check(w1, p1, false, gm, scene, dt, someoneInControl);
		Check(w2, p2, true, gm, scene, dt, someoneInControl);
	}

	private static void Check(Watch w, HeroController h, bool isP2, GameManager gm, int scene, float dt, bool someoneInControl)
	{
		if (h == null)
		{
			return;
		}
		string who = isP2 ? "P2" : "P1";
		// Hanging under a dead or switched-off enemy, she is switched off with it and the checks below never see her.
		if (!h.gameObject.activeInHierarchy && h.gameObject.activeSelf && h.transform.parent != null && !OutOfRoom.DownOrParked(isP2)
			&& !h.cState.dead && !h.cState.hazardDeath && !h.cState.hazardRespawning && !h.cState.transitioning)
		{
			string from = DeadParent(w, h);
			if (from != null)
			{
				Unparent(h);
				Plugin.Log.LogInfo($"[Grab guard] {who} hung under '{from}', which is dead or switched off: unparented");
			}
		}
		if (!OutOfRoom.Movable(h, isP2))
		{
			// Dead, respawning, in a transition, down or parked: whatever held her is over.
			w.Hold = null;
			w.HungFor = 0f;
			w.HiddenFor = 0f;
			w.Locked = false;
			return;
		}
		// P2 held by the co-op mod on purpose. (P1 starts the cutscene follow herself just by losing control, so for
		// P1 it is no reason to wait.)
		if (isP2 && ModHoldsP2(h) != null)
		{
			w.HungFor = 0f;
			w.HiddenFor = 0f;
			if (w.Hold != null)
			{
				w.Hold.GoneFor = 0f;
			}
			return;
		}

		// Visible again: in control but hidden (a grab's hide that hit the hero who wasn't grabbed).
		if (!h.controlReqlinquished && h.acceptingInput)
		{
			w.Hold = null;
			w.HungFor = 0f;
			w.Locked = false;
			if (w.Mr != null && !w.Mr.enabled && !BellRider.Hides(w.Mr))
			{
				w.HiddenFor += dt;
				if (w.HiddenFor >= HiddenSeconds)
				{
					w.Mr.enabled = true;
					w.HiddenFor = 0f;
					Plugin.Log.LogInfo($"[Grab guard] {who} was hidden for {HiddenSeconds:0}s while in control: shown again");
				}
			}
			else
			{
				w.HiddenFor = 0f;
			}
			return;
		}
		w.HiddenFor = 0f;
		if (!h.controlReqlinquished)
		{
			w.HungFor = 0f;
			w.Locked = false;
			return; // input ignored but control not taken (recoil, a dash): not a hold
		}
		if (w.Locked)
		{
			return; // a release already found her control locked; logged once
		}

		// The recorded holder.
		Hold hold = w.Hold;
		if (hold != null && hold.Scene != scene)
		{
			w.Hold = hold = null;
		}
		bool moved = Vector2.Distance(h.transform.position, w.Anchor) >= StillDistance;
		if (moved)
		{
			w.Anchor = h.transform.position;
		}
		if (hold != null)
		{
			string gone = Gone(hold, h, isP2, out bool needsQuiet);
			if (gone != null && needsQuiet && hold.Fsm != null && !hold.Fsm.Finished)
			{
				// Dead or switched off, but its FSM may still be scripting (a death or phase-change scene): count
				// only while its state stays the same.
				string st = hold.Fsm.ActiveStateName;
				if (st != hold.GoneState)
				{
					hold.GoneState = st;
					hold.GoneFor = 0f;
				}
			}
			if (gone != null && (hold.Enemy || !moved))
			{
				hold.GoneFor += dt;
				if (hold.GoneFor >= (hold.Enemy ? GoneSeconds : SceneHolderGoneSeconds))
				{
					bool ok = Release(w, h, out string r);
					Plugin.Log.LogInfo($"[Grab guard] {who} was held by '{hold.Name}' (FSM '{hold.FsmName}', state '{hold.State}'), which {gone}: "
						+ (ok ? $"released ({r})" : $"not released, her control is locked (HeroLockStates.ControlLocked) ({r})"));
					w.Hold = null;
					w.HungFor = 0f;
					w.Locked = !ok;
					return;
				}
			}
			else
			{
				hold.GoneFor = 0f;
				hold.GoneState = null;
			}
		}

		// Slow net: no known holder that let go, but nothing has happened for a long time.
		if (moved || h.acceptingInput)
		{
			w.HungFor = 0f;
			return;
		}
		if (hold != null && hold.Fsm != null)
		{
			string st = hold.Fsm.ActiveStateName;
			if (st != w.HolderState)
			{
				w.HolderState = st;
				w.HungFor = 0f; // the holder is still doing things
				return;
			}
		}
		bool air = !h.cState.onGround && w.Rb != null && w.Rb.gravityScale <= Mathf.Epsilon;
		if (!air && someoneInControl)
		{
			w.HungFor = 0f; // on the ground: only when neither hero has had any control the whole time
			return;
		}
		w.HungFor += dt;
		float limit = air ? HungAirSeconds : HungGroundSeconds;
		if (w.HungFor < limit)
		{
			return;
		}
		string busy = LegitHold(h, gm);
		if (busy != null)
		{
			w.HungFor = limit * 0.5f; // look again in a while, not every frame
			return;
		}
		bool released = Release(w, h, out string res);
		Plugin.Log.LogInfo($"[Grab guard] {who} hung in place for {limit:0}s with no control ({(air ? "in the air, no gravity" : "on the ground, neither hero in control")}"
			+ $"{(hold != null ? $", last taken by '{hold.Name}' (FSM '{hold.FsmName}', state '{hold.State}')" : "")}{(OutOfRoom.CutsceneFollow() ? ", during the mod's cutscene follow" : "")}): "
			+ (released ? $"released ({res})" : $"not released, her control is locked (HeroLockStates.ControlLocked) ({res})"));
		w.Hold = null;
		w.HungFor = 0f;
		w.Locked = !released;
	}

	private static bool DeadOrOff(HealthManager hm) => hm != null && (hm.GetIsDead() || !hm.gameObject.activeInHierarchy);

	// The name of what she hangs under if that is her (dead or switched-off) holder or a dead or switched-off enemy.
	private static string DeadParent(Watch w, HeroController h)
	{
		Transform parent = h.transform.parent;
		if (parent == null)
		{
			return null;
		}
		Hold hold = w.Hold;
		if (hold != null && hold.Go != null && parent.IsChildOf(hold.Go.transform) && (!hold.Go.activeInHierarchy || DeadOrOff(hold.Hm)))
		{
			return hold.Go.name;
		}
		HealthManager hm = parent.GetComponentInParent<HealthManager>(true);
		return DeadOrOff(hm) ? hm.name : null;
	}

	// As the mod's CoopGrab.Finish does it.
	private static void Unparent(HeroController h)
	{
		Coop.RunAs(h, () => h.SetHeroParent(null));
		HeroController.MoveIfNotInDontDestroyOnLoad(h.gameObject);
	}

	// Why the holder no longer holds her, or null if it still may. needsQuiet: only if its FSM stays still.
	private static string Gone(Hold hold, HeroController h, bool isP2, out bool needsQuiet)
	{
		needsQuiet = false;
		if (hold.HadGo && hold.Go == null)
		{
			return "disappeared";
		}
		if (!hold.Enemy)
		{
			return null; // a scene object (lever, trigger, pickup) switching itself off may have handed her on
		}
		needsQuiet = true;
		if (hold.Hm == null)
		{
			return "died (its HealthManager is gone)";
		}
		if (hold.Hm.GetIsDead())
		{
			return "died";
		}
		if (hold.Go != null && !hold.Go.activeInHierarchy)
		{
			return "was switched off";
		}
		needsQuiet = false;
		if (!hold.Split)
		{
			bool p2Window = grabWindowHolds(hold.Fsm);
			MultiHitSequence.Seq seq = MultiHitSequence.Find(hold.Go);
			if (seq != null && seq.Owner != null && !ReferenceEquals(seq.Owner, h) && !(isP2 && p2Window))
			{
				hold.Split = true;
			}
			else if (!isP2 && p2Window)
			{
				hold.Split = true; // its FSM runs in P2 context: the grab is P2's
			}
		}
		return hold.Split ? "grabbed the other hero instead" : null;
	}

	// A reason this long hold is meant to be, or null.
	private static string LegitHold(HeroController h, GameManager gm)
	{
		if (!gm.IsGameplayScene() || gm.IsMemoryScene())
		{
			return "memory or non-gameplay scene";
		}
		Transform parent = h.transform.parent;
		if (parent != null && parent.GetComponentInParent<HealthManager>() == null)
		{
			return "carried by '" + parent.name + "'"; // lifts, the Bell Beast
		}
		InteractableBase blocking = InteractManager.BlockingInteractable;
		if (blocking != null && blocking.isActiveAndEnabled)
		{
			return "interacting with '" + blocking.name + "'"; // benches, NPCs, shrines, lore tablets (not a pickup already gone)
		}
		if (interactActive())
		{
			return "P2 interacting in P1's place";
		}
		PlayerData pd = PlayerData.instance;
		if (pd != null && (pd.atBench || pd.isInventoryOpen))
		{
			return "bench or inventory";
		}
		if (CollectableItemPickup.IsPickupPaused)
		{
			return "an item/skill message waits for a button"; // UIMsgProxy.SetIsInMsg, until the skip button
		}
		if (DialogueOpen())
		{
			return "dialogue";
		}
		PlayMakerFSM map = MapFix.MapFsm(h);
		if (map != null)
		{
			string s = map.ActiveStateName;
			if (!(string.IsNullOrEmpty(s) || s == "Inactive" || s == "Pause" || s == "Init" || s == "Reset Timer" || s == "No Inv"))
			{
				return "quick map";
			}
		}
		return null;
	}

	private static bool DialogueOpen()
	{
		if (!dialogueLooked)
		{
			dialogueLooked = true;
			try
			{
				FieldInfo inst = AccessTools.Field(typeof(DialogueBox), "_instance");
				dialogueInstance = () => (DialogueBox)inst.GetValue(null);
				dialogueRunning = AccessTools.FieldRefAccess<DialogueBox, bool>("isDialogueRunning");
			}
			catch (Exception e)
			{
				Plugin.Log.LogWarning("[Grab guard] DialogueBox fields not found, dialogue not checked: " + e.Message);
			}
		}
		if (dialogueInstance == null || dialogueRunning == null)
		{
			return false;
		}
		DialogueBox box = dialogueInstance();
		return box != null && dialogueRunning(box);
	}

	private static string State(Watch w, HeroController h)
	{
		return $"relinquished {h.controlReqlinquished}, input {h.acceptingInput}, gravity {(w.Rb != null ? w.Rb.gravityScale : -1f):0.##}, visible {(w.Mr != null && w.Mr.enabled)}";
	}

	// What the manual unstick does (SlideFix.Release), plus the body shown again and unhooked from a dead holder.
	// False (and nothing else touched) if RegainControl was refused: her control is locked (HeroLockStates.ControlLocked).
	private static bool Release(Watch w, HeroController h, out string text)
	{
		string before = State(w, h);
		InteractableBase blocking = InteractManager.BlockingInteractable;
		bool ok = false;
		try
		{
			if (h.transform.parent != null && DeadParent(w, h) != null)
			{
				Unparent(h);
			}
			Coop.RunAs(h, () => h.RegainControl());
			ok = !h.controlReqlinquished;
			if (ok)
			{
				Coop.RunAs(h, () =>
				{
					h.StartAnimationControl();
					h.AffectedByGravity(true);
				});
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab guard] release threw: " + e.Message);
		}
		finally
		{
			// RegainControl clears it for everyone; it may be the other hero's bench or NPC. A stale one (its object
			// gone or switched off, e.g. a pickup that was collected mid-interaction) stays cleared.
			if (blocking != null && blocking.isActiveAndEnabled)
			{
				InteractManager.BlockingInteractable = blocking;
			}
		}
		if (ok && w.Mr != null && !w.Mr.enabled)
		{
			w.Mr.enabled = true;
		}
		text = before + " -> " + State(w, h);
		return ok;
	}
}

[HarmonyPatch]
internal static class GrabGuardRelinquishPatch
{
	private static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(HeroController), nameof(HeroController.RelinquishControl), Type.EmptyTypes);
		yield return AccessTools.Method(typeof(HeroController), nameof(HeroController.RelinquishControlNotVelocity), Type.EmptyTypes);
	}

	private static void Postfix(HeroController __instance) => GrabGuard.OnRelinquish(__instance);
}

[HarmonyPatch(typeof(HeroController), nameof(HeroController.RegainControl), new[] { typeof(bool) })]
internal static class GrabGuardRegainPatch
{
	private static void Postfix(HeroController __instance) => GrabGuard.OnRegain(__instance);
}

// Fixes.CocoonAtFootingWhenHeld: a hero who dies held in the air by an enemy (carried up by a ceiling barnacle)
// gets her cocoon at her last safe footing in the room, not on whatever ledge lies under the spot she died.
internal static class HeldCocoon
{
	internal static ConfigEntry<bool> Enabled;

	internal static bool On => Enabled != null && Enabled.Value;

	// A lethal hit calls RegainControl just before Die, so "held" is: no control now or within this many seconds.
	private const float HeldWindow = 1f;

	private static bool p1Held, p2Held;
	private static Vector3 p1At, p2At;

	// Feet clear of the terrain: nothing solid within 0.5 units below the body (the mod's ground mask).
	private static bool Airborne(HeroController h)
	{
		Collider2D body = h.GetComponent<Collider2D>();
		Vector2 from = body != null && body.enabled ? new Vector2(body.bounds.center.x, body.bounds.min.y + 0.05f) : (Vector2)h.transform.position;
		return !h.cState.onGround && Physics2D.Raycast(from, Vector2.down, 0.55f, 8448).collider == null;
	}

	// Called at a hero's death, before the co-op mod sets her down.
	internal static void Note(HeroController h, bool isP2)
	{
		bool held = false;
		try
		{
			held = On && h != null && GrabGuard.SinceRelinquished(h) <= HeldWindow && Airborne(h);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Hazard fix] held check failed: " + e.Message);
		}
		if (isP2)
		{
			p2Held = held;
			p2At = h != null ? h.transform.position : Vector3.zero;
		}
		else
		{
			p1Held = held;
			p1At = h != null ? h.transform.position : Vector3.zero;
		}
	}

	// At cocoon placement: true with her last safe footing if she died held and one is remembered in this room.
	internal static bool Take(bool isP2, out Vector3 footing, out Vector3 diedAt)
	{
		footing = Vector3.zero;
		bool held = isP2 ? p2Held : p1Held;
		diedAt = isP2 ? p2At : p1At;
		if (isP2)
		{
			p2Held = false;
		}
		else
		{
			p1Held = false;
		}
		if (!held || !On)
		{
			return false;
		}
		HeroController h = Coop.Bind() ? (isP2 ? Coop.P2Hero() : Coop.P1Hero()) : null;
		if (h == null || !SafeSpot.LastFooting(h, isP2 ? 1 : 0, out footing))
		{
			Plugin.Log.LogInfo($"[Hazard fix] {(isP2 ? "P2" : "P1")} died held in the air at {diedAt}, but no safe footing of hers is remembered in this room: the mod's cocoon spot stays");
			return false;
		}
		footing.z = diedAt.z;
		return true;
	}
}

[HarmonyPatch]
internal static class HeldCocoonP2DiedPatch
{
	private static Func<bool> p2Down;

	private static MethodBase TargetMethod()
	{
		Type t = AccessTools.TypeByName("SilksongCoop.CoopHealth");
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, "P2Down"));
		return AccessTools.Method(t, "OnP2Died", new[] { typeof(HeroController), typeof(string) });
	}

	private static void Prefix(HeroController p2)
	{
		if (!p2Down())
		{
			HeldCocoon.Note(p2, true);
		}
	}
}

[HarmonyPatch]
internal static class HeldCocoonP1DownPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "GoDown", new[] { typeof(HeroController), typeof(string) });

	private static void Prefix(HeroController p1) => HeldCocoon.Note(p1, false);
}
