// Golpes "directos" (DamageHeroDirectly) y engranajes (CogMultiHitter) en co-op.
//
// 1) DamageHeroDirectly (V1/V2/V3) es la acción de FSM que usan el vapor ('Damager'), la niebla ('Fog Damager'),
//    agarres y algunos tajos: siempre le pega a HeroController.instance = P1. El mod solo la corrige para FSMs de
//    enemigos y elige por la posición del objeto, no por quién lo toca. Aquí solo marcamos que el golpe viene de
//    ahí; HitFixPatch decide con los colliders y se lo pasa a P2 si P2 es la que lo toca (ver HitFix.cs).
// 2) Los engranajes: al tocarlos P2, el juego mira y limpia PlayerData.isInvincible fuera del contexto de P2
//    (o sea, el de P1). El golpe a P2 quedaba "ignored: PlayerData.isInvincible", y P2 se quedaba pegada en
//    'Roar and Wound States: Wound Start' sin control, esperando un daño que no llegaba. Ahora el toque y el daño
//    del engranaje a P2 corren en el contexto de P2.
// 3) Red de seguridad: P2 más de 3 s en 'Wound Start' sin control -> se cancela esa FSM y recupera el control.
using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class DirectHitMark
{
	// >0 while a DamageHeroDirectly action runs (TakeDamage is called from inside it).
	internal static int Depth;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		foreach (string n in new[] { "DamageHeroDirectly", "DamageHeroDirectlyV2", "DamageHeroDirectlyV3" })
		{
			Type t = AccessTools.TypeByName("HutongGames.PlayMaker.Actions." + n);
			MethodInfo m = t != null ? AccessTools.DeclaredMethod(t, "OnEnter") : null;
			if (m != null)
			{
				yield return m;
			}
		}
	}

	// Not marked when the action runs in P1's own FSMs ('Roar and Wound States: Final Hit' after a real wound on
	// P1): that hit is P1's even if she drifted from the source.
	private static void Prefix(object __instance, out bool __state)
	{
		__state = false;
		try
		{
			GameObject owner = (__instance as HutongGames.PlayMaker.FsmStateAction)?.Fsm?.GameObject;
			HeroController p1 = HeroController.UnsafeInstance;
			if (owner != null && p1 != null && owner.transform.IsChildOf(p1.transform))
			{
				return;
			}
		}
		catch (Exception) { }
		__state = true;
		Depth++;
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state && Depth > 0) Depth--;
		return __exception;
	}
}

[HarmonyPatch]
internal static class CogP2Context
{
	private static bool inner;
	private static MethodInfo trigger, damage;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type t = AccessTools.TypeByName("CogMultiHitter");
		trigger = t != null ? AccessTools.DeclaredMethod(t, "OnTriggerEnter2D") : null;
		damage = t != null ? AccessTools.DeclaredMethod(t, "DamageHeroDirectly") : null;
		if (trigger != null) yield return trigger;
		if (damage != null) yield return damage;
	}

	private static HeroController P2() => Coop.P2Exists != null && Coop.P2Exists() ? Coop.P2Hero() : null;

	// Re-runs the original call inside P2's context when it concerns P2 and we aren't in it yet.
	private static bool Prefix(object __instance, object[] __args, MethodBase __originalMethod)
	{
		if (inner)
		{
			return true;
		}
		try
		{
			if (!Coop.Bind()) return true;
			HeroController p2 = P2();
			if (p2 == null || Coop.InP2())
			{
				return true;
			}
			HeroController hc = __args[0] as HeroController;
			if (hc == null && __args[0] is Collider2D col && col != null)
			{
				// Only the hero box (layer 20) counts for the cog; P2's slashes and tools also enter the trigger.
				if (col.gameObject.layer != 20) return true;
				hc = col.GetComponentInParent<HeroController>();
			}
			if (hc == null || hc != p2)
			{
				return true;
			}
			bool isDamage = __originalMethod.Name == "DamageHeroDirectly";
			Plugin.Log.LogInfo($"[Cog] {(isDamage ? "damage" : "touch")} from '{((Component)__instance).name}' on P2: running it in P2's context");
			inner = true;
			try
			{
				Coop.RunAs(p2, () => ((MethodInfo)__originalMethod).Invoke(__instance, __args));
			}
			catch (TargetInvocationException e)
			{
				// The original already ran (and threw) in P2's context: don't run it a second time.
				Plugin.Log.LogWarning("[Cog] the game's own code threw in P2's context: " + (e.InnerException ?? e));
			}
			finally
			{
				inner = false;
			}
			return false;
		}
		catch (Exception e)
		{
			inner = false;
			Plugin.Log.LogWarning("[Cog] P2 context failed, left as is: " + e.Message);
			return true;
		}
	}
}

internal static class WoundUnstick
{
	private static float stuckFor;
	private static readonly List<PlayMakerFSM> fsms = new List<PlayMakerFSM>();

