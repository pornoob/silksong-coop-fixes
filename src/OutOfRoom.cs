// Red de seguridad: una heroína fuera del cuarto o enterrada bajo la arena.
//
// Coral_11 (2026-12-19): P1 quedó debajo del suelo del cuarto (y -8 .. -20, el cuarto va de 0 a 31), "en el aire",
// hundiéndose y luego congelada. Un KillOnContact bajo el cuarto le lanzaba una y otra vez el HazardRespawn del
// juego (sin pasar por gm.HazardRespawn, por eso el mod no aparcaba a P2 y solo se veía "Finished entering"), y la
// correa del mod (Leash) y nuestro rescate traían a P2 al sitio de P1 cada 3-4 s: P2 caía a y -107 y vuelta a empezar.
// Coral_02: las dos quedaron enterradas bajo la arena movediza (en el suelo sólido de debajo, fuera del trigger
// SandRegion: "In Sand" falso, así que el gusano no las hunde y no hay reaparición), caminando sin poder salir.
//
// Aquí, con Fixes.OutOfRoomRescue:
//  - Si una heroína (sin transición, sin escena del mod, sin morir/reaparecer, sin estar caída ni aparcada, juego en
//    PLAYING y sin pausa) pasa 1.5 s fuera de los límites del cuarto (GameManager.sceneWidth x sceneHeight, el
//    mismo "room WxH" del log de la cámara) con margen, o 3 s enterrada bajo arena, se lleva al último suelo seguro
//    del cuarto (SafeSpot), o junto a la otra si está en suelo firme dentro del cuarto, o al punto de reaparición del
//    cuarto; se le devuelven cuerpo, gravedad y control. Log: [Out of room] / [Buried].
//  - Mientras P1 está fuera del cuarto, TeleportToP1 (correa, rescate, regreso de P2) no lleva a P2 allí (Fixes.cs).
//  - SafeSpot nunca guarda ni devuelve un suelo fuera del cuarto ni bajo la arena (Fixes.cs).
//  - Comandos "bring p1" / "bring p2" en el archivo de comandos (SlideFix.cs).
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class OutOfRoom
{
	internal static ConfigEntry<bool> Enabled;

	internal static bool On => Enabled != null && Enabled.Value;

	// Margins outside the room before a hero counts as out of it (a hero may jump a little above the top).
	private const float SideMargin = 3f, BottomMargin = 3f, TopMargin = 15f;
	private const float OutSeconds = 1.5f, BuriedSeconds = 3f;

	private static bool bound, bindFailed;
	private static Func<bool> p2Parked, p1Down, p2Down, cutscene;

	internal static bool Bind()
	{
		if (bound) return true;
		if (bindFailed || !Coop.Bind()) return false;
		try
		{
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			cutscene = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"));
			bound = true;
		}
		catch (Exception e)
		{
			bindFailed = true;
			Plugin.Log.LogWarning("[Out of room] SilksongCoop internals not found, out-of-room rescue off: " + e.Message);
		}
		return bound;
	}

	// ---- Room bounds ----

	// True if the room size is known (a gameplay scene).
	private static bool Room(out float w, out float h)
	{
		GameManager gm = GameManager.instance;
		w = gm != null ? gm.sceneWidth : 0f;
		h = gm != null ? gm.sceneHeight : 0f;
		return w > 1f && h > 1f;
	}

	// Inside the room, within a small tolerance: where a footing may be. True when the room size is unknown.
	internal static bool InRoom(Vector2 p, float tolerance = 0.5f)
	{
		if (!Room(out float w, out float h)) return true;
		return p.x >= -tolerance && p.x <= w + tolerance && p.y >= -tolerance && p.y <= h + tolerance;
	}

	// Clearly outside the room (beyond the margins). False when the room size is unknown.
	internal static bool Outside(Vector2 p)
	{
		if (!Room(out float w, out float h)) return false;
		return p.x < -SideMargin || p.x > w + SideMargin || p.y < -BottomMargin || p.y > h + TopMargin;
	}

	internal static bool Outside(HeroController h) => h != null && Outside((Vector2)h.transform.position);

	private static string Bounds()
	{
		Room(out float w, out float h);
		return $"0..{w:F0} x 0..{h:F0}";
	}

	// ---- Buried under quicksand ----

	private static readonly List<Collider2D> hits = new List<Collider2D>();
	private static readonly List<PlayMakerFSM> fsms = new List<PlayMakerFSM>();
	private static ContactFilter2D triggerFilter;
	private static bool filterReady;
	private const int TerrainMask = 1 << 8;

	private static bool SandAt(Vector2 p)
	{
		if (!filterReady)
		{
			triggerFilter = new ContactFilter2D();
			triggerFilter.NoFilter();
			triggerFilter.useTriggers = true;
			filterReady = true;
		}
		Physics2D.OverlapPoint(p, triggerFilter, hits);
		bool sand = false;
		for (int i = 0; i < hits.Count; i++)
		{
			Collider2D c = hits[i];
			if (c != null && c.enabled && c.GetComponent<SandRegion>() != null)
			{
				sand = true;
				break;
			}
		}
		hits.Clear();
		return sand;
	}

	// The SandRegion's own "In Sand" flag on the hero's FSMs (what the worm reads).
	private static bool InSandFlag(HeroController h)
	{
		h.GetComponents(fsms);
		bool on = false;
		for (int i = 0; i < fsms.Count; i++)
		{
			PlayMakerFSM f = fsms[i];
			var b = f != null && f.FsmVariables != null ? f.FsmVariables.FindFsmBool("In Sand") : null;
			if (b != null && b.Value)
			{
				on = true;
				break;
			}
		}
		fsms.Clear();
		return on;
	}

	// A spot with quicksand 2 units above it and no terrain in between: under the sand surface.
	internal static bool UnderSand(Vector2 pos)
	{
		Vector2 above = pos + new Vector2(0f, 2f);
		if (!SandAt(above))
		{
			return false;
		}
		return Physics2D.Raycast(pos, Vector2.up, 2f, TerrainMask).collider == null;
	}

	// Buried: under the sand surface, but the game doesn't count her as in the sand (so no sink death will come).
	internal static bool Buried(HeroController h) => h != null && UnderSand(h.transform.position) && !InSandFlag(h);

	// ---- Watchdog ----

	private sealed class Watch
	{
		public float outFor, buriedFor, cooldownUntil, nextBuriedSample;
		public bool buried;
		public int recent;
		public float recentSince;
	}

	private static readonly Watch w1 = new Watch(), w2 = new Watch();

	// A hero the net may move right now: alive, not respawning, not in a transition, not down or parked.
	internal static bool Movable(HeroController h, bool isP2)
	{
		if (h == null || !h.gameObject.activeInHierarchy) return false;
		var s = h.cState;
		if (s.dead || s.hazardDeath || s.hazardRespawning || s.transitioning) return false;
		if (isP2 ? (p2Parked() || p2Down()) : p1Down()) return false;
		return true;
	}

	// Down (P1) or down/parked (P2), from the co-op mod. Needs Bind().
	internal static bool DownOrParked(bool isP2) => isP2 ? (p2Parked() || p2Down()) : p1Down();

	// The co-op mod's cutscene follow (P2 held next to P1 while P1 has no control). Needs Bind().
	internal static bool CutsceneFollow() => cutscene != null && cutscene();

	internal static bool WorldOk(out GameManager gm)
	{
		gm = GameManager.instance;
		return gm != null && gm.GameState == GlobalEnums.GameState.PLAYING && !gm.IsInSceneTransition && !gm.isPaused
			&& Time.timeScale > Mathf.Epsilon && !cutscene();
	}

	internal static void Tick()
	{
		if (!On || !Bind() || !Coop.P2Exists())
		{
			Reset(w1);
			Reset(w2);
			return;
		}
		if (!WorldOk(out GameManager _))
		{
			// Pause the counts (no move during transitions, cutscenes or pauses); a scene change clears them below.
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = p2Parked() ? null : Coop.P2Hero();
		Check(p1, p2, false, w1);
		Check(p2, p1, true, w2);
	}

	private static void Reset(Watch w)
	{
		w.outFor = 0f;
		w.buriedFor = 0f;
		w.buried = false;
	}

	private static void Check(HeroController h, HeroController other, bool isP2, Watch w)
	{
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			Reset(w);
			return;
		}
		if (!Movable(h, isP2))
		{
			// Dying, respawning, in a transition, down or parked: hold the counts, never move her now.
			return;
		}
		float dt = Time.unscaledDeltaTime;
		float now = Time.unscaledTime;
		Vector2 pos = h.transform.position;
		bool outside = Outside(pos);
		w.outFor = outside ? w.outFor + dt : 0f;
		if (now >= w.nextBuriedSample)
		{
			w.nextBuriedSample = now + 0.25f;
			w.buried = !outside && Buried(h);
		}
		w.buriedFor = w.buried ? w.buriedFor + dt : 0f;
		if (now < w.cooldownUntil)
		{
			return;
		}
		string who = isP2 ? "P2" : "P1";
		if (w.outFor >= OutSeconds)
		{
			float t = w.outFor;
			Reset(w);
			Move(h, other, isP2, w, false, out Vector3 to, out string which, out string state);
			Plugin.Log.LogInfo($"[Out of room] {who} at {(Vector3)pos} outside '{Scene()}' ({Bounds()}) for {t:F1}s: "
				+ (which != null ? $"moved to {to} ({which}); before: {state}" : $"no safe spot found, left there; state: {state}"));
			HeroTrace.Dump($"[Out of room] {who}");
		}
		else if (w.buriedFor >= BuriedSeconds)
		{
			float t = w.buriedFor;
			Reset(w);
			Move(h, other, isP2, w, false, out Vector3 to, out string which, out string state);
			Plugin.Log.LogInfo($"[Buried] {who} at {(Vector3)pos} under the quicksand in '{Scene()}' (not 'In Sand') for {t:F1}s: "
				+ (which != null ? $"moved to {to} ({which}); before: {state}" : $"no safe spot found, left there; state: {state}"));
			HeroTrace.Dump($"[Buried] {who}");
		}
	}

	private static string Scene() => GameManager.instance != null ? GameManager.instance.GetSceneNameString() : "?";

	// The other hero standing on firm ground inside the room, out of sand and hazards.
	private static bool OtherOnGround(HeroController o, bool otherIsP2)
	{
		if (o == null || !o.gameObject.activeInHierarchy || !Movable(o, otherIsP2) || !o.cState.onGround) return false;
		Vector3 p = o.transform.position;
		return InRoom(p, 0f) && !Outside(p) && SafeSpot.Danger(p) == null && !UnderSand(p) && !HitFixPatch.InSand(o);
	}

	private static Func<bool> cocoonActive, cocoonForP1, cocoonHere;
	private static Func<Vector3> cocoonPos;
	private static bool cocoonLooked;

	// The cocoon of the player who is NOT being moved, if it stands in this room.
	private static bool OthersCocoon(bool movingP2, out Vector3 at)
	{
		at = default;
		try
		{
			if (!cocoonLooked)
			{
				cocoonLooked = true;
				Type cc = AccessTools.TypeByName("SilksongCoop.CoopCocoon");
				if (cc != null)
				{
					var a = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "Active"));
					var f = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "ForP1"));
					var h = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "InThisRoom"));
					var pos = AccessTools.MethodDelegate<Func<Vector3>>(AccessTools.PropertyGetter(cc, "StandPos"));
					cocoonActive = a; cocoonForP1 = f; cocoonHere = h; cocoonPos = pos;
				}
			}
			if (cocoonPos == null || !cocoonActive() || !cocoonHere() || cocoonForP1() != movingP2)
			{
				return false; // moving P2 -> P1's cocoon; moving P1 -> P2's
			}
			at = cocoonPos();
			return true;
		}
		catch (Exception e)
		{
			cocoonPos = null;
			Plugin.Log.LogWarning("[Command] the mod's cocoon not readable, bring goes to a safe footing: " + e.Message);
			return false;
		}
	}

	// Where to put h: preferOther first tries next to the other hero (the "bring" commands), else the last safe footing.
	private static bool Target(HeroController h, HeroController other, bool isP2, bool preferOther, out Vector3 to, out string which)
	{
		// The "bring" commands with the other player down: next to her cocoon, to free her (it may sit where the
		// one still up cannot walk to, e.g. where a ceiling grabber dropped her).
		if (preferOther && OthersCocoon(isP2, out to))
		{
			which = isP2 ? "next to P1's cocoon" : "next to P2's cocoon";
			return true;
		}
		bool otherOk = OtherOnGround(other, !isP2);
		if (preferOther && otherOk)
		{
			to = other.transform.position;
			which = isP2 ? "P1's spot, on firm ground" : "P2's spot, on firm ground";
			return true;
		}
		Vector3 near = otherOk || (other != null && InRoom(other.transform.position, 0f)) ? other.transform.position : h.transform.position;
		if (SafeSpot.Nearest(h, near, out to))
		{
			which = "the last safe footing";
			return true;
		}
		if (otherOk)
		{
			to = other.transform.position;
			which = isP2 ? "P1's spot, on firm ground" : "P2's spot, on firm ground";
			return true;
		}
		if (SafeSpot.GetRoomRespawn(out to) && !SafeSpot.InSolid(h, to))
		{
			which = "the room's hazard respawn";
			return true;
		}
		which = null;
		return false;
	}

	private static string State(HeroController h)
	{
		Rigidbody2D rb = h.GetComponent<Rigidbody2D>();
		Collider2D body = h.GetComponent<Collider2D>();
		return $"state {h.hero_state}, relinquished {h.controlReqlinquished}, input {h.acceptingInput}, onGround {h.cState.onGround}, "
			+ $"collider {(body != null ? body.enabled.ToString() : "?")}, body {(rb != null ? rb.bodyType.ToString() : "?")}, gravity {(rb != null ? rb.gravityScale : -1f):F2}, "
			+ $"excludeLayers {(rb != null ? rb.excludeLayers.value : 0)}, vel {(rb != null ? rb.linearVelocity : Vector2.zero)}";
	}

	private static bool Move(HeroController h, HeroController other, bool isP2, Watch w, bool preferOther, out Vector3 to, out string which, out string state)
	{
		state = State(h);
		float now = Time.unscaledTime;
		w.cooldownUntil = now + 2f;
		if (now - w.recentSince > 20f)
		{
			w.recentSince = now;
			w.recent = 0;
		}
		if (++w.recent > 3)
		{
			Plugin.Log.LogWarning($"[Out of room] {(isP2 ? "P2" : "P1")} needed {w.recent} rescues in 20 s; something keeps putting her out of place");
		}
		if (!Target(h, other, isP2, preferOther, out to, out which))
		{
			return false;
		}
		to.z = h.transform.position.z;
		Vector3 dest = to;
		Coop.RunAs(h, () => Place(h, dest));
		return true;
	}

	// Puts the hero at pos with body, gravity and control back (like SlideFix's unstick), in her own context.
	private static void Place(HeroController h, Vector3 pos)
	{
		h.transform.position = pos;
		Rigidbody2D rb = h.GetComponent<Rigidbody2D>();
		if (rb != null)
		{
			if (rb.bodyType != RigidbodyType2D.Dynamic) rb.bodyType = RigidbodyType2D.Dynamic;
			rb.position = pos;
			rb.linearVelocity = Vector2.zero;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		if (body != null && !body.enabled) body.enabled = true;
		Vector2[] hist = h.PositionHistory;
		if (hist != null)
		{
			for (int i = 0; i < hist.Length; i++) hist[i] = pos;
		}
		h.AffectedByGravity(true);
		if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = h.DEFAULT_GRAVITY;
		if (h.controlReqlinquished) h.RegainControl();
		if (!h.acceptingInput) h.AcceptInput();
		h.StartAnimationControl();
	}

	// ---- Manual "bring p1" / "bring p2" (command file, SlideFix.Tick) ----

	internal static void Bring(bool p2)
	{
		string who = p2 ? "P2" : "P1";
		if (!Bind() || !Coop.P2Exists())
		{
			Plugin.Log.LogInfo($"[Command] bring {who.ToLowerInvariant()}: no co-op running");
			return;
		}
		GameManager gm = GameManager.instance;
		if (gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition)
		{
			Plugin.Log.LogInfo($"[Command] bring {who.ToLowerInvariant()}: not now (game {(gm != null ? gm.GameState.ToString() : "?")}, transition {(gm != null && gm.IsInSceneTransition)})");
			return;
		}
		HeroController p1h = Coop.P1Hero();
		HeroController p2h = p2Parked() ? null : Coop.P2Hero();
		HeroController h = p2 ? p2h : p1h;
		HeroController other = p2 ? p1h : p2h;
		if (h == null || !Movable(h, p2))
		{
			Plugin.Log.LogInfo($"[Command] bring {who.ToLowerInvariant()}: {who} can't be moved now (absent, parked, down, dead, respawning or in a transition)");
			return;
		}
		Vector3 from = h.transform.position;
		Watch w = p2 ? w2 : w1;
		Move(h, other, p2, w, true, out Vector3 to, out string which, out string state);
		Reset(w);
		Plugin.Log.LogInfo(which != null
			? $"[Command] bring {who.ToLowerInvariant()}: {who} moved from {from} to {to} ({which}); before: {state}"
			: $"[Command] bring {who.ToLowerInvariant()}: no safe spot found for {who}; state: {state}");
	}

	// A player not taking part in the move (null) counts as free.
	private static bool Free(HeroController h)
	{
		if (h == null)
		{
			return true;
		}
		HeroWaterController water = h.GetComponent<HeroWaterController>();
		return !h.controlReqlinquished && h.acceptingInput && (water == null || !water.IsInWater);
	}

	private static bool Ground(Vector2 from, out float y)
	{
		var filter = new ContactFilter2D();
		filter.SetLayerMask(8448); // the mod's ground mask
		filter.useTriggers = false;
		var hits = new RaycastHit2D[1];
		bool hit = Physics2D.Raycast(from, Vector2.down, filter, hits, 8f) > 0 && hits[0].distance > 0.001f;
		y = hit ? hits[0].point.y : 0f;
		return hit;
	}

	// "heal p2": P2's masks full (P1's stay as they are), through the mod's own debug tool.
	internal static void Heal(string arg)
	{
		GameManager gm = GameManager.instance;
		if (!string.Equals(arg, "p2", StringComparison.OrdinalIgnoreCase))
		{
			Plugin.Log.LogInfo($"[Command] heal: not understood '{arg}' (heal p2)");
			return;
		}
		if (!Bind() || !Coop.P2Exists() || p2Parked() || p2Down() || gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition)
		{
			Plugin.Log.LogInfo("[Command] heal p2: not now (no P2 standing, paused or in a transition)");
			return;
		}
		Type tools = AccessTools.TypeByName("SilksongCoop.DebugTools");
		var run = tools != null ? AccessTools.Method(tools, "RefillP2Health", Type.EmptyTypes) : null;
		if (run == null)
		{
			Plugin.Log.LogInfo("[Command] heal p2: this version of the co-op mod can't do it");
			return;
		}
		run.Invoke(null, null);
		Plugin.Log.LogInfo("[Command] heal p2: asked the mod (its own [Debug] line says the result)");
	}

	// "warp SCENE GATE": both players to another room, through the mod's own debug warp (it checks the scene and the gate).
	internal static void WarpTo(string arg)
	{
		string[] a = arg.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
		if (a.Length != 2)
		{
			Plugin.Log.LogInfo($"[Command] warp: not understood '{arg}' (warp SCENE GATE)");
			return;
		}
		GameManager gm = GameManager.instance;
		if (!Bind() || !Coop.P2Exists() || gm == null || gm.isPaused || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition)
		{
			Plugin.Log.LogInfo("[Command] warp: not now (no co-op running, paused or in a transition)");
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = p2Parked() ? null : Coop.P2Hero();
		if (p1 == null || p2 == null || !Movable(p1, false) || !Movable(p2, true)
			|| GrabOwner.PausesRescue() || CutsceneFollow() || P2Held.Reason(p2) != null || !Free(p1) || !Free(p2))
		{
			Plugin.Log.LogInfo("[Command] warp: both players must be standing and free to move; nobody moved");
			return;
		}
		Type warp = AccessTools.TypeByName("SilksongCoop.DebugWarp");
		Type target = warp != null ? AccessTools.Inner(warp, "WarpTarget") : null;
		var run = target != null ? AccessTools.Method(warp, "Warp", new[] { target }) : null;
		if (run == null)
		{
			Plugin.Log.LogInfo("[Command] warp: this version of the co-op mod has no debug warp");
			return;
		}
		object to = Activator.CreateInstance(target, "command", a[0], a[1], null);
		object ok = null;
		Coop.RunAs(p1, () => ok = run.Invoke(null, new[] { to }));
		Plugin.Log.LogInfo($"[Command] warp to '{a[0]}' gate '{a[1]}': {(ok is true ? "started" : "refused by the mod")}");
	}

	// "move p1|p2|both X Y": puts one or both players at a point of the room. Both in the same frame, so that a closed
	// arena gate never stands between them (the mod would take P2 to P1). All or nothing.
	internal static void MoveTo(string arg)
	{
		string[] a = arg.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
		string who = a.Length > 0 ? a[0].ToLowerInvariant() : "";
		var inv = System.Globalization.CultureInfo.InvariantCulture;
		const System.Globalization.NumberStyles num = System.Globalization.NumberStyles.Float;
		if (a.Length != 3 || (who != "p1" && who != "p2" && who != "both")
			|| !float.TryParse(a[1], num, inv, out float x) || !float.TryParse(a[2], num, inv, out float y)
			|| float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
		{
			Plugin.Log.LogInfo($"[Command] move: not understood '{arg}' (move p1|p2|both X Y)");
			return;
		}
		GameManager gm = GameManager.instance;
		if (!Bind() || !Coop.P2Exists() || gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition)
		{
			Plugin.Log.LogInfo($"[Command] move {who}: not now (no co-op running, paused or in a transition)");
			return;
		}
		HeroController p1 = who != "p2" ? Coop.P1Hero() : null;
		HeroController p2 = who != "p1" && !p2Parked() ? Coop.P2Hero() : null;
		if ((who != "p2" && (p1 == null || !Movable(p1, false))) || (who != "p1" && (p2 == null || !Movable(p2, true))))
		{
			Plugin.Log.LogInfo($"[Command] move {who}: a player can't be moved now (absent, parked, down, dead, respawning or in a transition)");
			return;
		}
		// Only players free to move: one held, swimming or in a scripted moment is left to "bring" and "unstick".
		if (GrabOwner.PausesRescue() || CutsceneFollow() || (p2 != null && P2Held.Reason(p2) != null) || !Free(p1) || !Free(p2))
		{
			Plugin.Log.LogInfo($"[Command] move {who}: a player is held, in water, in a cutscene or without control; nobody moved");
			return;
		}
		HeroController any = p1 != null ? p1 : p2;
		Vector3 to = new Vector3(x, y, 0f);
		bool inside = InRoom(to, 0f) && !Outside(to);
		if (inside && !SafeSpot.InSolid(any, to))
		{
			if (!Ground(to, out float groundY))
			{
				Plugin.Log.LogInfo($"[Command] move {who}: no ground within 8 units below {(Vector2)to} in '{Scene()}'; nobody moved");
				return;
			}
			// Standing on it, whatever height was asked for.
			Collider2D body = any.GetComponent<Collider2D>();
			y = groundY + (body != null && body.enabled ? any.transform.position.y - body.bounds.min.y : 1.57f) + 0.05f;
			to.y = y;
		}
		string bad = !inside || Outside(to) ? "outside the room" : SafeSpot.InSolid(any, to) ? "inside the terrain"
			: UnderSand(to) ? "under the quicksand" : SafeSpot.Danger(to);
		if (bad != null)
		{
			Plugin.Log.LogInfo($"[Command] move {who}: {(Vector2)to} in '{Scene()}' is {bad}; nobody moved");
			return;
		}
		string log = "";
		for (int k = 0; k < 2; k++)
		{
			HeroController h = k == 0 ? p1 : p2;
			if (h == null)
			{
				continue;
			}
			Vector3 from = h.transform.position;
			Vector3 dest = new Vector3(x, y, from.z);
			Coop.RunAs(h, () =>
			{
				GateLockout.Unparent(h);
				Place(h, dest);
			});
			Watch w = k == 0 ? w1 : w2;
			Reset(w);
			w.cooldownUntil = Time.unscaledTime + 2f;
			log += $" P{k + 1} {(Vector2)from} -> {(Vector2)dest};";
		}
		Plugin.Log.LogInfo($"[Command] move {who} in '{Scene()}':{log}");
	}
}

// The game's pause (pause menu, inventory/big map) saves the body position and velocity of gm.hero_ctrl and puts
// them back on unpause. In co-op gm.hero_ctrl changes with the player context: if it is not the same hero at both
// ends, one hero gets the other's saved position. Then the restore is skipped; any restore is logged when it moves
// the hero far (to check the "opened the map in the air" report).
// Checked 2026-12-19 against the real paths: P2's inventory press (CoopBench via ListenForInventory) and P2's
// double-LB big map (re-sent by P2MapShortcutPatch from Plugin.Update) both open AND close the inventory in P1 context,
// so gm.hero_ctrl is P1 at both ends and P1 gets back her own position/velocity, as in single player (timeScale is 0
// meanwhile). The quick map (GameMap.TryOpenQuickMap) never calls SetPausedState. This guard is only for a pause that
// starts in one context and ends in the other. HeroTrace logs every open/close here ([Trace] ... opened/closed ...).
[HarmonyPatch(typeof(GameManager), "SetPausedState")]
internal static class PauseBodyGuard
{
	private static readonly AccessTools.FieldRef<GameManager, bool> captured = AccessTools.FieldRefAccess<GameManager, bool>("pauseCapturedHeroBody");
	private static readonly AccessTools.FieldRef<GameManager, Vector2> savedPos = AccessTools.FieldRefAccess<GameManager, Vector2>("pauseHeroBodyPosition");
	private static HeroController capturedHero;
	private static Vector2 before;

	// "P1"/"P2" by identity (HeroController.UnsafeInstance is P2 while in P2 context).
	private static string Who(HeroController h) => Coop.Bind() ? HeroTrace.Label(h) : "?";

	private static void Prefix(GameManager __instance, bool value)
	{
		try
		{
			if (!value)
			{
				HeroTrace.Pause(__instance, false);
			}
			if (value || !captured(__instance))
			{
				return;
			}
			HeroController h = __instance.hero_ctrl;
			Vector2 saved = savedPos(__instance);
			before = h != null ? (Vector2)h.transform.position : Vector2.zero;
			string why = h != capturedHero ? $"saved from {Who(capturedHero)} (player context changed while paused)"
				: OutOfRoom.On && OutOfRoom.Outside(saved) ? "saved position is outside the room" : null;
			if (why != null)
			{
				captured(__instance) = false;
				Plugin.Log.LogInfo($"[Pause fix] unpause: not putting {Who(h)} at the saved {saved} ({why}); she stays at {before}");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Pause fix] " + e.Message);
		}
	}

	private static void Postfix(GameManager __instance, bool value)
	{
		try
		{
			HeroController h = __instance.hero_ctrl;
			if (value)
			{
				capturedHero = h;
				HeroTrace.Pause(__instance, true);
				return;
			}
			if (h != null && Vector2.Distance(before, h.transform.position) > 3f && before != Vector2.zero)
			{
				Plugin.Log.LogInfo($"[Pause fix] unpause moved {Who(h)} from {before} to {(Vector2)h.transform.position}");
			}
			before = Vector2.zero;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Pause fix] " + e.Message);
		}
	}
}
