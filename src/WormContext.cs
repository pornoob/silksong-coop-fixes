// Los gusanos de la arena (Sands of Karak, Coral_*).
//
// Cómo funciona en el juego (bundle de la escena Coral_02 + asm.cs, 2026-12-19):
//  - Los gusanos que salen son RangeAttacker / RangeAttackGroup (C#, sin FSM). Salen cuando un objeto contado por su
//    TrackTriggerObjects ('Active Region' del grupo, 'Appear Trigger' del suelto) queda a 3.7 u de su origen.
//    El mod (RegionPatches) hace que esos trackers ignoren a P2: los gusanos solo salían junto a P1.
//  - Cuando un collider de héroe (capa 20, P1 o P2) toca el customDamageTrigger de un gusano fuera, el juego lanza el
//    evento global de EventRegister (CENTIPEDE DAMAGE). Lo recibe UNA sola FSM por escena: 'Sand Centipede Hero
//    Damager' / 'Control', estados Init -> Idle -(CENTIPEDE DAMAGE)-> Hit -(MULTIHIT END)-> Hazard Hit -(FINISHED)-> Idle.
//    Hit actúa sobre "el héroe": TakeQuickDamage, WOUND START a su FSM de herida, SetIsKinematic2d, SetVelocity2d y un
//    Translate CADA FRAME hacia el sinkTarget (lo arrastra bajo la arena, atravesando el suelo). Hazard Hit hace
//    DamageHeroDirectly (SINK) -> muerte por peligro y reaparición. La FSM no lee "In Sand" ni sabe quién tocó.
//  - "In Sand" lo pone SandRegion en la primera PlayMakerFSM del collider que entra (por héroe), y lo quita al salir de
//    CUALQUIER región (con regiones solapadas queda falso aunque siga en arena).
//
// Lo que fallaba (antes del 2026-12-19): se decidía P1/P2 por "en la arena" o "más cerca del gusano", pero el "gusano" es
// ese único 'Hero Damager' de la escena (a 120-140 u de las dos): el golpe que tocaba P1 se lo llevaba P2 y viceversa;
// y la decisión se repetía cada frame tras 2 s, así que en medio de Hit el Translate pasaba a la otra heroína (la
// arrastraba a través del suelo) y la primera quedaba kinematic, sin gravedad, bajo la arena (Coral_11 / Coral_02).
//
// Ahora (con Combat.WoundGoesToToucher):
//  - Al empezar una secuencia (la FSM sale de Init/Idle) el objetivo es quien tocó el gusano (el disparo del evento);
//    sin toque visto, la única en la arena; si no, se queda el objetivo de antes. Nunca se cambia a mitad de secuencia.
//  - Si el objetivo P2 desaparece o queda aparcada a mitad de secuencia, o la secuencia dura más de 10 s, la FSM vuelve
//    a Idle limpia (y en el segundo caso a la atrapada se le devuelven cuerpo, gravedad y control).
//  - Los trackers de los gusanos cuentan también a P2: salen junto a la que esté en la arena.
//  - HitFix no redirige el SINK del gusano: va a la que agarró (ver WormContextPatch.SinkTarget).
//  - Toque retenido (2026-12-20): el toque es un evento de ENTRADA al customDamageTrigger. Si una entra mientras la FSM
//    está ocupada con la otra, se guarda un pendiente; al volver la FSM a reposo (+0,3 s), si sigue dentro del trigger
//    (y viva, en pie, < 8 s), se vuelve a llamar al OnCustomDamageTriggerEntered del juego: la agarra a ella.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class WormContextPatch
{
	internal static bool On => WoundStartFix.Enabled == null || WoundStartFix.Enabled.Value;

	private const float TouchWindow = 0.5f, MaxSequence = 10f;

	private static Action enterP2, exitP2;
	private static Func<bool> p2Exists, p1Down, p2Parked, p2Down;
	private static Func<HeroController> p2Hero, p1Of;

	private sealed class Worm
	{
		public Fsm Fsm;
		public Transform Root;
		public bool OnP2;
		public bool Busy;
		public string State = "";
		public float BusySince;
		public bool HeldLogged;
		public bool Reset;
		public string ResetWhy;
	}

	private static readonly Dictionary<Fsm, Worm> worms = new Dictionary<Fsm, Worm>();
	private static readonly HashSet<Fsm> notWorms = new HashSet<Fsm>();
	private static bool statesLogged;
	private static string scene;

	// The hero whose collider is touching a worm's damage trigger right now (set around the game's handler, which fires
	// the event synchronously), and the last one seen (in case the FSM switches state a frame later).
	private static HeroController touching, lastToucher;
	private static float touchedAt = -100f;

	internal static string DiagCounts() => $"worms {worms.Count}, notWorms {notWorms.Count}";

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
		enterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
		exitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
		p1Of = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
		p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
		// The caches hold every FSM seen; empty them whenever a scene goes away (or they keep every room alive).
		BindPending();
		UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= ClearCaches;
		UnityEngine.SceneManagement.SceneManager.sceneUnloaded += ClearCaches;
		foreach (string m in new[] { "OnEnter", "OnUpdate", "OnFixedUpdate", "OnLateUpdate", "OnExit" })
		{
			yield return AccessTools.Method(typeof(FsmState), m);
		}
	}

	private static void ClearCaches(UnityEngine.SceneManagement.Scene _)
	{
		foreach (Fsm f in new List<Fsm>(worms.Keys))
		{
			if (f == null || f.Owner == null) worms.Remove(f);
		}
		notWorms.Clear();
		pendP1.Clear();
		pendP2.Clear();
	}

	private static bool IsIdle(string state) => state == "Init" || state == "Idle";

	private static Worm WormOf(Fsm fsm)
	{
		if (fsm == null || notWorms.Contains(fsm))
		{
			return null;
		}
		if (worms.TryGetValue(fsm, out Worm w))
		{
			return w;
		}
		GameObject go = fsm.GameObject;
		Transform root = null;
		for (Transform x = go != null ? go.transform : null; x != null; x = x.parent)
		{
			if (x.name.Contains("Sand Centipede"))
			{
				root = x;
			}
		}
		if (root == null)
		{
			notWorms.Add(fsm);
			return null;
		}
		w = new Worm { Fsm = fsm, Root = root };
		worms[fsm] = w;
		Plugin.Log.LogInfo($"[Worm] FSM '{go.name}/{fsm.Name}' belongs to worm '{root.name}'; its grab goes to the player who touched a worm");
		if (!statesLogged)
		{
			statesLogged = true;
			var names = new List<string>();
			foreach (FsmState s in fsm.States)
			{
				names.Add(s.Name);
			}
			Plugin.Log.LogInfo($"[Worm] FSM states: {string.Join(", ", names)} (idle: Init, Idle; the target only changes there)");
		}
		return w;
	}

	private static string Who(bool onP2) => onP2 ? "P2" : "P1";

	private static bool P2Usable()
	{
		HeroController p2 = p2Hero();
		return p2 != null && p2.gameObject.activeInHierarchy && !p2Parked();
	}

	private static HeroController RecentToucher()
	{
		if (touching != null)
		{
			return touching;
		}
		return lastToucher != null && Time.unscaledTime - touchedAt <= TouchWindow ? lastToucher : null;
	}

	// A new grab sequence: choose its target once.
	private static void StartSequence(Worm w, string state)
	{
		HeroController p1 = p1Of();
		HeroController p2 = p2Hero();
		HeroController t = RecentToucher();
		bool want;
		string why;
		if (t != null && (t == p1 || t == p2))
		{
			want = t == p2;
			why = Who(want) + " touched the worm";
		}
		else if (p1 == null || p1Down())
		{
			want = true;
			why = "P1 down";
		}
		else
		{
			bool s1 = HitFixPatch.InSand(p1), s2 = p2 != null && HitFixPatch.InSand(p2);
			if (s1 != s2)
			{
				want = s2;
				why = $"no toucher seen, only {Who(s2)} in the sand";
			}
			else
			{
				want = w.OnP2;
				why = "no toucher seen";
			}
		}
		if (want && !P2Usable())
		{
			want = false;
			why = "P2 absent or parked";
		}
		if (want != w.OnP2)
		{
			Plugin.Log.LogInfo($"[Worm] '{w.Root.name}' now acts on {Who(want)} ({why})");
		}
		w.OnP2 = want;
		w.Busy = true;
		w.BusySince = Time.unscaledTime;
		w.HeldLogged = false;
		w.Reset = false;
	}

	// Called by the game's worm damage-trigger handlers (patches below).
	internal static void Touched(HeroController h, Collider2D col, MonoBehaviour inst)
	{
		if (h == null)
		{
			return;
		}
		lastToucher = h;
		touchedAt = Time.unscaledTime;
		if (worms.Count == 0 || !p2Exists())
		{
			return;
		}
		bool isP2 = h == p2Hero();
		bool held = false;
		foreach (Worm w in worms.Values)
		{
			if (w.Busy && w.OnP2 != isP2)
			{
				held = true;
				if (!w.HeldLogged)
				{
					w.HeldLogged = true;
					Plugin.Log.LogInfo($"[Worm] target switch held: FSM in '{w.State}' ({Who(isP2)} touched a worm while '{w.Root.name}' holds {Who(w.OnP2)}; she gets it when it is free if she is still touching)");
				}
			}
		}
		if (held && col != null && inst != null && !relaunching && attackerEntered != null && groupEntered != null)
		{
			Pending p = isP2 ? pendP2 : pendP1;
			p.On = true;
			p.Hero = h;
			p.Col = col;
			p.Inst = inst;
			p.Trigger = DamageTriggerOf(inst);
			p.At = Time.unscaledTime;
		}
	}

	// ---- Touches held while the FSM was busy with the other player ----

	private sealed class Pending
	{
		public bool On;
		public HeroController Hero;
		public Collider2D Col, Trigger;
		public MonoBehaviour Inst;
		public float At;

		public void Clear()
		{
			On = false;
			Hero = null;
			Col = Trigger = null;
			Inst = null;
		}
	}

	private const float PendingLife = 8f, RelaunchDelay = 0.3f;
	private static readonly Pending pendP1 = new Pending(), pendP2 = new Pending();
	private static float restAt = -100f;
	private static bool relaunching;

	// Bound in TargetMethods (BindPending); null if the game changed: held touches are then not kept (as before).
	private static AccessTools.FieldRef<RangeAttacker, TriggerEnterEvent> attackerDamageTrigger;
	private static AccessTools.FieldRef<RangeAttackGroup, TriggerEnterEvent> groupDamageTrigger;
	private static AccessTools.FieldRef<RangeAttackGroup, bool> groupAnyActive;
	private static Action<RangeAttacker, Collider2D, GameObject> attackerEntered;
	private static Action<RangeAttackGroup, Collider2D, GameObject> groupEntered;

	private static void BindPending()
	{
		try
		{
			attackerDamageTrigger = AccessTools.FieldRefAccess<RangeAttacker, TriggerEnterEvent>("customDamageTrigger");
			groupDamageTrigger = AccessTools.FieldRefAccess<RangeAttackGroup, TriggerEnterEvent>("customDamageTrigger");
			groupAnyActive = AccessTools.FieldRefAccess<RangeAttackGroup, bool>("anyAttackerActive");
			attackerEntered = AccessTools.MethodDelegate<Action<RangeAttacker, Collider2D, GameObject>>(AccessTools.Method(typeof(RangeAttacker), "OnCustomDamageTriggerEntered"));
			groupEntered = AccessTools.MethodDelegate<Action<RangeAttackGroup, Collider2D, GameObject>>(AccessTools.Method(typeof(RangeAttackGroup), "OnCustomDamageTriggerEntered"));
		}
		catch (Exception e)
		{
			attackerEntered = null;
			groupEntered = null;
			Plugin.Log.LogWarning("[Worm] held touches won't be replayed (game internals not found): " + e.Message);
		}
	}

	// The worm's own damage trigger collider (its customDamageTrigger, a TriggerEnterEvent): read once per held touch.
	private static Collider2D DamageTriggerOf(MonoBehaviour inst)
	{
		TriggerEnterEvent t = inst is RangeAttacker a ? attackerDamageTrigger(a) : inst is RangeAttackGroup g ? groupDamageTrigger(g) : null;
		return t != null ? t.GetComponent<Collider2D>() : null;
	}

	private static void MarkRest() => restAt = Time.unscaledTime;

	internal static void TickPending()
	{
		if (!pendP1.On && !pendP2.On)
		{
			return;
		}
		if (!On || !p2Exists())
		{
			if (pendP1.On) Drop(pendP1, false, "co-op or the fix off");
			if (pendP2.On) Drop(pendP2, true, "co-op or the fix off");
			return;
		}
		TryRelaunch(pendP1, false);
		TryRelaunch(pendP2, true);
	}

	private static void Drop(Pending p, bool isP2, string why)
	{
		p.Clear();
		Plugin.Log.LogInfo($"[Worm] {Who(isP2)} pending touch dropped ({why})");
	}

	private static void TryRelaunch(Pending p, bool isP2)
	{
		if (!p.On)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now - p.At > PendingLife)
		{
			Drop(p, isP2, $"older than {PendingLife:F0} s");
			return;
		}
		foreach (Worm w in worms.Values)
		{
			if (w.Busy)
			{
				if (w.OnP2 == isP2)
				{
					Drop(p, isP2, "she was grabbed meanwhile");
				}
				return; // still busy (or busy again): wait
			}
		}
		if (now - restAt < RelaunchDelay)
		{
			return;
		}
		HeroController h = p.Hero;
		string why = null;
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			why = "player gone";
		}
		else if (h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning)
		{
			why = "dead or respawning";
		}
		else if (isP2 ? (h != p2Hero() || p2Parked() || p2Down()) : (h != p1Of() || p1Down()))
		{
			why = "down or parked";
		}
		else if (p.Inst == null)
		{
			why = "worm gone";
		}
		else if (p.Inst is RangeAttackGroup g0 && !groupAnyActive(g0))
		{
			why = "the worms went back under the sand";
		}
		else if (p.Col == null || !p.Col.enabled || !p.Col.gameObject.activeInHierarchy)
		{
			why = "her collider is off";
		}
		else if (p.Trigger == null || !p.Trigger.enabled || !p.Trigger.gameObject.activeInHierarchy)
		{
			why = "the worm's damage trigger is off";
		}
		else if (!p.Col.IsTouching(p.Trigger) && !p.Col.Distance(p.Trigger).isOverlapped)
		{
			why = "no longer touching it";
		}
		if (why != null)
		{
			Drop(p, isP2, why);
			return;
		}
		if (!h.CanTakeDamageIgnoreInvul())
		{
			return; // e.g. mid-transition: wait, it expires at PendingLife
		}
		Collider2D col = p.Col;
		MonoBehaviour inst = p.Inst;
		GameObject sender = p.Trigger.gameObject;
		p.Clear();
		relaunching = true;
		try
		{
			// The game's own handler, patched: WormTouchPatch marks her as the toucher, so StartSequence picks her.
			if (inst is RangeAttackGroup g)
			{
				groupEntered(g, col, sender);
			}
			else
			{
				attackerEntered((RangeAttacker)inst, col, sender);
			}
		}
		finally
		{
			relaunching = false;
		}
		Plugin.Log.LogInfo($"[Worm] {Who(isP2)} was touching a worm while it held the other; grabbed now");
	}

	internal static void SetTouching(HeroController h) => touching = h;

	// The hero the worm whose damager is 'go' is grabbing right now (for HitFix: the SINK hit goes there).
	internal static bool SinkTarget(GameObject go, out HeroController target)
	{
		target = null;
		if (!On || go == null || worms.Count == 0)
		{
			return false;
		}
		foreach (Worm w in worms.Values)
		{
			if (w.Busy && w.Root != null && (go.transform == w.Root || go.transform.IsChildOf(w.Root)))
			{
				target = w.OnP2 ? p2Hero() : p1Of();
				return target != null;
			}
		}
		return false;
	}

	private static string IdleName(Fsm fsm)
	{
		foreach (FsmState s in fsm.States)
		{
			if (s.Name == "Idle") return "Idle";
		}
		return "Init";
	}

	// Body, gravity and control back for a hero the worm held (kinematic, dragged, wound-locked).
	private static void Restore(HeroController h)
	{
		if (h == null || !h.gameObject.activeInHierarchy || h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning || h.cState.transitioning)
		{
			return;
		}
		Rigidbody2D rb = h.GetComponent<Rigidbody2D>();
		Collider2D body = h.GetComponent<Collider2D>();
		if (rb != null)
		{
			rb.bodyType = RigidbodyType2D.Dynamic;
			rb.linearVelocity = Vector2.zero;
		}
		if (body != null) body.enabled = true;
		h.AffectedByGravity(true);
		if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = h.DEFAULT_GRAVITY;
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			if (f != null && f.FsmName == "Roar and Wound States" && !IsIdle(f.ActiveStateName))
			{
				f.SendEvent("FSM CANCEL");
			}
		}
		if (h.controlReqlinquished) h.RegainControl();
		if (!h.acceptingInput) h.AcceptInput();
		h.StartAnimationControl();
	}

	private static void DoReset(Worm w)
	{
		bool wasP2 = w.OnP2;
		HeroController victim = wasP2 ? p2Hero() : p1Of();
		string why = w.ResetWhy;
		w.Busy = false;
		w.Reset = false;
		MarkRest();
		if (wasP2 && !P2Usable())
		{
			w.OnP2 = false;
		}
		string from = w.State;
		w.Fsm.SetState(IdleName(w.Fsm));
		bool restore = why.StartsWith("stuck");
		if (restore)
		{
			Restore(victim);
		}
		Plugin.Log.LogInfo($"[Worm] '{w.Root.name}' sequence reset from '{from}' to idle ({why}){(restore ? $"; {Who(wasP2)} gets body, gravity and control back" : "")}");
	}

	private static bool Prefix(FsmState __instance, MethodBase __originalMethod, out bool __state)
	{
		__state = false;
		try
		{
			if (!On || !p2Exists())
			{
				return true;
			}
			Worm w = WormOf(__instance.Fsm);
			if (w == null)
			{
				return true;
			}
			string now = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
			if (now != scene)
			{
				scene = now;
				w.Busy = false;
				w.OnP2 = false;
			}
			string method = __originalMethod.Name;
			bool idle = IsIdle(__instance.Name);
			if (method == "OnEnter")
			{
				if (idle)
				{
					if (w.Busy)
					{
						MarkRest();
					}
					w.Busy = false;
				}
				else if (!w.Busy)
				{
					StartSequence(w, __instance.Name);
				}
				w.State = __instance.Name;
			}
			if (w.Busy && !idle && (method == "OnEnter" || __instance == w.Fsm.ActiveState))
			{
				if (!w.Reset && w.OnP2 && !P2Usable())
				{
					w.Reset = true;
					w.ResetWhy = "P2 absent or parked mid-sequence";
				}
				else if (!w.Reset && Time.unscaledTime - w.BusySince > MaxSequence)
				{
					w.Reset = true;
					w.ResetWhy = $"stuck in '{__instance.Name}' for {MaxSequence:F0} s";
				}
				if (w.Reset)
				{
					// Never run the grab's actions on the wrong hero: skip them, and leave the state from an update
					// call (not from inside a state switch).
					if (method == "OnUpdate")
					{
						DoReset(w);
					}
					return false;
				}
			}
			if (w.OnP2 && P2Usable())
			{
				enterP2();
				__state = true;
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] " + e.Message);
		}
		return true;
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			exitP2();
		}
		return __exception;
	}
}