	internal static void Tick()
	{
		if (!Coop.Bind()) return;
		HeroController p2 = Coop.P2Exists != null && Coop.P2Exists() ? Coop.P2Hero() : null;
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.cState.dead || p2.cState.hazardDeath || p2.cState.transitioning
			|| GameManager.instance == null || GameManager.instance.GameState != GameState.PLAYING)
		{
			stuckFor = 0f;
			return;
		}
		PlayMakerFSM roar = null;
		p2.GetComponents(fsms); // into a reused list: GetComponents<T>() makes a new array every frame
		foreach (PlayMakerFSM f in fsms)
		{
			if (f != null && f.FsmName == "Roar and Wound States")
			{
				roar = f;
			}
		}
		fsms.Clear();
		bool stuck = roar != null && roar.ActiveStateName == "Wound Start" && (p2.controlReqlinquished || !p2.acceptingInput);
		stuckFor = stuck ? stuckFor + Time.deltaTime : 0f;
		if (stuckFor < 3f)
		{
			return;
		}
		stuckFor = 0f;
		Plugin.Log.LogInfo("[Wound fix] P2 stuck 3s in 'Roar and Wound States: Wound Start' without control (a hit that never landed); giving control back");
		Unstick(p2, roar);
	}

	// Its own method: a lambda in Tick capturing p2 and roar made the compiler allocate their closure on every Tick.
	private static void Unstick(HeroController p2, PlayMakerFSM roar)
	{
		Coop.RunAs(p2, () =>
		{
			roar.SendEvent("FSM CANCEL");
			if (p2.controlReqlinquished) p2.RegainControl();
			if (!p2.acceptingInput) p2.AcceptInput();
			// 'Wound Start' leaves her without gravity and invincible (that is what swallowed the hit).
			p2.AffectedByGravity(true);
			Rigidbody2D rb = p2.GetComponent<Rigidbody2D>();
			if (rb != null && rb.gravityScale <= Mathf.Epsilon) rb.gravityScale = p2.DEFAULT_GRAVITY;
			if (PlayerData.instance != null) PlayerData.instance.isInvincible = false;
			p2.StartAnimationControl();
		});
	}
}

// Multi-hit attacks (whips etc.: FSM 'hornet_multi_wounder' on the enemy's hitbox children; boss slash hitboxes:
// FSM 'Multihitter', e.g. on 'Slash Collider', which sends 'MULTI WOUND 3' the same way). The hitbox's trigger
// reacts to any Hero Box but sends the wound to the PlayMaker global 'Hero', which the mod points at the enemy's
// current target, not at whoever touched it (Song_20: whip aimed at P1, P2 touched it, P1 got the wound). Here the
// trigger runs in the toucher's context, and the enemy's target is set to the toucher first.
[HarmonyPatch]
internal static class MultiWoundToucher
{
	private static bool inner;
	private static MethodInfo forceTarget, targetOf;
	// FSM names already reported by the unknown multi-hit diagnostic (logged once per name).
	private static readonly HashSet<string> reportedUnknown = new HashSet<string>();

	private static bool IsMultiWounder(string fsmName)
	{
		return string.Equals(fsmName, "hornet_multi_wounder", StringComparison.Ordinal)
			|| string.Equals(fsmName, "Multihitter", StringComparison.Ordinal);
	}

	private static IEnumerable<MethodBase> TargetMethods()
	{
		Type t = AccessTools.TypeByName("HutongGames.PlayMaker.Actions.Trigger2dEventLayer");
		forceTarget = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopTargeting"), "ForceTarget");
		targetOf = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopTargeting"), "TargetOf");
		foreach (string n in new[] { "DoTriggerEnter2D", "DoTriggerStay2D" })
		{
			MethodInfo m = t != null ? AccessTools.DeclaredMethod(t, n) : null;
			if (m != null) yield return m;
		}
	}

