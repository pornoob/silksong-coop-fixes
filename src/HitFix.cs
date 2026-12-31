// Golpes que le llegan a la jugadora equivocada.
//
// Algunos ataques de enemigos (los "directos" por FSM, p. ej. agarres) eligen a la jugadora más cercana al
// centro del enemigo, no a la que tocó el ataque. Aquí, antes de HeroController.TakeDamage: si un golpe de
// enemigo le llega a una jugadora que no toca el ataque, y la otra sí lo toca, se le pasa a la otra.
// Cada golpe queda en el log (quién, de qué, distancias) para encontrar los casos que falten.
using System;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeDamage))]
internal static class HitFixPatch
{
	internal static BepInEx.Configuration.ConfigEntry<bool> Enabled;

	private const float Touching = 0.35f;
	private const float Away = 2.5f;

	private static Func<bool> p2Exists;
	private static Func<HeroController> p2Hero;
	private static Func<bool> inP2;
	private static bool redirecting;
	private static readonly System.Collections.Generic.Dictionary<string, float> p1HitLog = new System.Collections.Generic.Dictionary<string, float>();

	private static void Bind()
	{
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		inP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerContext"), "InP2"));
	}

	internal static float GapTo(HeroController h, GameObject go) => Gap(h, go);

	// Distance from a hero's body to the damager (0 or less = touching). 99 if unknown.
	private static float Gap(HeroController h, GameObject go)
	{
		if (h == null || go == null || !h.gameObject.activeInHierarchy)
		{
			return 99f;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		if (body == null)
		{
			return 99f;
		}
		float best = 99f;
		foreach (Collider2D c in go.GetComponents<Collider2D>())
		{
			if (c != null && c.enabled)
			{
				ColliderDistance2D d = body.Distance(c);
				if (d.isValid)
				{
					best = Mathf.Min(best, d.distance);
				}
			}
		}
		if (best >= 99f)
		{
			Vector2 p = go.transform.position;
			best = Vector2.Distance(body.ClosestPoint(p), p);
		}
		return best;
	}

	// True if the hero stands in quicksand: a SandRegion sets the "In Sand" bool on the hero's FSMs; also checks
	// the SandRegion colliders around the hero's feet.
	internal static bool InSand(HeroController h)
	{
		if (h == null || !h.gameObject.activeInHierarchy)
		{
			return false;
		}
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			var b = f != null && f.FsmVariables != null ? f.FsmVariables.FindFsmBool("In Sand") : null;
			if (b != null && b.Value)
			{
				return true;
			}
		}
		Vector2 p = h.transform.position;
		foreach (Vector2 q in new[] { p, p + new Vector2(0f, -1f), p + new Vector2(0f, -2f) })
		{
			foreach (Collider2D c in Physics2D.OverlapCircleAll(q, 0.8f))
			{
				if (c != null && c.GetComponent<SandRegion>() != null)
				{
					return true;
				}
			}
		}
		return false;
	}

	// How close a hero is to the worm that sent the hit: the nearest enabled collider of the damager's root
	// (the centipede's body/head), other than the damager itself.
	internal static float WormGap(HeroController h, GameObject go, out string near)
	{
		near = "none";
		Collider2D body = h != null ? h.GetComponent<Collider2D>() : null;
		if (body == null || go == null)
		{
			return 999f;
		}
		// The worm's own topmost "Sand Centipede" object, not a scene container above it.
		Transform root = go.transform;
		for (Transform x = go.transform; x != null; x = x.parent)
		{
			if (x.name.Contains("Sand Centipede"))
			{
				root = x;
			}
		}
		float best = 999f;
		foreach (Collider2D c in root.GetComponentsInChildren<Collider2D>(false))
		{
			if (c == null || !c.enabled || c.gameObject == go)
			{
				continue;
			}
			ColliderDistance2D cd = body.Distance(c);
			if (!cd.isValid)
			{
				continue;
			}
			float d = cd.distance;
			if (d < best)
			{
				best = d;
				near = c.name;
			}
		}
		// Also the root/damager positions themselves (some worms move only a transform).
		foreach (Transform t in new[] { root, go.transform })
		{
			float d = Vector2.Distance(body.ClosestPoint(t.position), t.position);
			if (d < best)
			{
				best = d;
				near = t.name + " (pos)";
			}
		}
		return best;
	}