// Who touched a worm: the game's damage-trigger handlers fire the worm FSM's event from here.
[HarmonyPatch]
internal static class WormTouchPatch
{
	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(RangeAttacker), "OnCustomDamageTriggerEntered");
		yield return AccessTools.Method(typeof(RangeAttackGroup), "OnCustomDamageTriggerEntered");
	}

	private static void Prefix(MonoBehaviour __instance, Collider2D collision, out bool __state)
	{
		__state = false;
		try
		{
			if (collision == null || collision.gameObject.layer != 20)
			{
				return;
			}
			HeroController h = collision.gameObject.GetComponentInParent<HeroController>();
			if (h == null)
			{
				return;
			}
			WormContextPatch.SetTouching(h);
			__state = true;
			WormContextPatch.Touched(h, collision, __instance);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] touch: " + e.Message);
		}
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			WormContextPatch.SetTouching(null);
		}
		return __exception;
	}
}

// The mod makes plain TrackTriggerObjects ignore P2; for the worms' own ranges that means they only ever come out next
// to P1 (P2 alone in the sand is never hunted). Count P2 in them too.
[HarmonyPatch(typeof(TrackTriggerObjects), "IsIgnored")]
internal static class WormRangeP2Patch
{
	private static readonly AccessTools.FieldRef<RangeAttackGroup, TrackTriggerObjects> groupRange = AccessTools.FieldRefAccess<RangeAttackGroup, TrackTriggerObjects>("groupRange");
	private static readonly AccessTools.FieldRef<RangeAttacker, TrackTriggerObjects> attackerTrigger = AccessTools.FieldRefAccess<RangeAttacker, TrackTriggerObjects>("trigger");
	private static readonly AccessTools.FieldRef<TrackTriggerObjects, LayerMask> ignoreLayers = AccessTools.FieldRefAccess<TrackTriggerObjects, LayerMask>("ignoreLayers");
	private static Func<Component, bool> p2Owns;
	private static Func<bool> p2Exists;
	private static readonly Dictionary<int, bool> isWormRange = new Dictionary<int, bool>();
	private static readonly HashSet<int> logged = new HashSet<int>();
	private static string scene;