	// True if a hero's Hero Box (layer 20) overlaps one of the hitbox's enabled colliders.
	private static bool Touches(GameObject hitbox, HeroController h)
	{
		if (hitbox == null)
		{
			return false;
		}
		Collider2D[] own = hitbox.GetComponents<Collider2D>();
		foreach (Collider2D box in h.GetComponentsInChildren<Collider2D>())
		{
			if (box == null || !box.enabled || box.gameObject.layer != 20)
			{
				continue;
			}
			foreach (Collider2D c in own)
			{
				if (c == null || !c.enabled)
				{
					continue;
				}
				// An invalid result (a collider without shapes) reads as distance 0: it must not count as touching.
				ColliderDistance2D d = box.Distance(c);
				if (c.IsTouching(box) || (d.isValid && d.distance <= 0f))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool Prefix(HutongGames.PlayMaker.FsmStateAction __instance, Collider2D collisionInfo, MethodBase __originalMethod)
	{
		if (inner || collisionInfo == null)
		{
			return true;
		}
		try
		{
			if (__instance.Fsm == null)
			{
				return true;
			}
			string fsmName = __instance.Fsm.Name;
			if (!IsMultiWounder(fsmName))
			{
				// Diagnostic for other variants: one IndexOf per ordinary FSM, a log line once per new name.
				if (fsmName != null && fsmName.IndexOf("multi", StringComparison.OrdinalIgnoreCase) >= 0
					&& collisionInfo.gameObject.layer == 20 && reportedUnknown.Add(fsmName))
				{
					GameObject go = __instance.Fsm.GameObject;
					Plugin.Log.LogInfo("[Wound] unknown multi-hit FSM '" + fsmName + "' on '" + (go != null ? go.name : "?")
						+ "' touched a hero box; not handled");
				}
				return true;
			}
			if (collisionInfo.gameObject.layer != 20 || !Coop.Bind() || !Coop.P2Exists())
			{
				return true;
			}
			HeroController hero = collisionInfo.GetComponentInParent<HeroController>();
			HeroController p2 = Coop.P2Hero();
			if (hero == null || p2 == null || !hero.gameObject.activeInHierarchy || hero.cState.dead || hero.cState.hazardDeath)
			{
				return true;
			}
			HeroController toucher = hero;
			HutongGames.PlayMaker.Fsm fsm = __instance.Fsm;
			// Retarget only when the enemy isn't on the toucher already (stay fires every physics frame).
			HeroController target = targetOf?.Invoke(null, new object[] { fsm }) as HeroController;
			// Both inside the hitbox: the enemy keeps its current target, and the touch runs as the target (the
			// plain game path would send her the wound but check P1's invincibility and parry whoever she is).
			if (target != null && target != hero && target.gameObject.activeInHierarchy && !target.cState.dead
				&& !target.cState.hazardDeath && Touches(fsm.GameObject, target))
			{
				hero = target;
			}
			if (target != hero)
			{
				forceTarget?.Invoke(null, new object[] { fsm, hero, "touched the multi-hit trigger" });
			}
			string before = fsm.ActiveStateName;
			inner = true;
			try
			{
				Coop.RunAs(hero, () => ((MethodInfo)__originalMethod).Invoke(__instance, new object[] { collisionInfo }));
			}
			catch (TargetInvocationException e)
			{
				Plugin.Log.LogWarning("[Wound] multi-hit trigger threw: " + (e.InnerException ?? e));
			}
			finally
			{
				inner = false;
			}
			// Logged only when the touch did something (the FSM left 'Idle'): once per hit, never per stay frame.
			if (fsm.ActiveStateName != before)
			{
				string was = target == null ? "none" : target == p2 ? "P2" : "P1";
				string by = toucher == p2 ? "P2" : "P1";
				string ranAs = hero == toucher ? "her" : "the target (both inside the hitbox)";
				Plugin.Log.LogInfo($"[Wound] '{fsm.GameObjectName}' touched by {by} ({__originalMethod.Name}), enemy target was {was}; ran as {ranAs}: '{before}' -> '{fsm.ActiveStateName}'");
				// A zone hit that caught both: the wounded one got the full wound; the other one, inside the hitbox
				// too, takes a normal hit of 1. The enemy's target doesn't change.
				HeroController other = hero == p2 ? Coop.P1Hero() : p2;
				// Only on 'Hit' (the wound event was sent): not on a parry, a bell bind hit or the steam/hazard variant,
				// which deals its own damage 0.3 s later.
				if (fsm.ActiveStateName == "Hit" && other != null && other != hero && other.gameObject.activeInHierarchy
					&& !other.cState.dead && !other.cState.hazardDeath && Touches(fsm.GameObject, other))
				{
					GameObject src = fsm.GameObject;
					CollisionSide side = src.transform.position.x > other.transform.position.x ? CollisionSide.right : CollisionSide.left;
					Plugin.Log.LogInfo($"[Wound] '{fsm.GameObjectName}' caught both: {(other == p2 ? "P2" : "P1")} takes a hit of 1 too");
					// Deliberate: both touch the hitbox, so MultiHitSequence must not filter this hit for the non-owner.
					MultiHitSequence.AllowDepth++;
					try
					{
						Coop.RunAs(other, () => other.TakeDamage(src, side, 1, HazardType.ENEMY));
					}
					catch (Exception e)
					{
						// The trigger already ran: never fall through to the outer catch, which would run it again.
						Plugin.Log.LogWarning("[Wound] second hit failed: " + e);
					}
					finally
					{
						MultiHitSequence.AllowDepth--;
					}
				}
			}
			return false;
		}
		catch (Exception e)
		{
			inner = false;
			Plugin.Log.LogWarning("[Wound] toucher check failed, left as is: " + e.Message);
			return true;
		}
	}
}
