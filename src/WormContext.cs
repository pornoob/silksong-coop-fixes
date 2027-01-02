// Los gusanos de la arena (Sands of Karak, Coral_*).
//
// Cómo funciona en el juego (bundles de Coral_02 / Coral_27 + asm.cs, 2026-12-19/20):
//  - Los gusanos que salen son RangeAttacker / RangeAttackGroup (C#, sin FSM). Salen cuando un objeto contado por su
//    TrackTriggerObjects ('Active Region' del grupo, 'Appear Trigger' del suelto) queda a 3.7 u de su origen.
//    El mod (RegionPatches) hace que esos trackers ignoren a P2: los gusanos solo salían junto a P1.
//  - Cuando un collider de héroe (capa 20, P1 o P2) entra en el customDamageTrigger de un gusano fuera, el juego lanza
//    el evento global de EventRegister 'CENTIPEDE DAMAGE'. Lo recibe el objeto 'Sand Centipede Hero Damager' (uno o dos
//    por escena, bajo 'Group'): un EventRegister que reenvía el evento a su PlayMakerFSM 'Control', estados
//    Init -> Idle -(CENTIPEDE DAMAGE)-> Hit -(MULTIHIT END)-> Hazard Hit -(FINISHED)-> Idle. Sus acciones usan la
//    variable GLOBAL 'Hero' (el mod la apunta a P2 en contexto P2) y la local 'Damage Effects' (su hijo con las
//    partículas). Hit: TakeQuickDamage, CameraController.FreezeInPlace, WOUND START a la FSM de herida del héroe,
//    SetIsKinematic2d, SetVelocity2d y un Translate CADA FRAME en la dirección del hundimiento. Hazard Hit:
//    DamageHeroDirectly (SINK) -> muerte por peligro y reaparición. La FSM no sabe quién tocó.
//  - "In Sand" lo pone SandRegion en la primera PlayMakerFSM del collider que entra (por héroe), y lo quita al salir de
//    CUALQUIER región (con regiones solapadas queda falso aunque siga en arena).
//
// Lo que fallaba: una sola FSM por escena atendía a las dos. Primero se decidía P1/P2 por "en la arena" o "más cerca"
// (el golpe de una se lo llevaba la otra, y el arrastre cambiaba de heroína a mitad: Coral_11 / Coral_02); después, por
// turnos (la que tocó, fija hasta Idle, más un "toque pendiente" relanzado al acabar): con las dos en la arena solo
// una podía ser agarrada cada vez (Coral_27, 2026-12-20).
//
// Ahora (Combat.WoundGoesToToucher + Combat.WormDamagerForP2), como la copia de los toboganes para P2 (SlideFix):
//  - Cada 'Hero Damager' tiene una copia "<nombre> (P2)" (mismo padre y posición, con su EventRegister y sus partículas:
//    son las que se ven en el hundimiento de P2). El original corre SIEMPRE en contexto P1 y la copia SIEMPRE en
//    contexto P2: las dos pueden ser agarradas a la vez, cada una por su FSM, como si jugara sola.
//  - El evento llega a las dos FSM; se filtra en EventRegister.ReceiveEvent: toque de P1 (o sin tocadora conocida:
//    vanilla) -> solo el original; toque de P2 -> solo la copia. Caída / aparcada / ausente: su FSM no arranca.
//  - Sin copia (opción apagada o no se pudo hacer): el original atiende por turnos a quien toque estando libre.
//  - La copia se crea cuando hay P2 (desde Plugin.Update) y se destruye si P2 desaparece o se apaga la opción; con la
//    escena se va sola. Ninguna caché guarda objetos de una escena descargada.
//  - Si la heroína de una FSM desaparece o queda aparcada a mitad de secuencia, o la secuencia dura más de 10 s, esa FSM
//    vuelve a Idle limpia (y en el segundo caso a la atrapada se le devuelven cuerpo, gravedad y control).
//  - Los trackers de los gusanos cuentan también a P2: salen junto a la que esté en la arena.
//  - El toque de un gusano a P2 llega siempre (WormTouchP2Patch). El mod pasa los triggers de escena de P2 por su "traer a
//    P1" y descarta la entrada si ahora no puede traerlo (P1 caído, en un banco, en una escena...): con P1 en el capullo,
//    el roce se perdía (Coral_24, 2027-01-01). Y el manejador del juego corre en contexto P2 cuando toca P2: su
//    CanTakeDamageIgnoreInvul lee playerData.isInvincible, que en contexto P1 es el de P1 (puesto mientras la agarran).
//  - HitFix no redirige el SINK del gusano: el del original va a P1 y el de la copia a P2 (WormContextPatch.SinkTarget).
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class WormContextPatch
{
	internal static bool On => WoundStartFix.Enabled == null || WoundStartFix.Enabled.Value;

	internal static ConfigEntry<bool> CopyEnabled;

	private static bool CopyOn => On && (CopyEnabled == null || CopyEnabled.Value);

	private const float MaxSequence = 10f, IgnoredLogEvery = 3f;

	private static Action enterP2, exitP2, suspendP2, resumeP2;
	private static Func<bool> p2Exists, p1Down, p2Parked, p2Down, inP2;
	private static Func<HeroController> p2Hero, p1Of;

	private sealed class Worm
	{
		public Fsm Fsm;
		public Transform Root;
		public string Name;
		// The copy: always P2. The original: P1, or (without a copy) whoever touched it while it was free.
		public bool IsCopy;
		public bool OnP2;
		public bool Busy;
		public string State = "";
		public float BusySince;
		public bool Reset;
		public string ResetWhy;
		public float NextIgnoredLog;
		// Original only: its copy (null: none yet), and whether making it failed in this scene.
		public GameObject Copy;
		public Worm CopyWorm;
		public bool CopyFailed;
	}

	// Every worm FSM seen (originals and copies), the originals in a list for the per-frame check, their EventRegisters
	// by instance id, and copies being made (game object id -> original) until their FSM is seen.
	private static readonly Dictionary<Fsm, Worm> worms = new Dictionary<Fsm, Worm>();
	private static readonly HashSet<Fsm> notWorms = new HashSet<Fsm>();
	private static readonly List<Worm> originals = new List<Worm>();
	private static readonly Dictionary<int, Worm> registers = new Dictionary<int, Worm>();
	private static readonly Dictionary<int, Worm> copyOwner = new Dictionary<int, Worm>();
	private static readonly List<Fsm> deadFsms = new List<Fsm>();
	private static readonly List<int> deadIds = new List<int>();
	private static GameObject holder;
	private static bool statesLogged;
	// Copies alive (their FSMs must be looked at even without P2, to block them), and the patched methods.
	private static int liveCopies;
	private static RuntimeMethodHandle mOnEnter, mOnUpdate;
	private const string CentipedeEvent = "CENTIPEDE DAMAGE";

	private static readonly AccessTools.FieldRef<EventRegister, PlayMakerFSM> registerTarget = AccessTools.FieldRefAccess<EventRegister, PlayMakerFSM>("targetFsm");

	// The hero whose collider is touching a worm's damage trigger right now (set around the game's handler, which fires
	// the event synchronously, so the EventRegisters receive it while this is set).
	private static HeroController touching;

	internal static string DiagCounts() => $"worms {worms.Count} ({originals.Count} originals), notWorms {notWorms.Count}, registers {registers.Count}";

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
		enterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
		exitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
		suspendP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "SuspendP2"));
		resumeP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "ResumeP2"));
		inP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(ctx, "InP2"));
		p1Of = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
		p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
		// The caches hold every FSM seen; empty them whenever a scene goes away (or they keep every room alive).
		SceneManager.sceneUnloaded -= ClearCaches;
		SceneManager.sceneUnloaded += ClearCaches;
		mOnEnter = AccessTools.Method(typeof(FsmState), "OnEnter").MethodHandle;
		mOnUpdate = AccessTools.Method(typeof(FsmState), "OnUpdate").MethodHandle;
		foreach (string m in new[] { "OnEnter", "OnUpdate", "OnFixedUpdate", "OnLateUpdate", "OnExit" })
		{
			yield return AccessTools.Method(typeof(FsmState), m);
		}
	}

	private static void ClearCaches(Scene _)
	{
		deadFsms.Clear();
		foreach (KeyValuePair<Fsm, Worm> kv in worms)
		{
			if (kv.Key == null || kv.Key.Owner == null)
			{
				deadFsms.Add(kv.Key);
			}
		}
		foreach (Fsm f in deadFsms)
		{
			Worm w = worms[f];
			worms.Remove(f);
			if (w.IsCopy)
			{
				liveCopies = Math.Max(0, liveCopies - 1);
				Plugin.Log.LogInfo($"[Worm] copy '{w.Name}' gone with its scene");
			}
		}
		deadFsms.Clear();
		originals.RemoveAll(w => w.Fsm == null || w.Fsm.Owner == null);
		foreach (Worm w in originals)
		{
			if (w.CopyWorm != null && (w.CopyWorm.Fsm == null || w.CopyWorm.Fsm.Owner == null))
			{
				w.Copy = null;
				w.CopyWorm = null;
			}
		}
		Prune(registers);
		Prune(copyOwner);
		notWorms.Clear();
	}

	// Drops the entries whose worm FSM is gone (and copies still being made whose original is gone).
	private static void Prune(Dictionary<int, Worm> d)
	{
		deadIds.Clear();
		foreach (KeyValuePair<int, Worm> kv in d)
		{
			Worm w = kv.Value;
			if (w == null || w.Fsm == null || w.Fsm.Owner == null)
			{
				deadIds.Add(kv.Key);
			}
		}
		foreach (int id in deadIds)
		{
			d.Remove(id);
		}
		deadIds.Clear();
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
		if (go != null && copyOwner.TryGetValue(go.GetInstanceID(), out Worm orig))
		{
			// A copy's FSM (it may start while it is being made).
			copyOwner.Remove(go.GetInstanceID());
			w = new Worm { Fsm = fsm, Root = go.transform, Name = go.name, IsCopy = true, OnP2 = true };
			worms[fsm] = w;
			liveCopies++;
			orig.CopyWorm = w;
			AddRegisters(go, fsm, w);
			return w;
		}
		if (go != null && go.name.EndsWith(" (P2)", StringComparison.Ordinal))
		{
			// A copy already let go of (being destroyed): never taken for an original.
			notWorms.Add(fsm);
			return null;
		}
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
		w = new Worm { Fsm = fsm, Root = root, Name = root.name };
		worms[fsm] = w;
		originals.Add(w);
		int n = AddRegisters(go, fsm, w);
		Plugin.Log.LogInfo($"[Worm] FSM '{go.name}/{fsm.Name}' belongs to worm '{root.name}' ({n} event register(s)); it grabs P1, its copy (P2) grabs P2");
		if (!statesLogged)
		{
			statesLogged = true;
			var names = new List<string>();
			foreach (FsmState s in fsm.States)
			{
				names.Add(s.Name);
			}
			Plugin.Log.LogInfo($"[Worm] FSM states: {string.Join(", ", names)} (idle: Init, Idle)");
		}
		return w;
	}

	// The EventRegisters that feed this FSM (the CENTIPEDE DAMAGE one), for the touch filter.
	private static int AddRegisters(GameObject go, Fsm fsm, Worm w)
	{
		int n = 0;
		foreach (EventRegister r in go.GetComponents<EventRegister>())
		{
			PlayMakerFSM t = registerTarget(r);
			if (r.SubscribedEvent == CentipedeEvent && (t == null || t.Fsm == fsm))
			{
				registers[r.GetInstanceID()] = w;
				n++;
			}
		}
		return n;
	}

	private static string Who(bool onP2) => onP2 ? "P2" : "P1";

	private static bool P2Usable()
	{
		HeroController p2 = p2Hero();
		return p2 != null && p2.gameObject.activeInHierarchy && !p2Parked();
	}

	// P2 can be grabbed: out, not parked, not down (the game's own CanTakeDamage checks come later, in its handler).
	internal static bool P2CanBeTouched(Collider2D other)
	{
		return On && p2Exists() && P2Usable() && !p2Down() && other.GetComponentInParent<HeroController>() == p2Hero();
	}

	private static bool HasCopy(Worm w) => w.CopyWorm != null && w.Copy != null;

	// ---- The copy ----

	// Per frame (Plugin.Update): a copy for each original while P2 is out, none otherwise. No allocations unless it acts.
	internal static void Tick()
	{
		if (originals.Count == 0)
		{
			return;
		}
		bool want = CopyOn && p2Exists() && p2Hero() != null;
		for (int i = 0; i < originals.Count; i++)
		{
			Worm w = originals[i];
			if (w.Fsm == null || w.Fsm.Owner == null)
			{
				continue; // its scene is going away (ClearCaches drops it)
			}
			if (w.CopyWorm != null && w.Copy == null)
			{
				// Destroyed by something else.
				Forget(w, "destroyed");
			}
			if (want && w.Copy == null && !w.CopyFailed && !w.Busy)
			{
				if (!HasCentipedeRegister(w))
				{
					w.CopyFailed = true;
					Plugin.Log.LogInfo($"[Worm] '{w.Name}': no '{CentipedeEvent}' event register on its FSM's object; no P2 copy (the original takes turns)");
					continue;
				}
				MakeCopy(w);
			}
			else if (!want && w.Copy != null)
			{
				DestroyCopy(w, !CopyOn ? "option off" : "P2 gone");
			}
		}
	}

	private static bool HasCentipedeRegister(Worm w)
	{
		foreach (Worm r in registers.Values)
		{
			if (r == w) return true;
		}
		return false;
	}

	private static void MakeCopy(Worm w)
	{
		GameObject src = w.Fsm.GameObject;
		if (src == null)
		{
			return;
		}
		GameObject go = null;
		try
		{
			if (holder == null)
			{
				holder = new GameObject("WormContext copy holder");
				holder.SetActive(false);
				UnityEngine.Object.DontDestroyOnLoad(holder);
			}
			// Cloned under an inactive parent: nothing runs before it is named, registered and put in place.
			go = UnityEngine.Object.Instantiate(src, holder.transform, false);
			go.name = src.name + " (P2)";
			copyOwner[go.GetInstanceID()] = w;
			w.Copy = go;
			Transform tr = go.transform, st = src.transform;
			tr.SetParent(st.parent, false);
			if (st.parent == null)
			{
				SceneManager.MoveGameObjectToScene(go, src.scene);
			}
			tr.localPosition = st.localPosition;
			tr.localRotation = st.localRotation;
			tr.localScale = st.localScale;
			tr.SetSiblingIndex(st.GetSiblingIndex() + 1);
			// Active now: Awake ran (the EventRegister subscribed to CENTIPEDE DAMAGE, the FSM initialised).
			PlayMakerFSM fsm = null;
			foreach (PlayMakerFSM f in go.GetComponents<PlayMakerFSM>())
			{
				if (f != null && f.FsmName == w.Fsm.Name)
				{
					fsm = f;
				}
			}
			if (fsm == null || fsm.Fsm == null)
			{
				throw new InvalidOperationException($"no FSM '{w.Fsm.Name}' on the copy");
			}
			// Unity remaps references inside the cloned hierarchy; check it did for the register and the FSM's variables.
			int fixedRefs = 0;
			foreach (EventRegister r in go.GetComponents<EventRegister>())
			{
				PlayMakerFSM t = registerTarget(r);
				if (t != null && t != fsm && t.Fsm == w.Fsm)
				{
					registerTarget(r) = fsm;
					fixedRefs++;
				}
			}
			foreach (FsmGameObject v in fsm.FsmVariables.GameObjectVariables)
			{
				GameObject val = v != null ? v.Value : null;
				if (val != null && val.transform.IsChildOf(st))
				{
					Transform mine = val.transform == st ? tr : tr.Find(RelativePath(val.transform, st));
					if (mine != null)
					{
						v.Value = mine.gameObject;
						fixedRefs++;
					}
				}
			}
			Worm cw = WormOf(fsm.Fsm); // registers the copy (if its FSM didn't start already)
			if (cw == null || !cw.IsCopy)
			{
				throw new InvalidOperationException("the copy's FSM was not taken as the copy");
			}
			AddRegisters(go, fsm.Fsm, cw);
			int regs = 0;
			foreach (Worm r in registers.Values)
			{
				if (r == cw) regs++;
			}
			if (regs == 0)
			{
				throw new InvalidOperationException("no event register on the copy");
			}
			Plugin.Log.LogInfo($"[Worm] copy '{go.name}' made in '{src.scene.name}' for P2 (own FSM '{fsm.FsmName}' in P2 context, {regs} event register(s), state '{fsm.ActiveStateName}'"
				+ (fixedRefs > 0 ? $", {fixedRefs} reference(s) to the original moved to the copy" : "") + ")");
		}
		catch (Exception e)
		{
			w.CopyFailed = true;
			if (go != null)
			{
				copyOwner.Remove(go.GetInstanceID());
				go.SetActive(false);
				UnityEngine.Object.Destroy(go);
			}
			Forget(w, null);
			Plugin.Log.LogWarning($"[Worm] '{src.name}': P2 copy could not be made, the original takes turns between the players: {e}");
		}
	}

	private static string RelativePath(Transform t, Transform root)
	{
		string p = t.name;
		for (Transform x = t.parent; x != null && x != root; x = x.parent)
		{
			p = x.name + "/" + p;
		}
		return p;
	}

	private static void DestroyCopy(Worm w, string why)
	{
		Worm cw = w.CopyWorm;
		bool wasBusy = cw != null && cw.Busy;
		string name = w.Copy != null ? w.Copy.name : w.Name + " (P2)";
		if (w.Copy != null)
		{
			w.Copy.SetActive(false); // no more FSM updates this frame
			UnityEngine.Object.Destroy(w.Copy);
		}
		Forget(w, null);
		if (wasBusy)
		{
			Restore(p2Hero());
		}
		Plugin.Log.LogInfo($"[Worm] copy '{name}' destroyed ({why})" + (wasBusy ? "; it was holding P2, who gets body, gravity and control back" : ""));
	}

	// Drops every reference to the original's copy.
	private static void Forget(Worm w, string why)
	{
		Worm cw = w.CopyWorm;
		if (cw != null)
		{
			if (cw.Fsm != null && worms.Remove(cw.Fsm))
			{
				liveCopies = Math.Max(0, liveCopies - 1);
			}
			deadIds.Clear();
			foreach (KeyValuePair<int, Worm> kv in registers)
			{
				if (kv.Value == cw) deadIds.Add(kv.Key);
			}
			foreach (int id in deadIds)
			{
				registers.Remove(id);
			}
			deadIds.Clear();
		}
		if (why != null)
		{
			Plugin.Log.LogInfo($"[Worm] copy of '{w.Name}' {why}; P2 gets a new one");
		}
		w.Copy = null;
		w.CopyWorm = null;
		if (w.OnP2 && !w.Busy)
		{
			w.OnP2 = false;
		}
	}

	// ---- Who each FSM listens to ----

	// EventRegister.ReceiveEvent: the CENTIPEDE DAMAGE of a touch goes only to the toucher's FSM.
	internal static bool AllowReceive(EventRegister r)
	{
		if (registers.Count == 0 || !registers.TryGetValue(r.GetInstanceID(), out Worm w))
		{
			return true;
		}
		try
		{
			if (!On || !p2Exists())
			{
				return !w.IsCopy;
			}
			HeroController t = touching;
			HeroController p2 = p2Hero();
			bool byP2 = t != null && t == p2;
			if (w.IsCopy)
			{
				if (!byP2)
				{
					return Ignored(w, t == null ? "no toucher seen: the original's (vanilla)" : "P1's touch");
				}
				if (!P2Usable() || p2Down())
				{
					return Ignored(w, "P2 down or parked");
				}
				return true;
			}
			if (byP2)
			{
				if (HasCopy(w))
				{
					return Ignored(w, "P2's touch: her copy takes it");
				}
				// No copy: one FSM for both, by turns.
				if (w.Busy)
				{
					return Ignored(w, $"P2's touch while it holds {Who(w.OnP2)} (no copy)");
				}
				if (!P2Usable() || p2Down())
				{
					return Ignored(w, "P2 down or parked");
				}
				w.OnP2 = true;
				return true;
			}
			if (p1Down())
			{
				return Ignored(w, "P1 down");
			}
			if (w.Busy && w.OnP2)
			{
				return Ignored(w, "P1's touch while it holds P2 (no copy)");
			}
			if (!w.Busy)
			{
				w.OnP2 = false;
			}
			return true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] receive: " + e.Message);
			return true;
		}
	}

	private static bool Ignored(Worm w, string why)
	{
		float now = Time.unscaledTime;
		if (now >= w.NextIgnoredLog)
		{
			w.NextIgnoredLog = now + IgnoredLogEvery;
			Plugin.Log.LogInfo($"[Worm] '{w.Name}' ignores CENTIPEDE DAMAGE ({why})");
		}
		return false;
	}

	internal static void SetTouching(HeroController h) => touching = h;

	internal static void EnterP2() => enterP2();

	internal static void ExitP2() => exitP2();

	// The hero the worm whose damager is 'go' is grabbing right now (for HitFix: the SINK hit goes there).
	// A worm sequence is running on P2 (for the camera: she is being dragged away).
	internal static bool HoldsP2()
	{
		foreach (Worm w in worms.Values)
		{
			// Not a stale flag: the FSM object still there and the sequence within its time limit.
			if (w.Busy && w.OnP2 && On && w.Root != null && w.Root.gameObject.activeInHierarchy && Time.unscaledTime - w.BusySince <= MaxSequence + 1f)
			{
				return true;
			}
		}
		return false;
	}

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
		if (wasP2 && !w.IsCopy && !P2Usable())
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
		Plugin.Log.LogInfo($"[Worm] '{w.Name}' sequence reset from '{from}' to idle ({why}){(restore ? $"; {Who(wasP2)} gets body, gravity and control back" : "")}");
	}

	// __state: 0 nothing, 1 entered P2's context, 2 suspended P2's context (the original's code in P1's).
	private static bool Prefix(FsmState __instance, MethodBase __originalMethod, out int __state)
	{
		__state = 0;
		try
		{
			bool active = On && p2Exists();
			if (!active && liveCopies == 0)
			{
				return true;
			}
			Worm w = WormOf(__instance.Fsm);
			if (w == null)
			{
				return true;
			}
			bool idle = IsIdle(__instance.Name);
			if (!active)
			{
				// A copy left behind until Tick destroys it: it must not act on P1. Init/Idle may run.
				return !w.IsCopy || idle;
			}
			bool onEnter = __originalMethod.MethodHandle == mOnEnter;
			if (onEnter)
			{
				if (idle)
				{
					w.Busy = false;
					if (!w.IsCopy && w.OnP2 && HasCopy(w))
					{
						w.OnP2 = false; // a turn for P2 from before her copy existed is over
					}
				}
				else if (!w.Busy || (w.Fsm.PreviousActiveState != null && IsIdle(w.Fsm.PreviousActiveState.Name)))
				{
					// New sequence (also one coming from idle while Busy was left set by a pause of On/P2).
					w.Busy = true;
					w.BusySince = Time.unscaledTime;
					w.Reset = false;
					Plugin.Log.LogInfo($"[Worm] '{w.Name}' grabs {Who(w.OnP2)}");
				}
				w.State = __instance.Name;
			}
			if (w.Busy && !idle && (onEnter || __instance == w.Fsm.ActiveState))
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
					if (__originalMethod.MethodHandle == mOnUpdate)
					{
						DoReset(w);
					}
					return false;
				}
			}
			if (w.OnP2)
			{
				if (P2Usable())
				{
					enterP2();
					__state = 1;
				}
			}
			else if (inP2())
			{
				suspendP2();
				__state = 2;
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] " + e.Message);
		}
		return true;
	}

	private static Exception Finalizer(int __state, Exception __exception)
	{
		if (__state == 1)
		{
			exitP2();
		}
		else if (__state == 2)
		{
			resumeP2();
		}
		return __exception;
	}
}

