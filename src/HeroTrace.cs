// Solo diagnóstico: quién le quita a una heroína el choque con el terreno, la gravedad o el control.
//
// Coral_03 / Coral_11 / Coral_02 (2026-12-19): P1 perdió el choque con el terreno ("[Hazard fix] P1 stuck inside the
// terrain" en el aire, luego cayó bajo el cuarto) y el log no decía quién lo hizo. Dato de Claudio: justo antes la
// SEGUNDA jugadora había abierto el mapa. En s19 las dos primeras veces (Coral_03, t≈796 y t≈805) P2 abrió el MAPA
// RÁPIDO ('Map Control' de P2) unos segundos antes; el mapa grande/inventario no se abrió.
//
// Con [Debug] HeroPhysicsTrace (por defecto encendido; los parches se aplican al arrancar el juego):
//  1. Cada frame (LateUpdate) se compara una foto pequeña del cuerpo y del control de P1 y de P2 (si no está aparcada)
//     con la del frame anterior; sin cambios no se reserva memoria. Cada cambio es una línea "[Trace]": los raros
//     (tipo de cuerpo, simulated, capas excluidas/incluidas, restricciones, colisionador, capa, choque capa-terreno,
//     teletransporte de más de 6 unidades) van al log en vivo; los frecuentes (hero_state, acceptingInput, control,
//     gravedad 0, padre, transición...) solo al anillo.
//  2. Culpables: prefijos en los métodos de HeroController (gravedad, control, animación, padre, noclip) y en las
//     acciones de PlayMaker que tocan cuerpo/colisionador/gravedad/capa, con la FSM que lo hace (o 4 marcos de pila si
//     no es una FSM). En vivo solo si es sospechoso: cambio raro, con un menú/mapa abierto (o recién cerrado), desde
//     la FSM de la OTRA heroína, en el contexto de la otra, o desde una FSM de la escena estando ella en el aire.
//     El resto va al anillo. El RelinquishControl/RegainControl de P2 ya lo registra el mod ("[P2 control]").
//  3. Menús: quién abre/cierra el mapa rápido, el inventario/mapa grande o la pausa, con el contexto, gm.hero_ctrl y
//     el estado de las dos heroínas.
//  4. Con problemas ([Out of room], [Buried], [Hazard fix] stuck, o síntomas propios: sin choque con el terreno 1.5 s,
//     colgada en el aire sin gravedad 3 s) se vuelca el anillo: los últimos 40 eventos notables y 40 rutinarios.
// Tope en vivo: 10 líneas por minuto (y una por clave cada 10 s; los menús y los síntomas no cuentan); lo demás, al anillo.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class HeroTrace
{
	internal static ConfigEntry<bool> Enabled; // [Debug] HeroPhysicsTrace

	// Prepare of the patches: runs when Plugin.Awake patches, after Enabled is bound.
	internal static bool Wanted() => Enabled != null && Enabled.Value;

	private const int TerrainLayer = 8;

	private static bool bound, bindFailed;
	private static Func<bool> p2Parked, p2Menu;
	private static AccessTools.FieldRef<HeroController, Collider2D> col2d;

	internal static bool Bind()
	{
		if (bound) return true;
		if (bindFailed || !Coop.Bind()) return false;
		try
		{
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			bound = true;
		}
		catch (Exception e)
		{
			bindFailed = true;
			Plugin.Log.LogWarning("[Trace] SilksongCoop internals not found, hero trace off: " + e.Message);
			return false;
		}
		try
		{
			// True from P2's inventory press until the mod sees the inventory closed: who opened the inventory.
			p2Menu = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopBench"), "P2Menu"));
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] CoopBench.P2Menu not found, inventory opener shown as P1: " + e.Message);
		}
		try
		{
			col2d = AccessTools.FieldRefAccess<HeroController, Collider2D>("col2d");
		}
		catch
		{
			col2d = null;
		}
		return true;
	}

	private static bool Active => Wanted() && Bind() && Coop.P2Exists();

	private static Collider2D Col(HeroController h) => col2d != null ? col2d(h) : h.GetComponent<Collider2D>();

	private static HeroController P2OrNull() => Coop.P2Exists() && !p2Parked() ? Coop.P2Hero() : null;

	// "P1" / "P2" for a hero, null for anything else.
	internal static string Who(HeroController h)
	{
		if ((object)h == null) return null;
		if ((object)h == Coop.P1Hero()) return "P1";
		if (Coop.P2Exists() && (object)h == Coop.P2Hero()) return "P2";
		return null;
	}

	internal static string Label(HeroController h) => Who(h) ?? (h != null ? "?" : "none");

	private static string Ctx() => Coop.InP2() ? "P2" : "P1";

	private static int sceneHandle = int.MinValue;
	private static string sceneName = "?";

	// Scene.name allocates on every read: only when the handle changes.
	private static string Scene()
	{
		var s = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
		if (s.handle != sceneHandle)
		{
			sceneHandle = s.handle;
			sceneName = s.name;
		}
		return sceneName;
	}

	// The hero an FSM sits on ("P1"/"P2"), null for a scene FSM.
	private static string OwnerWho(Fsm f)
	{
		GameObject go = f != null ? f.GameObject : null;
		if (go == null) return null;
		Transform t = go.transform;
		HeroController p1 = Coop.P1Hero();
		if (p1 != null && t.IsChildOf(p1.transform)) return "P1";
		HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		if (p2 != null && t.IsChildOf(p2.transform)) return "P2";
		return null;
	}

	private static string FsmText(Fsm f, string state)
	{
		if (f == null) return "none";
		GameObject go = f.GameObject;
		string owner = OwnerWho(f);
		return $"'{(go != null ? go.name : "?")}/{f.Name}' state '{state ?? "?"}'" + (owner != null ? $" (on {owner})" : " (scene)");
	}

	private static string ExecutingFsmText()
	{
		Fsm f = FsmExecutionStack.ExecutingFsm;
		return f != null ? FsmText(f, FsmExecutionStack.ExecutingStateName) : "none";
	}

	private static string P(Vector2 v) => $"({v.x:0.00}, {v.y:0.00})";

	// The common tail of a line.
	private static string Where(HeroController h, bool withFsm)
	{
		GameManager gm = GameManager.instance;
		Vector2 p = h != null ? (Vector2)h.transform.position : Vector2.zero;
		return $" at {P(p)} in '{Scene()}'; game {(gm != null ? gm.GameState.ToString() : "?")}, paused {(gm != null && gm.isPaused)}, timeScale {Time.timeScale:0.##}, "
			+ $"context {Ctx()}" + (withFsm ? $", executing FSM {ExecutingFsmText()}" : "") + $"; t {Time.unscaledTime:0.00}";
	}

	private static string MaskText(int m)
	{
		if (m == 0) return "0";
		var sb = new StringBuilder();
		sb.Append(m).Append(" [");
		bool first = true;
		for (int i = 0; i < 32; i++)
		{
			if ((m & (1 << i)) == 0) continue;
			if (!first) sb.Append(',');
			first = false;
			string n = LayerMask.LayerToName(i);
			sb.Append(string.IsNullOrEmpty(n) ? i.ToString() : n);
		}
		return sb.Append(']').ToString();
	}

	private static string LayerText(int l)
	{
		string n = LayerMask.LayerToName(l);
		return string.IsNullOrEmpty(n) ? l.ToString() : $"{l} {n}";
	}

	// Short state of a hero for the menu and dump lines.
	private static string Brief(HeroController h, bool parked = false)
	{
		if (parked) return "parked";
		if (h == null) return "absent";
		Rigidbody2D rb = h.Body;
		Collider2D c = Col(h);
		HeroControllerStates cs = h.cState;
		Vector2 v = rb != null ? rb.linearVelocity : Vector2.zero;
		string col = c == null ? "?" : !c.enabled ? "OFF" : c.isTrigger ? "trigger" : "on";
		return $"{P(h.transform.position)} vel ({v.x:0.0}, {v.y:0.0}) {(cs.onGround ? "on ground" : "airborne")}, gravity {(rb != null ? rb.gravityScale : -1f):0.##}, "
			+ $"collider {col}, body {(rb != null ? rb.bodyType.ToString() : "?")}, relinquished {h.controlReqlinquished}, input {h.acceptingInput}, state {h.hero_state}";
	}

	// ---- Output: live lines, the ring ----

	private sealed class Ring
	{
		private readonly string[] lines;
		private readonly int[] seqs;
		private int next, count;

		public Ring(int n)
		{
			lines = new string[n];
			seqs = new int[n];
		}

		public void Add(string s, int seq)
		{
			lines[next] = s;
			seqs[next] = seq;
			next = (next + 1) % lines.Length;
			if (count < lines.Length) count++;
		}

		public void CopyTo(List<KeyValuePair<int, string>> to)
		{
			for (int i = 0; i < count; i++)
			{
				int k = (next - count + i + lines.Length) % lines.Length;
				to.Add(new KeyValuePair<int, string>(seqs[k], lines[k]));
			}
		}
	}

	private static int seq;
	private static readonly Ring notable = new Ring(40), routine = new Ring(40);

	private const int LivePerMinute = 10;
	private static float liveWindowStart = -100f;
	private static int liveInWindow;
	private static bool quietLogged;
	private static readonly Dictionary<string, float> nextLiveByKey = new Dictionary<string, float>();

	private static bool AllowLive(string key)
	{
		float now = Time.unscaledTime;
		if (now - liveWindowStart >= 60f)
		{
			liveWindowStart = now;
			liveInWindow = 0;
			quietLogged = false;
		}
		if (key == null)
		{
			return true; // menu events and once-per-episode symptoms: always, outside the budget
		}
		if (nextLiveByKey.TryGetValue(key, out float t) && now < t)
		{
			return false;
		}
		if (liveInWindow >= LivePerMinute)
		{
			if (!quietLogged)
			{
				quietLogged = true;
				Plugin.Log.LogInfo($"[Trace] more than {LivePerMinute} live trace lines this minute: the rest goes to the ring only (dumped on trouble)");
			}
			return false;
		}
		liveInWindow++;
		nextLiveByKey[key] = now + 10f;
		return true;
	}

	// live: wanted in the log now (subject to the budget); notable: kept in the notable ring (else the routine one).
	private static void Emit(string line, bool live, bool isNotable, string key)
	{
		int s = ++seq;
		if (live && AllowLive(key))
		{
			Plugin.Log.LogInfo(line);
		}
		(live || isNotable ? notable : routine).Add(line, s);
	}

	private static float nextDump;

	// On trouble: the last trace events, oldest first, in one log entry.
	internal static void Dump(string reason)
	{
		try
		{
			if (!Wanted() || !bound) return;
			float now = Time.unscaledTime;
			if (now < nextDump) return;
			nextDump = now + 10f;
			var all = new List<KeyValuePair<int, string>>(80);
			notable.CopyTo(all);
			routine.CopyTo(all);
			all.Sort((a, b) => a.Key.CompareTo(b.Key));
			HeroController p1 = Coop.P1Hero();
			bool parked = Coop.P2Exists() && p2Parked();
			HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
			var sb = new StringBuilder();
			sb.Append($"[Trace dump] after {reason}: {all.Count} trace event(s) (last 40 notable + last 40 routine), oldest first; now P1 {Brief(p1)} | P2 {Brief(p2, parked)}; t {now:0.00}");
			foreach (var kv in all)
			{
				sb.Append("\n  ").Append(kv.Value);
			}
			Plugin.Log.LogInfo(sb.ToString());
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] dump failed: " + e.Message);
		}
	}

	// ---- Body snapshot ----

	internal struct Phys
	{
		public bool ok;
		public RigidbodyType2D body; // isKinematic is bodyType == Kinematic: not kept twice
		public bool sim, grav0;
		public int rbEx, rbIn;
		public RigidbodyConstraints2D cons;
		public bool hasCol, colOn, colTrig;
		public int colEx, colIn;
		public int layer;
		public bool ignTerrain; // Physics2D.IgnoreLayerCollision(hero layer, Terrain)
		public Transform parent;
	}

	internal struct PhysPair
	{
		public Phys p1, p2;
		public bool ok;
	}

	private static void Read(HeroController h, out Phys p)
	{
		p = default;
		if ((object)h == null || h == null) return;
		Rigidbody2D rb = h.Body;
		if (rb != null)
		{
			p.body = rb.bodyType;
			p.sim = rb.simulated;
			p.grav0 = rb.gravityScale <= Mathf.Epsilon;
			p.rbEx = rb.excludeLayers.value;
			p.rbIn = rb.includeLayers.value;
			p.cons = rb.constraints;
		}
		Collider2D c = Col(h);
		if (c != null)
		{
			p.hasCol = true;
			p.colOn = c.enabled;
			p.colTrig = c.isTrigger;
			p.colEx = c.excludeLayers.value;
			p.colIn = c.includeLayers.value;
		}
		p.layer = h.gameObject.layer;
		p.ignTerrain = Physics2D.GetIgnoreLayerCollision(p.layer, TerrainLayer);
		p.parent = h.transform.parent;
		p.ok = true;
	}

	private static string Name(Transform t) => t != null ? $"'{t.name}'" : "none";

	// The differences a -> b as text (null if none); rare: anything other than gravity 0 / parent.
	private static string DiffPhys(in Phys a, in Phys b, out bool rare)
	{
		rare = false;
		if (!a.ok || !b.ok) return null;
		StringBuilder sb = null;
		bool r = false;
		void Add(string s, bool isRare)
		{
			sb ??= new StringBuilder();
			if (sb.Length > 0) sb.Append("; ");
			sb.Append(s);
			r |= isRare;
		}
		if (a.body != b.body) Add($"body {a.body} -> {b.body}", true);
		if (a.sim != b.sim) Add($"simulated {a.sim} -> {b.sim}", true);
		if (a.grav0 != b.grav0) Add(b.grav0 ? "gravity -> 0" : "gravity 0 -> on", false);
		if (a.rbEx != b.rbEx) Add($"body excludeLayers {MaskText(a.rbEx)} -> {MaskText(b.rbEx)}", true);
		if (a.rbIn != b.rbIn) Add($"body includeLayers {MaskText(a.rbIn)} -> {MaskText(b.rbIn)}", true);
		if (a.cons != b.cons) Add($"constraints {a.cons} -> {b.cons}", true);
		if (a.colOn != b.colOn) Add($"collider enabled {a.colOn} -> {b.colOn}", true);
		if (a.colTrig != b.colTrig) Add($"collider isTrigger {a.colTrig} -> {b.colTrig}", true);
		if (a.colEx != b.colEx) Add($"collider excludeLayers {MaskText(a.colEx)} -> {MaskText(b.colEx)}", true);
		if (a.colIn != b.colIn) Add($"collider includeLayers {MaskText(a.colIn)} -> {MaskText(b.colIn)}", true);
		if (a.layer != b.layer) Add($"layer {LayerText(a.layer)} -> {LayerText(b.layer)}", true);
		if (a.ignTerrain != b.ignTerrain) Add($"layer-vs-Terrain collision ignored {a.ignTerrain} -> {b.ignTerrain}", true);
		if ((object)a.parent != b.parent) Add($"parent {Name(a.parent)} -> {Name(b.parent)}", false);
		rare = r;
		return sb?.ToString();
	}

	// Why the hero can't touch the terrain right now (null if she can).
	private static string NoTerrain(in Phys p)
	{
		if (!p.ok) return null;
		if (!p.sim) return "body not simulated";
		if (p.hasCol && !p.colOn) return "collider disabled";
		if (p.hasCol && p.colTrig) return "collider is a trigger";
		if ((p.rbEx & (1 << TerrainLayer)) != 0) return "body excludes Terrain";
		if (p.hasCol && (p.colEx & (1 << TerrainLayer)) != 0) return "collider excludes Terrain";
		if (p.ignTerrain) return "hero layer ignores Terrain";
		return null;
	}

	// ---- 1. Per-frame change tracer ----

	private sealed class Slot
	{
		public HeroController hero;
		public bool valid;
		public Phys phys;
		public bool relinq, input, transitioning, hazDeath, hazResp, dead, paused, inPos;
		public HeroTransitionState trans;
		public ActorStates hstate;
		public Vector2 pos;
		public float noTerrainFor, hangFor;
		public bool noTerrainLogged, hangLogged;
	}

	private static readonly Slot s1 = new Slot(), s2 = new Slot();

	internal static void LateTick()
	{
		if (!Active)
		{
			s1.valid = false;
			s2.valid = false;
			return;
		}
		Tick(s1, Coop.P1Hero(), "P1");
		Tick(s2, P2OrNull(), "P2");
	}

	private static void Change(HeroController h, string who, string what, string from, string to, bool live, bool isNotable)
	{
		Emit($"[Trace] {who} {what}: {from} -> {to}{Where(h, true)}", live, isNotable, who + " " + what);
	}

	private static void Tick(Slot s, HeroController h, string who)
	{
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			s.valid = false;
			return;
		}
		Read(h, out Phys p);
		HeroControllerStates cs = h.cState;
		Vector2 pos = h.transform.position;
		if (!s.valid || (object)s.hero != h)
		{
			s.hero = h;
			s.valid = true;
			s.noTerrainFor = s.hangFor = 0f;
			s.noTerrainLogged = s.hangLogged = false;
			Store(s, h, in p, cs, pos);
			return;
		}
		Phys o = s.phys;
		// Rare: live. Frequent: ring only.
		if (o.body != p.body) Change(h, who, "body type", o.body.ToString(), p.body.ToString(), true, true);
		if (o.sim != p.sim) Change(h, who, "body simulated", o.sim.ToString(), p.sim.ToString(), true, true);
		if (o.rbEx != p.rbEx) Change(h, who, "body excludeLayers", MaskText(o.rbEx), MaskText(p.rbEx), true, true);
		if (o.rbIn != p.rbIn) Change(h, who, "body includeLayers", MaskText(o.rbIn), MaskText(p.rbIn), true, true);
		if (o.cons != p.cons) Change(h, who, "body constraints", o.cons.ToString(), p.cons.ToString(), true, true);
		if (o.colOn != p.colOn) Change(h, who, "collider enabled", o.colOn.ToString(), p.colOn.ToString(), true, true);
		if (o.colTrig != p.colTrig) Change(h, who, "collider isTrigger", o.colTrig.ToString(), p.colTrig.ToString(), true, true);
		if (o.colEx != p.colEx) Change(h, who, "collider excludeLayers", MaskText(o.colEx), MaskText(p.colEx), true, true);
		if (o.colIn != p.colIn) Change(h, who, "collider includeLayers", MaskText(o.colIn), MaskText(p.colIn), true, true);
		if (o.layer != p.layer) Change(h, who, "layer", LayerText(o.layer), LayerText(p.layer), true, true);
		if (o.ignTerrain != p.ignTerrain) Change(h, who, "layer-vs-Terrain collision ignored", o.ignTerrain.ToString(), p.ignTerrain.ToString(), true, true);
		if (o.grav0 != p.grav0) Change(h, who, "gravity", o.grav0 ? "0" : "on", p.grav0 ? "0" : "on", false, false);
		if ((object)o.parent != p.parent) Change(h, who, "parent", Name(o.parent), Name(p.parent), false, false);
		if (s.relinq != h.controlReqlinquished) Change(h, who, "controlReqlinquished", s.relinq.ToString(), h.controlReqlinquished.ToString(), false, false);
		if (s.input != h.acceptingInput) Change(h, who, "acceptingInput", s.input.ToString(), h.acceptingInput.ToString(), false, false);
		if (s.hstate != h.hero_state) Change(h, who, "hero_state", s.hstate.ToString(), h.hero_state.ToString(), false, false);
		if (s.trans != h.transitionState) Change(h, who, "transitionState", s.trans.ToString(), h.transitionState.ToString(), false, false);
		if (s.inPos != h.isHeroInPosition) Change(h, who, "isHeroInPosition", s.inPos.ToString(), h.isHeroInPosition.ToString(), false, false);
		if (s.transitioning != cs.transitioning) Change(h, who, "cState.transitioning", s.transitioning.ToString(), cs.transitioning.ToString(), false, false);
		if (s.hazDeath != cs.hazardDeath) Change(h, who, "cState.hazardDeath", s.hazDeath.ToString(), cs.hazardDeath.ToString(), false, true);
		if (s.hazResp != cs.hazardRespawning) Change(h, who, "cState.hazardRespawning", s.hazResp.ToString(), cs.hazardRespawning.ToString(), false, true);
		if (s.dead != cs.dead) Change(h, who, "cState.dead", s.dead.ToString(), cs.dead.ToString(), false, true);
		if (s.paused != cs.isPaused) Change(h, who, "cState.isPaused", s.paused.ToString(), cs.isPaused.ToString(), false, false);
		if ((pos - s.pos).sqrMagnitude > 36f)
		{
			// The mod logs its own P2 teleports; a P1 jump outside a transition or respawn is worth a live line.
			bool live = who == "P1" && !cs.transitioning && !cs.hazardRespawning && !s.transitioning && !s.hazResp;
			Emit($"[Trace] {who} teleport: {P(s.pos)} -> {P(pos)} ({Vector2.Distance(s.pos, pos):0.0} units in one frame){Where(h, true)}", live, true, who + " teleport");
		}
		Symptoms(s, h, who, in p, cs);
		Store(s, h, in p, cs, pos);
	}

	private static void Store(Slot s, HeroController h, in Phys p, HeroControllerStates cs, Vector2 pos)
	{
		s.phys = p;
		s.relinq = h.controlReqlinquished;
		s.input = h.acceptingInput;
		s.hstate = h.hero_state;
		s.trans = h.transitionState;
		s.inPos = h.isHeroInPosition;
		s.transitioning = cs.transitioning;
		s.hazDeath = cs.hazardDeath;
		s.hazResp = cs.hazardRespawning;
		s.dead = cs.dead;
		s.paused = cs.isPaused;
		s.pos = pos;
	}

	// No terrain collision for 1.5 s, or hanging in the air without gravity for 3 s, with the game running: one live line
	// per episode and a dump of the ring.
	private static void Symptoms(Slot s, HeroController h, string who, in Phys p, HeroControllerStates cs)
	{
		GameManager gm = GameManager.instance;
		bool running = gm != null && gm.GameState == GameState.PLAYING && !gm.isPaused && Time.timeScale > 0.01f
			&& !cs.transitioning && !cs.dead && !cs.hazardDeath && !cs.hazardRespawning;
		float dt = Time.unscaledDeltaTime;
		string why = running ? NoTerrain(in p) : null;
		if (why == null)
		{
			s.noTerrainFor = 0f;
			s.noTerrainLogged = false;
		}
		else if ((s.noTerrainFor += dt) >= 1.5f && !s.noTerrainLogged)
		{
			s.noTerrainLogged = true;
			Emit($"[Trace] {who} has had no terrain collision for {s.noTerrainFor:0.0} s ({why}); {Brief(h)}{Where(h, false)}", true, true, null);
			Dump($"[Trace] {who} without terrain collision");
		}
		Rigidbody2D rb = h.Body;
		bool hang = running && p.grav0 && !cs.onGround && !cs.touchingWall && !cs.wallClinging && !cs.wallSliding
			&& rb != null && rb.linearVelocity.sqrMagnitude < 0.25f;
		if (!hang)
		{
			s.hangFor = 0f;
			s.hangLogged = false;
		}
		else if ((s.hangFor += dt) >= 3f && !s.hangLogged)
		{
			s.hangLogged = true;
			Emit($"[Trace] {who} has hung in the air with gravity 0 and no speed for {s.hangFor:0.0} s; {Brief(h)}{Where(h, false)}", true, true, null);
			Dump($"[Trace] {who} hanging in the air");
		}
	}

	// ---- 2. Culprits ----

	private static int stackSecond = -1, stacksThisSecond;

	// Top 4 managed frames above the patched method (our own trace frames skipped), at most 4 stacks a second.
	private static string Stack()
	{
		int sec = (int)Time.unscaledTime;
		if (sec != stackSecond)
		{
			stackSecond = sec;
			stacksThisSecond = 0;
		}
		if (++stacksThisSecond > 4) return "(stack skipped: too many this second)";
		var st = new System.Diagnostics.StackTrace(1, false);
		var sb = new StringBuilder();
		int n = 0;
		for (int i = 0; i < st.FrameCount && n < 4; i++)
		{
			MethodBase m = st.GetFrame(i)?.GetMethod();
			if (m == null) continue;
			Type t = m.DeclaringType;
			if (t != null && t.Name.StartsWith("HeroTrace", StringComparison.Ordinal)) continue;
			if (n++ > 0) sb.Append(" < ");
			if (t != null) sb.Append(t.Name).Append('.');
			sb.Append(m.Name);
		}
		return sb.ToString();
	}

	// Quick map ("P1"/"P2" who opened it, null when closed) and the last closes of the quick map and of the big menus.
	private static string quickMapBy, lastQuickMapBy;
	private static float lastQuickClose = -100f, lastMenuClose = -100f;

	// A menu or map is open, or closed less than 1.5 s ago. The quick map opener's own FSMs acting on herself (her
	// 'Map Control' stops her animation, takes her control...) are its normal work: not counted for her.
	private static bool MenuNow(string who, string owner, out string text)
	{
		GameManager gm = GameManager.instance;
		float now = Time.unscaledTime;
		if ((gm != null && gm.isPaused) || (PlayerData.instance != null && PlayerData.instance.isInventoryOpen))
		{
			text = "pause/inventory open";
			return true;
		}
		if (now - lastMenuClose < 1.5f)
		{
			text = "pause/inventory just closed";
			return true;
		}
		string quick = quickMapBy ?? (now - lastQuickClose < 1.5f ? lastQuickMapBy : null);
		if (quick != null && !(quick == who && owner == who))
		{
			text = quickMapBy != null ? $"quick map open by {quick}" : $"quick map just closed by {quick}";
			return true;
		}
		text = null;
		return false;
	}

	// Decides live/notable for a change on hero `who` made by FSM f (null: code). rare: always live.
	// flags (the reasons, as text) are built only when wantFlags or the change is live/notable.
	private static bool Suspicious(HeroController h, string who, Fsm f, bool rare, bool wantFlags, out bool isNotable, out string flags)
	{
		string owner = f != null ? OwnerWho(f) : null;
		bool cross = owner != null && owner != who;
		bool mismatch = (who == "P2") != Coop.InP2();
		bool sceneFsm = f != null && owner == null;
		bool airborne = !h.cState.onGround;
		bool menu = MenuNow(who, owner, out string menuText);
		isNotable = rare || cross || mismatch || menu || sceneFsm;
		// The mod drives P2 from P1 context all the time (parking, benches, leash): only P1 touched from P2 context is live.
		bool live = rare || cross || (mismatch && who == "P1") || menu || (sceneFsm && airborne);
		flags = "";
		if (!wantFlags && !live && !isNotable) return false;
		StringBuilder sb = null;
		void Flag(bool on, string s)
		{
			if (!on) return;
			sb ??= new StringBuilder(" [");
			if (sb.Length > 2) sb.Append(", ");
			sb.Append(s);
		}
		Flag(cross, "the OTHER hero's FSM");
		Flag(mismatch, "context of the other hero");
		Flag(menu, menuText);
		Flag(sceneFsm && airborne, "scene FSM while airborne");
		Flag(airborne, "airborne");
		if (sb != null) flags = sb.Append(']').ToString();
		return live;
	}

	// A HeroController method about to change hero h (called from the prefixes, only when it would change something).
	// onlyIfSuspicious: frequent calls with no visible change (StopAnimationControl) are dropped unless suspicious.
	internal static void Culprit(HeroController h, string what, bool rare, bool onlyIfSuspicious = false)
	{
		try
		{
			if (!Active) return;
			string who = Who(h);
			if (who == null) return;
			Fsm f = FsmExecutionStack.ExecutingFsm;
			bool live = Suspicious(h, who, f, rare, !onlyIfSuspicious, out bool isNotable, out string flags);
			if (onlyIfSuspicious && !live) return;
			string by = f != null ? "FSM " + FsmText(f, FsmExecutionStack.ExecutingStateName) : "code " + Stack();
			Emit($"[Trace] {what} on {who} by {by} (context {Ctx()}){flags}{Where(h, false)}", live, isNotable, who + " " + what);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] culprit hook failed: " + e.Message);
		}
	}

	// PlayMaker actions that set body/collider/gravity/layer/parent: snapshot both heroes around the call.
	internal static void BeforeAction(out PhysPair pair)
	{
		pair = default;
		if (!Active) return;
		Read(Coop.P1Hero(), out pair.p1);
		Read(P2OrNull(), out pair.p2);
		pair.ok = true;
	}

	internal static void AfterAction(FsmStateAction action, MethodBase method, ref PhysPair pair)
	{
		if (!pair.ok) return;
		try
		{
			HeroController h1 = Coop.P1Hero();
			Read(h1, out Phys n1);
			One(action, method, h1, "P1", in pair.p1, in n1);
			HeroController h2 = P2OrNull();
			Read(h2, out Phys n2);
			One(action, method, h2, "P2", in pair.p2, in n2);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] action hook failed: " + e.Message);
		}
	}

	private static void One(FsmStateAction action, MethodBase method, HeroController h, string who, in Phys before, in Phys after)
	{
		string diff = DiffPhys(in before, in after, out bool rare);
		if (diff == null) return;
		Fsm f = action.Fsm;
		bool live = Suspicious(h, who, f, rare, true, out bool isNotable, out string flags);
		string what = $"{action.GetType().Name}.{method.Name}";
		Emit($"[Trace] {what} on {who} by FSM {FsmText(f, action.State != null ? action.State.Name : null)} (context {Ctx()}): {diff}{flags}{Where(h, false)}",
			live, isNotable, who + " " + what);
	}

	// ---- 3. Menus ----

	internal static bool InventoryCall; // set while GameManager.SetIsInventoryOpen runs

	// From PauseBodyGuard (GameManager.SetPausedState): open after the body capture, close before the restore.
	internal static void Pause(GameManager gm, bool open)
	{
		try
		{
			if (!Active) return;
			string what = InventoryCall ? "map/inventory pane" : "pause menu";
			// P2's inventory press is routed by the mod (CoopBench) through the P1-context inventory FSM; the pause
			// menu is opened from P1's input handler.
			string who = InventoryCall && p2Menu != null && p2Menu() ? "P2" : "P1";
			Menu(gm, who, open, what, null);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] pause hook failed: " + e.Message);
		}
	}

	internal static void QuickMap(bool open)
	{
		try
		{
			if (!Active) return;
			Fsm f = FsmExecutionStack.ExecutingFsm;
			string owner = f != null ? OwnerWho(f) : null;
			string hero = owner ?? Ctx();
			string who = owner ?? Ctx() + " (by context)";
			string by = f != null ? FsmText(f, FsmExecutionStack.ExecutingStateName) : "code";
			if (open)
			{
				quickMapBy = hero;
				Menu(GameManager.instance, who, true, "quick map", by);
				return;
			}
			if (quickMapBy == null)
			{
				// The game also closes the (already closed) quick map on its own; ring only.
				Emit($"[Trace] {who} closed the quick map that wasn't open (FSM {by}){Where(Coop.P1Hero(), false)}", false, false, null);
				return;
			}
			string opener = quickMapBy;
			lastQuickMapBy = opener;
			quickMapBy = null;
			lastQuickClose = Time.unscaledTime;
			Menu(GameManager.instance, who, false, $"quick map (opened by {opener})", by);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Trace] quick map hook failed: " + e.Message);
		}
	}

	private static void Menu(GameManager gm, string who, bool open, string what, string byFsm)
	{
		if (!open && what != null && !what.StartsWith("quick map", StringComparison.Ordinal))
		{
			lastMenuClose = Time.unscaledTime;
		}
		HeroController hc = gm != null ? gm.hero_ctrl : null;
		bool parked = Coop.P2Exists() && p2Parked();
		HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		Emit($"[Trace] {who} {(open ? "opened" : "closed")} the {what}" + (byFsm != null ? $" (FSM {byFsm})" : "")
			+ $": context {Ctx()}, gm.hero_ctrl {Label(hc)} '{(hc != null ? hc.name : "null")}'; P1 {Brief(Coop.P1Hero())} | P2 {Brief(p2, parked)}"
			+ $"; in '{Scene()}', game {(gm != null ? gm.GameState.ToString() : "?")}, paused {(gm != null && gm.isPaused)}, timeScale {Time.timeScale:0.##}; t {Time.unscaledTime:0.00}",
			true, true, null);
	}
}

