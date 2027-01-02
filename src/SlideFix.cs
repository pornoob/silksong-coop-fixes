// Toboganes de nieve (SlideSurface, Monte Fay / Peak_05): la superficie guarda UN solo héroe (hc) y cada OnTriggerEnter2D
// lo reemplaza. P2, arrastrada junto a P1 por el "cutscene follow" del mod, entraba mientras P1 se deslizaba; la
// superficie soltaba a P2 al terminar y P1 quedaba sin control ni gravedad. Aquí los toboganes originales sirven solo a P1
// (ignoran a P2 mientras P1 está en pie) y el follow no arranca mientras P1 se desliza.
// P2 se desliza sola (Fixes.SlideP2Own): al primer contacto de P2 con un tobogán se crea una copia invisible "(P2)" del
// objeto, hermana del original, sin sprites, colisiones sólidas ni FSM; la copia sirve solo a P2 y corre en contexto de
// P2 (su mando dirige y salta, su FSM CANCEL no toca a P1). Las dos pueden deslizarse a la vez en el mismo tobogán.
// Rescate manual: "unstick" en BepInEx/config/SilksongCoopFixes.command.txt. Logs: [Slide], [Unstick].
// También "bring p1" (P1 junto a P2 si está en suelo firme dentro del cuarto; si no, al último suelo seguro o a la
// reaparición del cuarto) y "bring p2" (P2 junto a P1, igual), con control y gravedad devueltos. Log: [Command].
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