// The worm FSMs' EventRegisters: a touch's CENTIPEDE DAMAGE reaches only the toucher's FSM (WormContextPatch.AllowReceive).
[HarmonyPatch(typeof(EventRegister), nameof(EventRegister.ReceiveEvent))]
internal static class WormReceivePatch
{
	private static bool Prefix(EventRegister __instance) => WormContextPatch.AllowReceive(__instance);
}

// Who touched a worm: the game's damage-trigger handlers fire the worm FSMs' event from here.
[HarmonyPatch]
internal static class WormTouchPatch
{
	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(RangeAttacker), "OnCustomDamageTriggerEntered");
		yield return AccessTools.Method(typeof(RangeAttackGroup), "OnCustomDamageTriggerEntered");
	}

	// __state: 0 nothing, 1 toucher set, 2 toucher set and P2's context entered.
	private static void Prefix(Collider2D collision, out int __state)
	{
		__state = 0;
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
			__state = 1;
			// The handler's damage checks read the player data of the context: P2's for P2's touch.
			if (WormContextPatch.P2CanBeTouched(collision))
			{
				WormContextPatch.EnterP2();
				__state = 2;
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Worm] touch: " + e.Message);
		}
	}

	private static Exception Finalizer(int __state, Exception __exception)
	{
		if (__state == 2)
		{
			WormContextPatch.ExitP2();
		}
		if (__state != 0)
		{
			WormContextPatch.SetTouching(null);
		}
		return __exception;
	}
}