// 2. HeroController methods that take gravity, control, animation or parent, or the collider. Each prefix only reports
// when the call would change something (cheap field reads otherwise).
[HarmonyPatch]
internal static class HeroTraceHeroPatches
{
	private static bool Prepare() => HeroTrace.Wanted();

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.AffectedByGravity))]
	private static void Gravity(HeroController __instance, bool gravityApplies)
	{
		if (!HeroTrace.Wanted()) return;
		Rigidbody2D rb = __instance.Body;
		if (rb == null) return;
		bool zero = rb.gravityScale <= Mathf.Epsilon;
		if (zero != gravityApplies) return; // no change (the game's gravity lock can still refuse "true")
		HeroTrace.Culprit(__instance, gravityApplies ? "AffectedByGravity(true) (gravity back)" : "AffectedByGravity(false) (gravity off)", false);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.ResetGravity))]
	private static void ResetGravity(HeroController __instance)
	{
		if (!HeroTrace.Wanted()) return;
		Rigidbody2D rb = __instance.Body;
		if (rb != null && rb.gravityScale <= Mathf.Epsilon) HeroTrace.Culprit(__instance, "ResetGravity (gravity back)", false);
	}

	// P2's control history is the mod's "[P2 control]": P1 only here.
	private static bool IsP1(HeroController h) => Coop.Bind() && (object)h == Coop.P1Hero();

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.RelinquishControl))]
	private static void Relinquish(HeroController __instance)
	{
		if (!HeroTrace.Wanted() || (__instance.controlReqlinquished && !__instance.acceptingInput) || !IsP1(__instance)) return;
		HeroTrace.Culprit(__instance, "RelinquishControl", false);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.RelinquishControlNotVelocity))]
	private static void RelinquishNotVelocity(HeroController __instance)
	{
		if (!HeroTrace.Wanted() || __instance.controlReqlinquished || !IsP1(__instance)) return;
		HeroTrace.Culprit(__instance, "RelinquishControlNotVelocity", false);
	}

	// RegainControl() calls RegainControl(true): one hook covers both.
	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.RegainControl), new Type[] { typeof(bool) })]
	private static void Regain(HeroController __instance)
	{
		if (!HeroTrace.Wanted() || !__instance.controlReqlinquished || !IsP1(__instance)) return;
		HeroTrace.Culprit(__instance, "RegainControl", false);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.StopAnimationControl))]
	private static void StopAnimation(HeroController __instance)
	{
		if (!HeroTrace.Wanted()) return;
		HeroTrace.Culprit(__instance, "StopAnimationControl", false, onlyIfSuspicious: true);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.SetHeroParent))]
	private static void Parent(HeroController __instance, Transform newParent)
	{
		if (!HeroTrace.Wanted() || __instance.transform.parent == newParent) return;
		HeroTrace.Culprit(__instance, $"SetHeroParent({(newParent != null ? "'" + newParent.name + "'" : "none")})", false);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(HeroController), nameof(HeroController.ToggleNoClip))]
	private static void NoClip(HeroController __instance)
	{
		if (!HeroTrace.Wanted()) return;
		HeroTrace.Culprit(__instance, "ToggleNoClip (collider toggled)", true);
	}
}

