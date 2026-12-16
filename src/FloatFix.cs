// En Greymoor (agua + corrientes de aire) P1 quedó planeando con el manto ("Umbrella Float", estado que le quita
// el control) quieta en el aire, y el mod puso a P2 en "seguir la escena" a su lado: las dos flotando sin poder
// moverse. Aquí: si una jugadora lleva 3 s sin control por la FSM "Umbrella Float" y casi sin moverse, se cancela
// esa FSM y se le devuelve el control y la gravedad.
using System.Collections.Generic;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class FloatFix
{
	internal static System.Func<HeroController> P2Hero;

	private sealed class Watch
	{
		public float Since = -1f;
		public Vector2 At;
		public float DryFor;
		public float NoControlSince = -1f;
		public float NextDiag;
	}

	// Without control for 4 s while playing: log what holds her (to see why a stuck float isn't released).
	private static void Diagnose(HeroController h, string who, Watch w)
	{
		if (!h.controlReqlinquished && h.acceptingInput)
		{
			w.NoControlSince = -1f;
			return;
		}
		if (w.NoControlSince < 0f)
		{
			w.NoControlSince = Time.unscaledTime;
			return;
		}
		if (Time.unscaledTime - w.NoControlSince < 4f || Time.unscaledTime < w.NextDiag)
		{
			return;
		}
		w.NextDiag = Time.unscaledTime + 5f;
		var busy = new List<string>();
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			string st = f != null ? f.ActiveStateName : null;
			if (!string.IsNullOrEmpty(st) && st != "Idle" && st != "Init" && st != "Inactive")
			{
				busy.Add(f.FsmName + ":" + st);
			}
		}
		var rb = h.GetComponent<Rigidbody2D>();
		var water = h.GetComponent<HeroWaterController>();
		Plugin.Log.LogInfo($"[Float fix] {who} without control for {Time.unscaledTime - w.NoControlSince:F0}s: relinquished {h.controlReqlinquished}, input {h.acceptingInput}, state {h.hero_state}, "
			+ $"vel {(rb != null ? rb.linearVelocity.ToString() : "?")}, gravity {(rb != null ? rb.gravityScale : -1f)}, updraft {h.cState.inUpdraft}, in water {water?.IsInWater} (state {water?.CurrentState}), swimming {h.cState.swimming}; FSMs [{string.Join(", ", busy)}]");
	}

	internal static System.Action EnterP2, ExitP2;

	// Still "in the water" (swimming: buoyancy pushes her up to the ceiling, she swims in the air) with no water
	// region around her body for half a second: the region's exit was lost (with two players it tracks one hero).
	private static void CheckWater(HeroController h, string who, Watch w)
	{
		var water = h.GetComponent<HeroWaterController>();
		bool wet = (water != null && water.IsInWater) || h.cState.swimming;
		if (!wet)
		{
			w.DryFor = 0f;
			return;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		bool inRegion = false;
		if (body != null)
		{
			Bounds b = body.bounds;
			foreach (Collider2D c in Physics2D.OverlapBoxAll(b.center, b.size + new Vector3(0.4f, 0.6f, 0f), 0f))
			{
				if (c != null && c.GetComponentInParent<SurfaceWaterRegion>() != null)
				{
					inRegion = true;
					break;
				}
			}
		}
		if (inRegion)
		{
			w.DryFor = 0f;
			return;
		}
		w.DryFor += Time.unscaledDeltaTime;
		if (w.DryFor < 0.5f)
		{
			return;
		}
		w.DryFor = 0f;
		Plugin.Log.LogInfo($"[Float fix] {who} still swimming out of the water (in water {water?.IsInWater}, swimming {h.cState.swimming}, at {h.transform.position}); taking her out");
		bool p2 = who == "P2" && EnterP2 != null;
		if (p2) EnterP2();
		try
		{
			water?.ExitWaterRegion();
			if (h.cState.swimming) h.NotSwimming();
			h.AffectedByGravity(true);
			var rb = h.GetComponent<Rigidbody2D>();
			if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = h.DEFAULT_GRAVITY;
		}
		finally
		{
			if (p2) ExitP2();
		}
	}

	private static readonly Dictionary<HeroController, Watch> watches = new Dictionary<HeroController, Watch>();
	private static readonly List<PlayMakerFSM> fsms = new List<PlayMakerFSM>();

	internal static System.Func<InputHandler> P2Input;
	private static HeroWaterController fixedWater;

	// P2's HeroWaterController took HeroController.instance in Start(), i.e. P1: when P2 enters the water the
	// swim states, animation and control loss land on P1 (floating/"swimming" in the air, both stuck). Point it at P2.
	private static float nextWaterScan;
	private static readonly HashSet<HeroWaterController> checkedWater = new HashSet<HeroWaterController>();
	internal static string DiagCounts() => $"watches {watches.Count}, checkedWater {checkedWater.Count}";

	// Every HeroWaterController must drive the hero it belongs to. Start() takes HeroController.instance, so P2's
	// ended up driving P1: P2 touching water made P1 float/swim in the air without control. Repoint any that
	// drives another hero.
	private static void FixP2Water(HeroController p1, HeroController p2)
	{
		if (Time.unscaledTime < nextWaterScan)
		{
			return;
		}
		nextWaterScan = Time.unscaledTime + 1f;
		var t = typeof(HeroWaterController);
		var hcF = HarmonyLib.AccessTools.Field(t, "hc");
		foreach (var w in Object.FindObjectsByType<HeroWaterController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
		{
			if (w == null) continue;
			var owner = w.GetComponentInParent<HeroController>(true);
			var cur = (HeroController)hcF.GetValue(w);
			if (cur == null || owner == null)
			{
				continue; // Start() not run yet, or not on a hero
			}
			if (cur == owner)
			{
				if (checkedWater.Add(w))
				{
					Plugin.Log.LogInfo($"[Water fix] water controller on '{owner.name}' drives its own hero");
				}
				continue;
			}
			hcF.SetValue(w, owner);
			HarmonyLib.AccessTools.Field(t, "animCtrl").SetValue(w, owner.GetComponent<HeroAnimationController>());
			var vc = owner.GetVibrationCtrl();
			HarmonyLib.AccessTools.Field(t, "vc").SetValue(w, vc);
			HarmonyLib.AccessTools.Field(t, "hasVibrationController").SetValue(w, vc != null);
			var handler = (System.Action)System.Delegate.CreateDelegate(typeof(System.Action), w, HarmonyLib.AccessTools.Method(t, "OnTakenDamage"));
			cur.OnTakenDamage -= handler;
			owner.OnTakenDamage += handler;
			checkedWater.Add(w);
			Plugin.Log.LogInfo($"[Water fix] water controller on '{owner.name}' was driving '{cur.name}'; now drives its own hero");
		}
	}

	public static void Tick()
	{
		FixP2Water(HeroController.UnsafeInstance, P2Hero != null ? P2Hero() : null);
		if (GameManager.instance == null || GameManager.instance.GameState != GlobalEnums.GameState.PLAYING)
		{
			foreach (var w in watches.Values) { w.Since = -1f; w.DryFor = 0f; }
			return;
		}
		Check(HeroController.UnsafeInstance, "P1");
		Check(P2Hero != null ? P2Hero() : null, "P2");
	}

	private static void Check(HeroController h, string who)
	{
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			return;
		}
		if (!watches.TryGetValue(h, out Watch w))
		{
			w = new Watch();
			watches[h] = w;
		}
		CheckWater(h, who, w);
		Diagnose(h, who, w);
		PlayMakerFSM umbrella = null;
		h.GetComponents(fsms); // into a reused list: GetComponents<T>() makes a new array per hero per frame
		foreach (PlayMakerFSM f in fsms)
		{
			if (f != null && f.FsmName == "Umbrella Float")
			{
				umbrella = f;
			}
		}
		fsms.Clear();
		string state = umbrella != null ? umbrella.ActiveStateName : "";
		var rbv = h.GetComponent<Rigidbody2D>();
		bool still = rbv == null || rbv.linearVelocity.sqrMagnitude < 0.25f;
		bool stuck = umbrella != null && still && !h.cState.inUpdraft && h.controlReqlinquished && !h.cState.dead && !h.cState.hazardDeath && !h.cState.transitioning
			&& !string.IsNullOrEmpty(state) && state != "Idle" && state != "Init";
		Vector2 pos = h.transform.position;
		if (!stuck)
		{
			w.Since = -1f;
			return;
		}
		if (w.Since < 0f || Vector2.Distance(pos, w.At) > 2f)
		{
			// Started, or still really moving (a wind current carrying her): count from here.
			w.Since = Time.unscaledTime;
			w.At = pos;
			return;
		}
		if (Time.unscaledTime - w.Since < 3f)
		{
			return;
		}
		w.Since = -1f;
		Plugin.Log.LogInfo($"[Float fix] {who} stuck floating for 3s (FSM 'Umbrella Float' state '{state}', at {pos}, gravity {h.GetComponent<Rigidbody2D>()?.gravityScale}); cancelling it and giving control back");
		umbrella.SendEvent("FSM CANCEL");
		h.RegainControl();
		if (!h.acceptingInput)
		{
			h.AcceptInput();
		}
		h.AffectedByGravity(true);
		var rb = h.GetComponent<Rigidbody2D>();
		if (rb != null && rb.gravityScale <= Mathf.Epsilon)
		{
			rb.gravityScale = h.DEFAULT_GRAVITY;
		}
		h.StartAnimationControl();
	}
}