	internal static float FreeUntil;
	internal static HeroController Freed;
	private static float nextFreeLog;

	// Called every frame (Plugin.Update). For a few seconds after a worm hit went to the other player, the player
	// that wasn't caught gets its control back if the worm's grab locked it.
	private static float ghostFor;

	internal static void TickFree()
	{
		// Watchdog: P1 with control but no body collider (walks through walls) for 1 s is never right.
		HeroController p1 = HeroController.UnsafeInstance;
		Collider2D b1 = p1 != null ? p1.GetComponent<Collider2D>() : null;
		bool ghost = b1 != null && p1.gameObject.activeInHierarchy && !b1.enabled && p1.acceptingInput && !p1.controlReqlinquished
			&& !p1.cState.dead && !p1.cState.hazardDeath && !p1.cState.hazardRespawning && !p1.cState.transitioning
			&& GameManager.instance != null && GameManager.instance.GameState == GlobalEnums.GameState.PLAYING;
		ghostFor = ghost ? ghostFor + Time.unscaledDeltaTime : 0f;
		if (ghostFor >= 1f)
		{
			ghostFor = 0f;
			b1.enabled = true;
			var rb1 = p1.GetComponent<Rigidbody2D>();
			if (rb1 != null && rb1.bodyType != RigidbodyType2D.Dynamic) rb1.bodyType = RigidbodyType2D.Dynamic;
			p1.AffectedByGravity(true);
			if (rb1 != null && rb1.gravityScale <= Mathf.Epsilon) rb1.gravityScale = p1.DEFAULT_GRAVITY;
			Plugin.Log.LogInfo("[Hit] P1 had control but no body collider (passing through walls); collider and gravity restored");
		}
		HeroController h = Freed;
		if (h == null || Time.unscaledTime > FreeUntil)
		{
			Freed = null;
			return;
		}
		if (h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning || h.cState.transitioning || InSand(h))
		{
			return;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		Rigidbody2D rb = h.GetComponent<Rigidbody2D>();
		bool noClip = body != null && !body.enabled;
		bool noGravity = rb != null && (rb.gravityScale <= Mathf.Epsilon || rb.bodyType != RigidbodyType2D.Dynamic) && !h.cState.wallSliding;
		if (noClip || (noGravity && (h.controlReqlinquished || !h.acceptingInput)))
		{
			// The grab sinks "the hero": body collider off, no gravity. Without the sink death it stays a ghost.
			if (body != null) body.enabled = true;
			if (rb != null && rb.bodyType != RigidbodyType2D.Dynamic) rb.bodyType = RigidbodyType2D.Dynamic;
			h.AffectedByGravity(true);
			if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = h.DEFAULT_GRAVITY;
			Plugin.Log.LogInfo($"[Hit] the worm's grab left {(h == HeroController.UnsafeInstance ? "P1" : "P2")} without body/gravity (collider off {noClip}, gravity off {noGravity}); restored");
		}
		bool locked = h.controlReqlinquished || !h.acceptingInput;
		PlayMakerFSM roar = null;
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			if (f != null && f.FsmName == "Roar and Wound States")
			{
				roar = f;
			}
		}
		string state = roar != null ? roar.ActiveStateName : "";
		bool roarBusy = roar != null && !string.IsNullOrEmpty(state) && state != "Idle" && state != "Init";
		// Only the worm's lock: the roar/wound FSM busy. Other reasons (bind, bench, dialogue) are left alone.
		if (!locked || !roarBusy)
		{
			return;
		}
		if (Time.unscaledTime >= nextFreeLog)
		{
			nextFreeLog = Time.unscaledTime + 1f;
			Plugin.Log.LogInfo($"[Hit] the worm's grab (or a redirected direct hit) locked {(h == HeroController.UnsafeInstance ? "P1" : "P2")}, who wasn't caught (relinquished {h.controlReqlinquished}, input {h.acceptingInput}, roar/wound state '{state}'); giving control back");
		}
		if (roarBusy)
		{
			roar.SendEvent("FSM CANCEL");
		}
		if (h.controlReqlinquished)
		{
			h.RegainControl();
		}
		if (!h.acceptingInput)
		{
			h.AcceptInput();
		}
		h.StartAnimationControl();
		Freed = null; // released once; don't keep forcing control during the rest of the window
	}