	private static void Bind()
	{
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Owns = AccessTools.MethodDelegate<Func<Component, bool>>(AccessTools.Method(pt, "Owns", new[] { typeof(Component) }));
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
	}

	private static bool IsWormRange(TrackTriggerObjects t)
	{
		string now = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
		if (now != scene)
		{
			scene = now;
			isWormRange.Clear();
			logged.Clear();
		}
		int id = t.GetInstanceID();
		if (isWormRange.TryGetValue(id, out bool yes))
		{
			return yes;
		}
		foreach (RangeAttackGroup g in UnityEngine.Object.FindObjectsByType<RangeAttackGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
		{
			TrackTriggerObjects r = groupRange(g);
			if (r != null) isWormRange[r.GetInstanceID()] = true;
		}
		foreach (RangeAttacker a in UnityEngine.Object.FindObjectsByType<RangeAttacker>(FindObjectsInactive.Include, FindObjectsSortMode.None))
		{
			TrackTriggerObjects r = attackerTrigger(a);
			if (r != null) isWormRange[r.GetInstanceID()] = true;
		}
		if (!isWormRange.ContainsKey(id))
		{
			isWormRange[id] = false;
		}
		return isWormRange[id];
	}

	[HarmonyPriority(Priority.Last)]
	private static void Postfix(TrackTriggerObjects __instance, GameObject obj, ref bool __result)
	{
		try
		{
			if (!__result || obj == null || !WormContextPatch.On)
			{
				return;
			}
			if (p2Owns == null)
			{
				Bind();
			}
			if (!p2Exists() || !p2Owns(obj.transform) || !IsWormRange(__instance))
			{
				return;
			}
			int bit = 1 << obj.layer;
			if ((ignoreLayers(__instance).value & bit) == bit)
			{
				return; // ignored by the game's own layer filter, as P1 would be
			}
			__result = false;
			if (logged.Add(__instance.GetInstanceID()))
			{
				Plugin.Log.LogInfo($"[Worm] range '{__instance.name}' counts P2 too (worms come out next to her)");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] range: " + e.Message);
		}
	}
}