// A worm's damage trigger always sees P2. The mod routes P2's body in every scene trigger through ShouldIgnore, which
// drops the enter whenever P1 couldn't be pulled to her (P1 down, at a bench, in a cutscene...); a worm's touch is damage,
// not an event, and a dropped enter is not repeated while she stays in contact.
[HarmonyPatch]
internal static class WormTouchP2Patch
{
	private static readonly AccessTools.FieldRef<RangeAttackGroup, TriggerEnterEvent> groupDamage = AccessTools.FieldRefAccess<RangeAttackGroup, TriggerEnterEvent>("customDamageTrigger");
	private static readonly AccessTools.FieldRef<RangeAttacker, TriggerEnterEvent> attackerDamage = AccessTools.FieldRefAccess<RangeAttacker, TriggerEnterEvent>("customDamageTrigger");
	private static readonly HashSet<int> damagers = new HashSet<int>();
	private static bool scanned, logged, failedOnce;

	private static MethodBase TargetMethod()
	{
		SceneManager.sceneLoaded -= OnLoaded;
		SceneManager.sceneLoaded += OnLoaded;
		SceneManager.sceneUnloaded -= OnUnloaded;
		SceneManager.sceneUnloaded += OnUnloaded;
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.Patches.SceneTriggerGuard"), "ShouldIgnore");
	}