	private static float nextGuardLog;

	// DamageHeroDirectly clears these on "the hero" (P1's context) right before TakeDamage. A hit moved to the other
	// hero needs the same in HER context, or the isInvincible set by her own wound state swallows it (fan blades:
	// P2 played the hurt animation and lost no health).
	private static void ClearDirectGuards(HeroController victim, GameObject go)
	{
		if (DirectHitMark.Depth <= 0)
		{
			return;
		}
		try
		{
			if (!Coop.Bind())
			{
				return;
			}
			bool was = false;
			Coop.RunAs(victim, () =>
			{
				PlayerData pd = PlayerData.instance;
				was = pd != null && pd.isInvincible;
				victim.CancelDownspikeInvulnerability();
				if (pd != null)
				{
					pd.isInvincible = false;
				}
				victim.cState.parrying = false;
			});
			if (was && Time.unscaledTime >= nextGuardLog)
			{
				nextGuardLog = Time.unscaledTime + 0.5f;
				Plugin.Log.LogInfo($"[Hit] direct hit from '{(go != null ? go.name : "null")}' moved to {(victim == HeroController.UnsafeInstance ? "P1" : "P2")}: her isInvincible cleared first, as DamageHeroDirectly does");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Hit] could not clear the guards before a moved direct hit: " + e.Message);
		}
	}