// 2. PlayMaker actions that can change a hero's body from any FSM: logged only when a hero's body actually changed.
// (SetHeroAffectedByGravity / SetHeroParent end in the HeroController hooks above.)
[HarmonyPatch]
internal static class HeroTraceActionPatches
{
	private static readonly string[] Actions =
	{
		"SetRigidBody2DLayerOverrides", "SetRigidbody2DConstraints", "SetRigidbodySimulated2D", "SetRigidbodySimulated2DV2",
		"SetCollider", "SetColliderV2", "SetCollider2dIsTrigger", "SetBoxColliderTrigger", "SetCircleColliderTrigger",
		"SetPolygonColliderTrigger", "SetCircleCollider", "SetPolygonCollider",
		"SetIsKinematic2d", "SetGravity2dScale", "SetGravity2dScaleV2", "SetLayer", "SetParent",
	};

	private static bool Prepare() => HeroTrace.Wanted();

	// Like AccessTools.TypeByName, without its warning when the type doesn't exist.
	private static Type Quiet(string fullName)
	{
		foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
		{
			Type t = asm.GetType(fullName, false);
			if (t != null)
			{
				return t;
			}
		}
		return null;
	}

	private static IEnumerable<MethodBase> TargetMethods()
	{
		var missing = new List<string>();
		foreach (string name in Actions)
		{
			Type t = Quiet("HutongGames.PlayMaker.Actions." + name) ?? Quiet(name);
			if (t == null || !typeof(FsmStateAction).IsAssignableFrom(t))
			{
				missing.Add(name);
				continue;
			}
			foreach (string m in new[] { "OnEnter", "OnUpdate", "OnExit" })
			{
				// Plain reflection: AccessTools logs a warning for every action that doesn't declare the method.
				MethodInfo mi = t.GetMethod(m, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
				if (mi != null && !mi.IsAbstract) yield return mi;
			}
		}
		if (missing.Count > 0)
		{
			Plugin.Log.LogInfo("[Trace] PlayMaker actions not found (not traced): " + string.Join(", ", missing));
		}
	}

	private static void Prefix(out HeroTrace.PhysPair __state)
	{
		HeroTrace.BeforeAction(out __state);
	}

	private static void Postfix(FsmStateAction __instance, MethodBase __originalMethod, ref HeroTrace.PhysPair __state)
	{
		HeroTrace.AfterAction(__instance, __originalMethod, ref __state);
	}
}

// 3. Which menu: GameManager.SetIsInventoryOpen wraps the SetPausedState call of the inventory/big map; the quick map
// is GameMap.TryOpenQuickMap / CloseQuickMap (from the hero's 'Map Control' FSM).
[HarmonyPatch]
internal static class HeroTraceMenuPatches
{
	private static bool Prepare() => HeroTrace.Wanted();

	[HarmonyPrefix]
	[HarmonyPatch(typeof(GameManager), nameof(GameManager.SetIsInventoryOpen))]
	private static void InventoryPrefix()
	{
		HeroTrace.InventoryCall = true;
	}

	[HarmonyFinalizer]
	[HarmonyPatch(typeof(GameManager), nameof(GameManager.SetIsInventoryOpen))]
	private static Exception InventoryFinalizer(Exception __exception)
	{
		HeroTrace.InventoryCall = false;
		return __exception;
	}

	[HarmonyPostfix]
	[HarmonyPatch(typeof(GameMap), nameof(GameMap.TryOpenQuickMap))]
	private static void QuickMapOpen(bool __result)
	{
		if (__result && HeroTrace.Wanted()) HeroTrace.QuickMap(true);
	}

	[HarmonyPrefix]
	[HarmonyPatch(typeof(GameMap), nameof(GameMap.CloseQuickMap))]
	private static void QuickMapClose()
	{
		if (HeroTrace.Wanted()) HeroTrace.QuickMap(false);
	}
}