internal static class SlideFix
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<bool> P2Own;

	private static bool looked, broken;
	private static AccessTools.FieldRef<SlideSurface, HeroController> hcRef;
	private static AccessTools.FieldRef<SlideSurface, bool> attachedRef, insideRef, cameraLeadingRef;
	private static AccessTools.FieldRef<SlideSurface, float> graceRef;
	private static AccessTools.FieldRef<SlideSurface, Collider2D> selfColliderRef;
	private static AccessTools.FieldRef<SlideSurface, InputHandler> ihRef;
	private static AccessTools.FieldRef<SlideSurface, CameraTarget> cameraTargetRef;
	private static AccessTools.FieldRef<SlideSurface, GameObject> jumpEffectRef;
	private static AccessTools.FieldRef<SlideSurface, AudioSource> loopSourceRef;
	private static FieldInfo particlesField;
	private static Action<SlideSurface, Collider2D> enter;
	private static Action<SlideSurface> cancel, interrupt;
	private static List<SlideSurface> surfaces;
	private static Func<bool> p1Down, p2Down, p2Parked;

	// Surfaces already logged in the current scene, and whether the follow hold / interrupt filter was logged in it.
	private static readonly HashSet<int> logged = new HashSet<int>();
	private static int logScene = -1;
	private static bool followLogged, interruptLogged;

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			hcRef = AccessTools.FieldRefAccess<SlideSurface, HeroController>("hc");
			attachedRef = AccessTools.FieldRefAccess<SlideSurface, bool>("isHeroAttached");
			insideRef = AccessTools.FieldRefAccess<SlideSurface, bool>("isHeroInside");
			cameraLeadingRef = AccessTools.FieldRefAccess<SlideSurface, bool>("cameraLeading");
			graceRef = AccessTools.FieldRefAccess<SlideSurface, float>("jumpGraceTimeLeft");
			selfColliderRef = AccessTools.FieldRefAccess<SlideSurface, Collider2D>("selfCollider");
			ihRef = AccessTools.FieldRefAccess<SlideSurface, InputHandler>("ih");
			cameraTargetRef = AccessTools.FieldRefAccess<SlideSurface, CameraTarget>("cameraTarget");
			jumpEffectRef = AccessTools.FieldRefAccess<SlideSurface, GameObject>("jumpEffect");
			loopSourceRef = AccessTools.FieldRefAccess<SlideSurface, AudioSource>("followLoopSource");
			particlesField = AccessTools.Field(typeof(SlideSurface), "slideParticles") ?? throw new MissingFieldException("SlideSurface.slideParticles");
			enter = AccessTools.MethodDelegate<Action<SlideSurface, Collider2D>>(AccessTools.Method(typeof(SlideSurface), "OnTriggerEnter2D", new[] { typeof(Collider2D) })
				?? throw new MissingMethodException("SlideSurface.OnTriggerEnter2D"));
			cancel = AccessTools.MethodDelegate<Action<SlideSurface>>(AccessTools.Method(typeof(SlideSurface), "Cancel")
				?? throw new MissingMethodException("SlideSurface.Cancel"));
			interrupt = AccessTools.MethodDelegate<Action<SlideSurface>>(AccessTools.Method(typeof(SlideSurface), "OnHeroInterrupted")
				?? throw new MissingMethodException("SlideSurface.OnHeroInterrupted"));
			surfaces = AccessTools.Field(typeof(SlideSurface), "_slideSurfaces")?.GetValue(null) as List<SlideSurface>
				?? throw new MissingFieldException("SlideSurface._slideSurfaces");
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Slide] game or SilksongCoop internals not found, slide fix and unstick off: " + e.Message);
		}
		return !broken;
	}

	private static bool On => Enabled != null && Enabled.Value;

	// The P2 part (twins, per-hero statics, interrupt filter) on top of the safety guard.
	private static bool OwnOn => On && P2Own != null && P2Own.Value;

	private static bool CheckScene()
	{
		int scene = SceneManager.GetActiveScene().handle;
		if (scene != logScene)
		{
			logScene = scene;
			logged.Clear();
			followLogged = false;
			interruptLogged = false;
		}
		return true;
	}

	// Which player the collider belongs to (null: neither, or no co-op running). Called per physics step: no allocations.
	private static HeroController HeroOf(Collider2D c, out bool isP2)
	{
		isP2 = false;
		if (c == null || !On || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return null;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 != null && c.transform.IsChildOf(p2.transform))
		{
			isP2 = true;
			return p2;
		}
		HeroController p1 = Coop.P1Hero();
		return p1 != null && c.transform.IsChildOf(p1.transform) ? p1 : null;
	}

	private static bool IgnoreP2(SlideSurface s, bool isP2)
	{
		if (!isP2)
		{
			return false;
		}
		// With Fixes.SlideP2Own, P2 slides on the surface's twin: the original never takes her.
		if (OwnOn && EnsureTwin(s))
		{
			return true;
		}
		if (p1Down())
		{
			return false;
		}
		CheckScene();
		if (logged.Add(s.GetInstanceID()))
		{
			Plugin.Log.LogInfo($"[Slide] '{s.name}' ignores P2 (P1 is up: P2 walks over slides, keeps her control)");
		}
		return true;
	}

	// ---- Original surfaces (P1's; P2's too when the twin is off and P1 is down) ----

	internal static bool Enter(SlideSurface s, Collider2D c, out int state)
	{
		state = 0;
		if (originalOf.Count > 0 && originalOf.TryGetValue(s.GetInstanceID(), out SlideSurface orig))
		{
			return TwinTrigger(s, orig, c, 0, ref state);
		}
		HeroController hero = HeroOf(c, out bool isP2);
		if (hero == null)
		{
			return true;
		}
		if (IgnoreP2(s, isP2))
		{
			return false;
		}
		// The original overwrites hc even mid-slide; then FixedUpdate/Cancel drive and release the wrong hero.
		// Covers P1 getting up next to P2 while P2 slides (P2 slid while P1 was down).
		HeroController hc = hcRef(s);
		return !(attachedRef(s) && hc != null && hc != hero);
	}

	internal static bool Stay(SlideSurface s, Collider2D c, out int state)
	{
		state = 0;
		if (originalOf.Count > 0 && originalOf.TryGetValue(s.GetInstanceID(), out SlideSurface orig))
		{
			return TwinTrigger(s, orig, c, 1, ref state);
		}
		HeroController hero = HeroOf(c, out bool isP2);
		if (hero == null)
		{
			return true;
		}
		if (IgnoreP2(s, isP2))
		{
			return false;
		}
		// Stay acts on the stored hc/body, which may be the other player (the last one to enter). Re-run Enter for this
		// collider so hc and body match it; Enter calls Stay itself, which then passes here. Only for the hero's own
		// collider: for a child collider Enter's GetComponent<HeroController>() would set hc to null.
		if (!attachedRef(s) && hcRef(s) != hero && c.transform == hero.transform)
		{
			enter(s, c);
			return false;
		}
		return true;
	}

	internal static bool Exit(SlideSurface s, Collider2D c, out int state)
	{
		state = 0;
		if (originalOf.Count > 0 && originalOf.TryGetValue(s.GetInstanceID(), out SlideSurface orig))
		{
			return TwinTrigger(s, orig, c, 2, ref state);
		}
		HeroController hero = HeroOf(c, out _);
		if (hero == null)
		{
			return true;
		}
		// The inside flag (and the static count behind SlideSurface.IsHeroInside) belongs to hc: only hc's exit clears it.
		HeroController hc = hcRef(s);
		return hc == null || hc == hero;
	}

	// True while a slide surface is carrying P1. Called from the mod's cutscene check only when P1 has no control.
	internal static bool P1Sliding(HeroController p1)
	{
		if (p1 == null || !On || !Look())
		{
			return false;
		}
		for (int i = 0; i < surfaces.Count; i++)
		{
			SlideSurface s = surfaces[i];
			if (s != null && attachedRef(s) && hcRef(s) == p1)
			{
				CheckScene();
				if (!followLogged)
				{
					followLogged = true;
					Plugin.Log.LogInfo($"[Slide] P1 slides on '{s.name}': the mod's cutscene follow is held off, P2 keeps her control and stays where she is");
				}
				return true;
			}
		}
		return false;
	}

	// For P2Held (the mod's stuck watchdog): the slide P2 is attached to, or null. Any surface (twin, or an original
	// carrying P2 while P1 is down).
	internal static string P2SlideName(HeroController p2)
	{
		if (p2 == null || !On || !Look())
		{
			return null;
		}
		for (int i = 0; i < surfaces.Count; i++)
		{
			SlideSurface s = surfaces[i];
			if (s != null && attachedRef(s) && hcRef(s) == p2 && s.isActiveAndEnabled)
			{
				return s.name;
			}
		}
		return null;
	}

	// ---- P2 twins ----

	private const int InTwinBit = 1, EnteredBit = 2, WasAttachedBit = 4, WasFreeBit = 8;

	// Twin instance id -> original; original instance id -> twin. Originals whose twin could not be made.
	private static readonly Dictionary<int, SlideSurface> originalOf = new Dictionary<int, SlideSurface>();
	private static readonly Dictionary<int, SlideSurface> twinOf = new Dictionary<int, SlideSurface>();
	private static readonly HashSet<int> twinFailed = new HashSet<int>();
	private static readonly List<int> deadKeys = new List<int>();
	private static GameObject holder;

	// > 0 while a twin's code runs: its CameraTarget.SetSliding calls are dropped (P1's camera state).
	internal static int InTwin;

	// Hero the per-hero statics answer for when the caller is not hero code (BreakableTriggerBreak); null: context hero.
	internal static HeroController AskFor;

	private static bool EnsureTwin(SlideSurface s)
	{
		int id = s.GetInstanceID();
		if (twinOf.TryGetValue(id, out SlideSurface t))
		{
			if (t != null)
			{
				return true;
			}
			twinOf.Remove(id);
		}
		if (twinFailed.Contains(id))
		{
			return false;
		}
		try
		{
			t = MakeTwin(s);
		}
		catch (Exception e)
		{
			twinFailed.Add(id);
			Plugin.Log.LogWarning($"[Slide] '{s.name}': P2 copy could not be made, the slide keeps ignoring P2 while P1 is up: {e}");
			return false;
		}
		twinOf[id] = t;
		originalOf[t.GetInstanceID()] = s;
		return true;
	}

	private static SlideSurface MakeTwin(SlideSurface s)
	{
		GameObject src = s.gameObject;
		if (holder == null)
		{
			holder = new GameObject("SlideFix twin holder");
			holder.SetActive(false);
			UnityEngine.Object.DontDestroyOnLoad(holder);
		}
		int index = Array.IndexOf(src.GetComponents<SlideSurface>(), s);
		// Cloned under an inactive parent: no Awake/OnEnable runs before the copy is stripped.
		GameObject go = UnityEngine.Object.Instantiate(src, holder.transform, false);
		try
		{
			go.name = src.name + " (P2)";
			SlideSurface t = go.GetComponents<SlideSurface>()[index];
			string stripped = Strip(go, t);
			cameraLeadingRef(t) = false;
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
			// Active now (Awake: fresh EventRegisters for HERO DAMAGED/FSM CANCEL; OnEnable: in _slideSurfaces).
			// Start may come after the first trigger message: take the original's singletons now.
			ihRef(t) = ihRef(s);
			cameraTargetRef(t) = cameraTargetRef(s);
			Collider2D own = null;
			foreach (Collider2D c in go.GetComponents<Collider2D>())
			{
				if (c != null && c.enabled && c.isTrigger)
				{
					own = c;
					break;
				}
			}
			selfColliderRef(t) = own ?? throw new InvalidOperationException("no trigger collider on the surface object");
			Plugin.Log.LogInfo($"[Slide] '{src.name}': P2 copy made for P2's own slides ({stripped}); the original serves only P1, the copy only P2 in P2 context");
			return t;
		}
		catch
		{
			UnityEngine.Object.Destroy(go);
			throw;
		}
	}

	// Leaves on the copy only what the slide itself uses: the SlideSurface, the root's trigger collider, the slide
	// particles / jump effect subtrees it references, and its loop audio source. Everything else is destroyed
	// (scripts: FSMs, saved-state, sprites, the original's EventRegisters) or switched off (renderers, colliders,
	// audio, other built-in behaviours). Effects referenced outside the object stay shared with the original.
	private static string Strip(GameObject go, SlideSurface t)
	{
		Transform root = go.transform;
		var keep = new List<Transform>();
		int shared = 0;
		void Mark(Component c)
		{
			if (c == null)
			{
				return;
			}
			if (c.transform.IsChildOf(root) && c.transform != root)
			{
				keep.Add(c.transform);
			}
			else if (!c.transform.IsChildOf(root))
			{
				shared++;
			}
		}
		GameObject jump = jumpEffectRef(t);
		if (jump != null)
		{
			Mark(jump.transform);
		}
		if (particlesField.GetValue(t) is Array particles)
		{
			foreach (object p in particles)
			{
				Mark(p as Component);
			}
		}
		AudioSource loop = loopSourceRef(t);
		if (loop != null && !loop.transform.IsChildOf(root))
		{
			shared++;
		}
		bool Kept(Transform x)
		{
			for (int i = 0; i < keep.Count; i++)
			{
				if (x.IsChildOf(keep[i]))
				{
					return true;
				}
			}
			return false;
		}
		int scripts = 0, off = 0;
		// A few passes: a script another one requires can only go after it.
		for (int pass = 0; pass < 3; pass++)
		{
			bool left = false;
			MonoBehaviour[] mbs = go.GetComponentsInChildren<MonoBehaviour>(true);
			for (int i = mbs.Length - 1; i >= 0; i--)
			{
				MonoBehaviour mb = mbs[i];
				if (mb == null || mb == t || Kept(mb.transform))
				{
					continue;
				}
				UnityEngine.Object.DestroyImmediate(mb);
				if (mb != null)
				{
					left = true;
				}
				else
				{
					scripts++;
				}
			}
			if (!left)
			{
				break;
			}
		}
		foreach (Component c in go.GetComponentsInChildren<Component>(true))
		{
			if (c == null || c is Transform || c is MonoBehaviour || Kept(c.transform))
			{
				continue;
			}
			switch (c)
			{
				case Collider2D col:
					if (!(col.transform == root && col.isTrigger) && col.enabled)
					{
						col.enabled = false;
						off++;
					}
					break;
				case Renderer r:
					if (r.enabled)
					{
						r.enabled = false;
						off++;
					}
					break;
				case AudioSource a:
					if (a == loop)
					{
						a.playOnAwake = false;
					}
					else if (a.enabled)
					{
						a.enabled = false;
						off++;
					}
					break;
				case Behaviour b:
					if (b.enabled)
					{
						b.enabled = false;
						off++;
					}
					break;
			}
		}
		return $"{scripts} script(s) removed, {off} component(s) off, {keep.Count} effect(s) kept" + (shared > 0 ? $", {shared} effect(s) shared with the original" : "");
	}

	private static int Begin(SlideSurface s)
	{
		int state = attachedRef(s) ? WasAttachedBit : WasFreeBit;
		if (!Coop.InP2())
		{
			Coop.EnterP2();
			state |= EnteredBit;
		}
		InTwin++;
		return state | InTwinBit;
	}

	// Finalizer side of every patched SlideSurface entry point. No allocations unless it logs.
	internal static void Leave(SlideSurface s, int state)
	{
		if (state == 0)
		{
			return;
		}
		if ((state & InTwinBit) != 0)
		{
			InTwin--;
		}
		if ((state & EnteredBit) != 0)
		{
			Coop.ExitP2();
		}
		if (s == null)
		{
			return;
		}
		bool attached = attachedRef(s);
		if ((state & WasFreeBit) != 0 && attached)
		{
			Plugin.Log.LogInfo($"[Slide] '{OriginalName(s)}' claimed by P2: she slides on its P2 copy, in P2 context (her pad steers and jumps off)");
		}
		else if ((state & WasAttachedBit) != 0 && !attached)
		{
			Plugin.Log.LogInfo($"[Slide] '{OriginalName(s)}' released by P2 (slide ended: jump, end of the slope, or hit)");
		}
	}

	private static string OriginalName(SlideSurface twin) =>
		originalOf.TryGetValue(twin.GetInstanceID(), out SlideSurface o) && o != null ? o.name : twin.name;

	// Why the twin must not (keep) carry P2, or null.
	private static string WhyNotP2(SlideSurface orig, HeroController p2)
	{
		if (!OwnOn)
		{
			return "Fixes.SlideP2Own off";
		}
		if (orig == null || !orig.isActiveAndEnabled)
		{
			return "slide switched off";
		}
		if (p2 == null || p2Parked() || !p2.gameObject.activeInHierarchy)
		{
			return "P2 not out";
		}
		if (p2Down() || p2.cState.dead || p2.cState.hazardDeath || p2.cState.hazardRespawning)
		{
			return "P2 down or respawning";
		}
		return null;
	}

	// Trigger messages on a twin: only P2's own body, in P2 context. kind 0 enter, 1 stay, 2 exit.
	private static bool TwinTrigger(SlideSurface s, SlideSurface orig, Collider2D c, int kind, ref int state)
	{
		if (c == null || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return false;
		}
		HeroController p2 = Coop.P2Hero();
		// The game only works with the hero's own collider (Enter's GetComponent<HeroController>()); P1 never.
		if (p2 == null || c.transform != p2.transform)
		{
			return false;
		}
		if (kind == 2)
		{
			return true; // only the inside flag: no hero code
		}
		if (attachedRef(s))
		{
			return false; // Enter would only overwrite hc with the same hero; Stay returns at once
		}
		if (WhyNotP2(orig, p2) != null)
		{
			return false;
		}
		if (kind == 1 && hcRef(s) != p2)
		{
			// Re-run Enter so hc/body are P2's (it calls Stay itself); the nested call logs the claim.
			state = Begin(s) & ~(WasAttachedBit | WasFreeBit);
			enter(s, c);
			return false;
		}
		state = Begin(s);
		return true;
	}

	// Update / FixedUpdate. Originals untouched. A twin enters P2 context only when it has hero work to do.
	internal static bool Tick(SlideSurface s, bool fixedStep, out int state)
	{
		state = 0;
		if (originalOf.Count == 0 || !originalOf.TryGetValue(s.GetInstanceID(), out SlideSurface orig))
		{
			return true;
		}
		bool attached = attachedRef(s);
		if (!attached && (fixedStep || graceRef(s) <= 0f))
		{
			return true; // FixedUpdate idles; Update only clears P2's environment override
		}
		HeroController p2 = Coop.Bind() && Coop.P2Exists() && Look() ? Coop.P2Hero() : null;
		string why = p2 == null || hcRef(s) != p2 ? "P2 gone" : WhyNotP2(orig, p2);
		if (why != null)
		{
			if (attached)
			{
				CancelTwin(s, why);
			}
			else
			{
				graceRef(s) = 0f;
			}
			return false;
		}
		state = Begin(s);
		return true;
	}

	private static void CancelTwin(SlideSurface s, string why)
	{
		int state = 0;
		try
		{
			if (Coop.Bind() && Coop.P2Exists())
			{
				state = Begin(s);
			}
			cancel(s);
		}
		catch (Exception e)
		{
			attachedRef(s) = false;
			Plugin.Log.LogWarning($"[Slide] '{OriginalName(s)}': cancelling P2's slide threw ({e.Message}); copy detached");
		}
		finally
		{
			Leave(s, state & ~(WasAttachedBit | WasFreeBit));
		}
		Plugin.Log.LogInfo($"[Slide] '{OriginalName(s)}' released by P2 ({why})");
	}

	// OnHeroInterrupted (HERO DAMAGED / FSM CANCEL). The mod sends P2's FSM CANCEL to every receiver outside P1's
	// hero, and P1's HERO DAMAGED / FSM CANCEL to every receiver: each surface takes only its own hero's interrupts.
	internal static bool Interrupted(SlideSurface s, out int state)
	{
		state = 0;
		if (!OwnOn || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return true;
		}
		bool inP2 = Coop.InP2();
		if (originalOf.Count > 0 && originalOf.ContainsKey(s.GetInstanceID()))
		{
			if (!inP2)
			{
				return false;
			}
			state = Begin(s);
			return true;
		}
		if (inP2 && attachedRef(s) && hcRef(s) != Coop.P2Hero())
		{
			CheckScene();
			if (!interruptLogged)
			{
				interruptLogged = true;
				Plugin.Log.LogInfo($"[Slide] '{s.name}': an interrupt sent from P2's context (her FSM CANCEL or damage) left P1's slide alone (logged once per room)");
			}
			return false;
		}
		return true;
	}

	// HERO DAMAGED from P2 reaches only P2's own receivers (the mod's routing): end her slide here.
	internal static void HeroDamagedEvent()
	{
		if (originalOf.Count == 0 || !OwnOn || !Coop.Bind() || !Coop.P2Exists() || !Coop.InP2() || !Look())
		{
			return;
		}
		HeroController p2 = Coop.P2Hero();
		for (int i = 0; i < surfaces.Count; i++)
		{
			SlideSurface s = surfaces[i];
			if (s != null && attachedRef(s) && hcRef(s) == p2 && originalOf.ContainsKey(s.GetInstanceID()))
			{
				interrupt(s); // patched: in P2 context already, allowed
			}
		}
	}

	// IsHeroInside / IsHeroSliding / IsInJumpGracePeriod for the hero asking (HeroController code runs in its own
	// context: HeroController.instance is that hero). what: 0 inside, 1 sliding, 2 jump grace.
	internal static bool PerHero(int what, ref bool result)
	{
		if (!OwnOn || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return true;
		}
		HeroController h = AskFor != null ? AskFor : HeroController.UnsafeInstance;
		if (h == null)
		{
			return true;
		}
		for (int i = 0; i < surfaces.Count; i++)
		{
			SlideSurface s = surfaces[i];
			if (s == null || hcRef(s) != h)
			{
				continue;
			}
			if (what == 0 ? insideRef(s) : what == 1 ? attachedRef(s) : graceRef(s) > 0f)
			{
				result = true;
				return false;
			}
		}
		result = false;
		return false;
	}

	internal static HeroController HeroForAsk(Collider2D c)
	{
		if (!OwnOn)
		{
			return null;
		}
		return HeroOf(c, out _);
	}

	private static void PruneTwins()
	{
		if (originalOf.Count == 0)
		{
			return;
		}
		deadKeys.Clear();
		foreach (KeyValuePair<int, SlideSurface> kv in originalOf)
		{
			if (kv.Value == null)
			{
				deadKeys.Add(kv.Key);
			}
		}
		for (int i = 0; i < deadKeys.Count; i++)
		{
			originalOf.Remove(deadKeys[i]);
		}
		deadKeys.Clear();
		foreach (KeyValuePair<int, SlideSurface> kv in twinOf)
		{
			if (kv.Value == null)
			{
				deadKeys.Add(kv.Key);
			}
		}
		for (int i = 0; i < deadKeys.Count; i++)
		{
			twinOf.Remove(deadKeys[i]);
		}
	}

	// ---- Manual rescue: "unstick", "bring p1|p2", "move p1|p2|both X Y" in the command file, polled once per second. ----

	private static string commandPath;
	private static float nextCheck;
	private static bool tickFailed;

	internal static void Tick()
	{
		float now = Time.unscaledTime;
		if (now < nextCheck)
		{
			return;
		}
		nextCheck = now + 1f;
		try
		{
			PruneTwins();
			commandPath ??= Path.Combine(BepInEx.Paths.ConfigPath, "SilksongCoopFixes.command.txt");
			if (!File.Exists(commandPath))
			{
				return;
			}
			string text = File.ReadAllText(commandPath).Trim();
			if (text.Length == 0)
			{
				return;
			}
			File.WriteAllText(commandPath, ""); // before running it: a command that throws must not repeat every second
			int end = 0;
			while (end < text.Length && !char.IsWhiteSpace(text[end]))
			{
				end++;
			}
			string cmd = text.Substring(0, end);
			string arg = text.Substring(end).Trim();
			if (string.Equals(cmd, "unstick", StringComparison.OrdinalIgnoreCase))
			{
				Unstick();
			}
			else if (string.Equals(cmd, "bring", StringComparison.OrdinalIgnoreCase)
				&& (string.Equals(arg, "p1", StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "p2", StringComparison.OrdinalIgnoreCase)))
			{
				OutOfRoom.Bring(string.Equals(arg, "p2", StringComparison.OrdinalIgnoreCase));
			}
			else if (string.Equals(cmd, "move", StringComparison.OrdinalIgnoreCase))
			{
				OutOfRoom.MoveTo(arg);
			}
			else if (string.Equals(cmd, "warp", StringComparison.OrdinalIgnoreCase))
			{
				OutOfRoom.WarpTo(arg);
			}
			else if (string.Equals(cmd, "heal", StringComparison.OrdinalIgnoreCase))
			{
				OutOfRoom.Heal(arg);
			}
			else
			{
				Plugin.Log.LogInfo($"[Command] not understood: '{text}'");
			}
		}
		catch (Exception e)
		{
			if (!tickFailed)
			{
				tickFailed = true;
				Plugin.Log.LogWarning("[Unstick] command file check failed (logged once): " + e);
			}
		}
	}

	private static string State(HeroController h) =>
		$"{h.hero_state}/relinquished {h.controlReqlinquished}/input {h.acceptingInput}";

	private static void Unstick()
	{
		int n = 0;
		if (Look())
		{
			for (int i = surfaces.Count - 1; i >= 0; i--)
			{
				SlideSurface s = surfaces[i];
				if (s == null || !attachedRef(s))
				{
					continue;
				}
				if (originalOf.ContainsKey(s.GetInstanceID()))
				{
					CancelTwin(s, "manual unstick");
					n++;
					continue;
				}
				try
				{
					cancel(s);
					n++;
				}
				catch (Exception e)
				{
					Plugin.Log.LogWarning($"[Unstick] cancel of '{s.name}' failed: {e.Message}");
				}
			}
		}
		bool coop = Coop.Bind();
		bool hasP2 = coop && Coop.P2Exists();
		HeroController p1 = coop ? Coop.P1Hero() : HeroController.UnsafeInstance;
		HeroController p2 = hasP2 ? Coop.P2Hero() : null;
		bool skipP1 = hasP2 && !broken && p1Down();
		bool skipP2 = p2 == null || broken || p2Parked() || p2Down() || !p2.gameObject.activeInHierarchy;
		string r1 = Release(p1, skipP1, coop);
		string r2 = Release(p2, skipP2, coop);
		Plugin.Log.LogInfo($"[Unstick] manual unstick: {n} slide(s) cancelled; P1 {r1}, P2 {r2}");
	}

	// Gives control, animation control and gravity back, in the hero's own context. Down, dead or respawning heroes are left alone.
	private static string Release(HeroController h, bool skip, bool coop)
	{
		if (h == null)
		{
			return "none";
		}
		string before = State(h);
		if (skip || h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning)
		{
			return before + " (skipped: down, parked, dead or respawning)";
		}
		Action act = () =>
		{
			h.RegainControl();
			h.StartAnimationControl();
			h.AffectedByGravity(true);
		};
		if (coop)
		{
			Coop.RunAs(h, act);
		}
		else
		{
			act();
		}
		return before + " -> " + State(h);
	}
}