	private static bool Prefix(HeroController __instance, GameObject go, CollisionSide damageSide, int damageAmount, HazardType hazardType, DamagePropertyFlags damagePropertyFlags)
	{
		try
		{
			if (p2Exists == null)
			{
				Bind();
			}
			if (redirecting || !p2Exists())
			{
				return true;
			}
			HeroController p1 = HeroController.UnsafeInstance;
			HeroController p2 = p2Hero();
			if (p1 == null || p2 == null || p1 == p2)
			{
				return true;
			}
			// A multi-hit sequence belongs to one hero (MultiHitSequence.cs): its follow-ups never hit the other.
			if (Enabled.Value && hazardType != HazardType.SINK && WoundStartFix.Enabled != null && WoundStartFix.Enabled.Value && MultiHitSequence.Count > 0)
			{
				MultiHitSequence.Verdict v = MultiHitSequence.Decide(__instance, go, out HeroController owner);
				if (v == MultiHitSequence.Verdict.Suppress)
				{
					return false;
				}
				if (v == MultiHitSequence.Verdict.Move)
				{
					ClearDirectGuards(owner, go);
					redirecting = true;
					try
					{
						owner.TakeDamage(go, damageSide, damageAmount, hazardType, damagePropertyFlags);
					}
					finally
					{
						redirecting = false;
					}
					return false;
				}
			}
			bool isP2 = __instance == p2;
			HeroController other = isP2 ? p1 : p2;
			float gapThis = Gap(__instance, go);
			float gapOther = Gap(other, go);
			bool context = inP2();
			string who = isP2 ? "P2" : "P1";
			string src = go != null ? go.name : "null";
			bool otherOk = other.gameObject.activeInHierarchy && !other.cState.dead && !other.cState.hazardDeath && !other.cState.hazardRespawning;
			bool wrongEnemy = hazardType == HazardType.ENEMY && go != null && gapThis > Away && gapOther <= Touching;
			// Sinking (sand worms drag the hero under): the one in the sand takes it, not the "main" hero.
			bool sandThis = hazardType == HazardType.SINK && InSand(__instance);
			bool sandOther = hazardType == HazardType.SINK && InSand(other);
			float wormThis = 999f, wormOther = 999f;
			string nearThis = "", nearOther = "";
			if (hazardType == HazardType.SINK)
			{
				wormThis = WormGap(__instance, go, out nearThis);
				wormOther = WormGap(other, go, out nearOther);
			}
			// A worm grab in progress: the hit goes to the hero the worm grabbed (WormContext), never elsewhere.
			// (Its "worm gap" is to the scene's Hero Damager or its P2 copy, 100+ units from both, and the grabbed hero is
			// dragged below the sand trigger, so "in sand" reads false for her: both tests sent it to the wrong one.)
			HeroController wormTarget = null;
			bool wormKnown = hazardType == HazardType.SINK && WormContextPatch.SinkTarget(go, out wormTarget);
			// Otherwise: only one in the sand: that one. Both or neither: the one closer to the worm (by 1 unit or more).
			bool wrongSink = hazardType == HazardType.SINK
				&& (wormKnown ? (__instance != wormTarget && other == wormTarget)
					: ((!sandThis && sandOther) || (sandThis == sandOther && wormOther + 1f < wormThis)));
			// Direct hits (DamageHeroDirectly: steam, fog, some slashes) always land on P1. If P1 isn't touching the
			// source and P2 is touching it or right next to it (1.5 units) and clearly nearer (1 unit or more), it was P2's.
			// (Both far away, e.g. 40 vs 25 units in Song_10, means the gap can't tell: leave it on P1.)
			bool wrongDirect = DirectHitMark.Depth > 0 && !isP2 && go != null && hazardType != HazardType.SINK
				&& gapThis > 0.5f && gapOther <= 1.5f && gapOther + 1f < gapThis;
			// The mod enters P2 context for every hit on P2 before this runs, so the context only matters for P1.
			bool wrong = Enabled.Value && (isP2 || !context) && otherOk && (wrongEnemy || wrongSink || wrongDirect);
			if (!isP2 && !wrong && hazardType != HazardType.SINK
				&& (!p1HitLog.TryGetValue(src, out float nextLog) || Time.unscaledTime >= nextLog))
			{
				p1HitLog[src] = Time.unscaledTime + 0.5f;
				// Diagnostic: every hit P1 takes in co-op, with where it came from (to catch hits meant for P2).
				var st = new System.Diagnostics.StackTrace(2, false);
				var frames = new System.Collections.Generic.List<string>();
				for (int i = 0; i < st.FrameCount && frames.Count < 12; i++)
				{
					var m = st.GetFrame(i)?.GetMethod();
					if (m != null)
					{
						frames.Add(m.DeclaringType?.Name + "." + m.Name);
					}
				}
				Plugin.Log.LogInfo($"[Hit] P1 TakeDamage {damageAmount} from '{src}' ({hazardType}); gap P1 {gapThis:F2}, P2 {gapOther:F2}; P2 context {context}; P1 can take damage {__instance.CanTakeDamage()}; via {string.Join(" < ", frames)}");
			}
			if (wrong || hazardType == HazardType.SINK)
			Plugin.Log.LogInfo($"[Hit] {who} TakeDamage {damageAmount} from '{src}' ({hazardType}); gap {who} {gapThis:F2}, other {gapOther:F2}; in sand {who} {sandThis}, other {sandOther}; worm gap {who} {wormThis:F1} ('{nearThis}'), other {wormOther:F1} ('{nearOther}'); P2 context {context}" + (wormKnown ? $"; worm grabbed {(wormTarget == p2 ? "P2" : "P1")}" : "") + (wrong ? " -> WRONG PLAYER" + (wrongDirect ? " (direct hit)" : "") + ", giving it to " + (isP2 ? "P1" : "P2") : ""));
			if (!wrong)
			{
				return true;
			}
			if (hazardType == HazardType.SINK || wrongDirect)
			{
				// The worm also grabs "the hero" (P1) with its roar/wound lock: free the one that wasn't caught.
				// Same for steam: it puts P1 in 'Multihit Hazard - Steam' whoever touched it, and without the hit P1 stays there.
				FreeUntil = Time.unscaledTime + 6f;
				Freed = __instance;
			}
			ClearDirectGuards(other, go);
			redirecting = true;
			try
			{
				other.TakeDamage(go, damageSide, damageAmount, hazardType, damagePropertyFlags);
			}
			finally
			{
				redirecting = false;
			}
			return false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Hit] check failed, hit left as is: " + e.Message);
			return true;
		}
	}
}