	private static void OnLoaded(Scene s, LoadSceneMode m) => scanned = false;

	private static void OnUnloaded(Scene s) => scanned = false;

	// One scan after scenes change (the worms are placed in them, none is spawned later).
	private static bool IsWormDamager(TriggerEnterEvent t)
	{
		if (!scanned)
		{
			scanned = true;
			damagers.Clear();
			logged = false;
			foreach (RangeAttackGroup g in UnityEngine.Object.FindObjectsByType<RangeAttackGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				TriggerEnterEvent d = groupDamage(g);
				if (d != null) damagers.Add(d.GetInstanceID());
			}
			foreach (RangeAttacker a in UnityEngine.Object.FindObjectsByType<RangeAttacker>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				TriggerEnterEvent d = attackerDamage(a);
				if (d != null) damagers.Add(d.GetInstanceID());
			}
		}
		return damagers.Contains(t.GetInstanceID());
	}

	private static bool Prefix(Component receiver, Collider2D other, string kind, ref bool __result)
	{
		try
		{
			if (!(receiver is TriggerEnterEvent t) || other == null || (other.gameObject.layer != 20 && other.gameObject.layer != 9)
				|| !IsWormDamager(t) || !WormContextPatch.P2CanBeTouched(other))
			{
				return true;
			}
			if (!logged && kind.EndsWith("enter"))
			{
				logged = true;
				Plugin.Log.LogInfo($"[Worm] '{t.name}' touches P2: always let through, whatever P1 is doing (logged once per room)");
			}
			__result = false;
			return false;
		}
		catch (Exception e)
		{
			if (!failedOnce)
			{
				failedOnce = true;
				Plugin.Log.LogWarning("[Worm] P2 touch: " + e);
			}
			return true;
		}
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