[HarmonyPatch(typeof(SlideSurface), "OnTriggerEnter2D")]
internal static class SlideEnterPatch
{
	private static bool Prefix(SlideSurface __instance, Collider2D collision, out int __state) => SlideFix.Enter(__instance, collision, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

[HarmonyPatch(typeof(SlideSurface), "OnTriggerStay2D")]
internal static class SlideStayPatch
{
	private static bool Prefix(SlideSurface __instance, Collider2D collision, out int __state) => SlideFix.Stay(__instance, collision, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

[HarmonyPatch(typeof(SlideSurface), "OnTriggerExit2D")]
internal static class SlideExitPatch
{
	private static bool Prefix(SlideSurface __instance, Collider2D collision, out int __state) => SlideFix.Exit(__instance, collision, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

// A P2 copy's per-frame work (steering, jump off, movement along the slope, detach) in P2 context.
[HarmonyPatch(typeof(SlideSurface), "Update")]
internal static class SlideUpdatePatch
{
	private static bool Prefix(SlideSurface __instance, out int __state) => SlideFix.Tick(__instance, false, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

[HarmonyPatch(typeof(SlideSurface), "FixedUpdate")]
internal static class SlideFixedUpdatePatch
{
	private static bool Prefix(SlideSurface __instance, out int __state) => SlideFix.Tick(__instance, true, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

[HarmonyPatch(typeof(SlideSurface), "OnHeroInterrupted")]
internal static class SlideInterruptPatch
{
	private static bool Prefix(SlideSurface __instance, out int __state) => SlideFix.Interrupted(__instance, out __state);

	private static Exception Finalizer(SlideSurface __instance, int __state, Exception __exception)
	{
		SlideFix.Leave(__instance, __state);
		return __exception;
	}
}

// P2's HERO DAMAGED never reaches a P2 copy (the mod keeps it to P2's own receivers): cancel her slide from here.
// First, before the mod's routing prefix skips the original.
[HarmonyPatch(typeof(EventRegister), "SendEvent", new Type[] { typeof(int), typeof(GameObject) })]
internal static class SlideP2DamagePatch
{
	[HarmonyPriority(Priority.First)]
	private static void Prefix(int eventNameHash)
	{
		if (eventNameHash == EventRegisterEvents.HeroDamaged)
		{
			SlideFix.HeroDamagedEvent();
		}
	}
}

// The shared camera's slide mode is P1's: a P2 copy never switches it (on attach cameraLeading is off; Cancel calls it
// unconditionally).
[HarmonyPatch(typeof(CameraTarget), nameof(CameraTarget.SetSliding))]
internal static class SlideCameraPatch
{
	private static bool Prefix() => SlideFix.InTwin == 0;
}

// The game's statics are shared by all surfaces and both heroes (wall jump, mantle, edge adjust, float/double jump
// read them): answer for the hero asking.
[HarmonyPatch(typeof(SlideSurface), nameof(SlideSurface.IsHeroInside), MethodType.Getter)]
internal static class SlideInsideGetterPatch
{
	private static bool Prefix(ref bool __result) => SlideFix.PerHero(0, ref __result);
}

[HarmonyPatch(typeof(SlideSurface), nameof(SlideSurface.IsHeroSliding), MethodType.Getter)]
internal static class SlideSlidingGetterPatch
{
	private static bool Prefix(ref bool __result) => SlideFix.PerHero(1, ref __result);
}

[HarmonyPatch(typeof(SlideSurface), nameof(SlideSurface.IsInJumpGracePeriod), MethodType.Getter)]
internal static class SlideGraceGetterPatch
{
	private static bool Prefix(ref bool __result) => SlideFix.PerHero(2, ref __result);
}

// Slide-breakable objects ask IsHeroSliding from a trigger message (P1 context): answer for the hero that touched them.
[HarmonyPatch(typeof(BreakableTriggerBreak), "OnTriggerEnter2D")]
internal static class SlideBreakablePatch
{
	private static void Prefix(Collider2D col, out HeroController __state)
	{
		__state = SlideFix.AskFor;
		SlideFix.AskFor = SlideFix.HeroForAsk(col);
	}

	private static Exception Finalizer(HeroController __state, Exception __exception)
	{
		SlideFix.AskFor = __state;
		return __exception;
	}
}

// The mod's CoopCutscene.Tick starts (and keeps) its follow while WhyNotScripted(p1, ...) returns null, i.e. while P1
// has no control. A slide is P1's own movement, not a cutscene: give it a reason, so the follow doesn't start, and a
// running one ends through the mod's own End() after its 0.2 s exit delay (gravity and control back to P2).
[HarmonyPatch]
internal static class SlideFollowHoldPatch
{
	private static MethodBase target;

	private static bool Prepare()
	{
		target = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "WhyNotScripted");
		if (target == null)
		{
			Plugin.Log.LogWarning("[Slide] CoopCutscene.WhyNotScripted not found (different mod version?): the cutscene follow still pulls P2 during slides");
		}
		return target != null;
	}

	private static MethodBase TargetMethod() => target;

	// Other fixes whose own state holds P1 without a cutscene (GlobFix: P1 trapped by a glob) set this: it returns a
	// reason, or null. Called when P1 has no control (or GameState is CUTSCENE); no allocations.
	internal static Func<HeroController, string> OtherHold;

	private static void Postfix(HeroController p1, ref string __result)
	{
		if (__result != null)
		{
			return;
		}
		if (SlideFix.P1Sliding(p1))
		{
			__result = "P1 sliding (SlideFix)";
		}
		else
		{
			__result = OtherHold?.Invoke(p1) ?? EnemyHoldFix.FollowHoldReason(p1);
		}
	}
}
