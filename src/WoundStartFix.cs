// Herida o agarre de varios golpes que empieza en la jugadora equivocada.
//
// Los enemigos mandan el evento que arranca la herida ('Roar and Wound States': 'Wound Start', 'Multi Wound'...)
// a la global de PlayMaker 'Hero', que el mod apunta al objetivo actual del enemigo, no a quien tocó el ataque.
// Así P1 podía recibir la herida (y el daño de 'Final Hit') estando a 14 unidades, mientras la mordida tocaba a P2.
// Aquí, al llegar ese evento a la FSM 'Roar and Wound States' de una jugadora en 'Idle': si ella está lejos de los
// colliders del que lo manda y la otra los toca, el evento se le entrega a la otra (en su contexto) y el enemigo
// pasa a apuntarle. Cada inicio de herida/agarre queda en el log ([Wound start]) con las distancias.
// Candidato: cualquier salida de 'Idle' causada por una FSM ajena (rugidos excluidos), se llame como se llame
// el estado; no solo los estados con nombre de herida (con algún jefe el primer estado no lo tenía y nunca se veía).
// Hay enemigos que mandan el evento dos veces seguidas: si la otra ya lo recibió (no está en 'Idle'), la copia se descarta.
// Si la receptora está caída (capullo, llevada encima de la otra) y la otra, no caída, toca el ataque, se le entrega a la otra sin mirar la distancia de la caída.
// Si el evento sale dentro de un callback de trigger de PlayMaker (OnTriggerEnter2D/Stay2D), TriggerToucher sabe
// exactamente qué jugadora tocó: ese dato manda sobre la estimación por distancia (que falla con algunos hitboxes).
// Al redirigir, antes se copian a la FSM de la otra las variables GameObject que el enemigo escribió en la receptora (p. ej. el 'damager' de 'Final Hit'; sin él no hay daño y queda invencible); las que apuntan a una jugadora no.
// MultiWoundToucher (DirectHitFix.cs) cubre el camino de 'hornet_multi_wounder'; esto cubre los demás.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(Fsm), "ProcessEvent")]
internal static class WoundStartFix
{
	internal static ConfigEntry<bool> Enabled;

	private const string FsmName = "Roar and Wound States";
	// The toucher's gap may read up to this much at the event (a thrown drill's 'Sprite': P2 0.62, P1 9.71).
	private const float NearTouch = 1.0f;

	// The receiver isn't touching (beyond the small tolerance) and the other is touching and clearly nearer.
	private static bool OtherTouched(float gapMe, float gapThem)
	{
		return gapMe > MultiHitSequence.Touch && gapThem <= NearTouch && gapThem + 0.5f < gapMe;
	}

	// Cached "Roar and Wound States" of each hero; ProcessEvent only does work for these two.
	private static Fsm p1Fsm, p2Fsm;
	private static PlayMakerFSM p1Comp, p2Comp;
	private static HeroController p1Hero, p2Hero;

	private static bool inner;
	private static bool forceLooked;
	private static MethodInfo forceTarget;
	private static readonly List<Collider2D> colliders = new List<Collider2D>();
	private static readonly List<Collider2D> scratch = new List<Collider2D>();
	// The base mod's "down" (cocooned at 0 health, without cState.dead); same sources as Rescue.cs.
	private static bool downLooked;
	private static Func<bool> p1Down, p2Down;

	private static readonly Func<bool, bool> isDownFn = IsDown;

	// For GrabOwner.cs.
	internal static Fsm WoundFsm(bool p1) => p1 ? p1Fsm : p2Fsm;
	internal static bool IsDownFor(bool p1) => IsDown(p1);

	private static bool IsGrab(string dest, string evName)
	{
		return (dest != null && dest.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) >= 0)
			|| (evName != null && evName.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) >= 0);
	}

	private static bool IsDown(bool p1)
	{
		if (!downLooked)
		{
			downLooked = true;
			try
			{
				p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
				p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			}
			catch (Exception e)
			{
				Plugin.Log.LogWarning("[Wound start] down flags not found, treated as not down: " + e.Message);
			}
		}
		Func<bool> f = p1 ? p1Down : p2Down;
		return f != null && f();
	}

	// Per frame: re-resolve a hero's FSM only when that hero changed or its component is gone.
	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || !Coop.Bind())
		{
			if (MultiHitSequence.Count > 0)
			{
				MultiHitSequence.Clear();
			}
			return;
		}
		HeroController h1 = Coop.P1Hero() ?? HeroController.UnsafeInstance;
		HeroController h2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		Refresh(h1, ref p1Hero, ref p1Comp, ref p1Fsm);
		Refresh(h2, ref p2Hero, ref p2Comp, ref p2Fsm);
		MultiHitSequence.Tick(p1Fsm, p2Fsm, isDownFn);
	}

	private static void Refresh(HeroController h, ref HeroController cached, ref PlayMakerFSM comp, ref Fsm fsm)
	{
		if (h == null)
		{
			cached = null;
			comp = null;
			fsm = null;
			return;
		}
		if (ReferenceEquals(h, cached) && comp != null && fsm != null)
		{
			return;
		}
		cached = h;
		comp = null;
		fsm = null;
		foreach (PlayMakerFSM f in h.GetComponents<PlayMakerFSM>())
		{
			if (f != null && f.FsmName == FsmName)
			{
				comp = f;
				fsm = f.Fsm;
			}
		}
	}

	private static bool Usable(HeroController h)
	{
		return h != null && h.gameObject.activeInHierarchy && !h.cState.dead && !h.cState.hazardDeath && !h.cState.hazardRespawning;
	}

	// Destination of fsmEvent from the FSM's current state, in the same order PlayMaker uses (global first).
	private static string Destination(Fsm fsm, FsmEvent fsmEvent)
	{
		FsmTransition[] global = fsm.GlobalTransitions;
		if (global != null)
		{
			foreach (FsmTransition t in global)
			{
				if (t != null && t.FsmEvent == fsmEvent)
				{
					return t.ToState;
				}
			}
		}
		FsmState state = fsm.ActiveState;
		FsmTransition[] local = state?.Transitions;
		if (local != null)
		{
			foreach (FsmTransition t in local)
			{
				if (t != null && t.FsmEvent == fsmEvent)
				{
					return t.ToState;
				}
			}
		}
		return null;
	}

	private static bool IsWoundState(string s)
	{
		return s.IndexOf("Wound", StringComparison.OrdinalIgnoreCase) >= 0
			|| s.StartsWith("Multi", StringComparison.OrdinalIgnoreCase)
			|| s.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) >= 0;
	}

	private static bool OwnedBy(Fsm fsm, HeroController h)
	{
		MonoBehaviour owner = fsm.Owner;
		return owner != null && h != null && owner.transform.IsChildOf(h.transform);
	}

	private static float Gap(HeroController h, List<Collider2D> list)
	{
		Collider2D body = h.GetComponent<Collider2D>();
		if (body == null)
		{
			return 99f;
		}
		float best = 99f;
		foreach (Collider2D c in list)
		{
			if (c == null)
			{
				continue;
			}
			ColliderDistance2D d = body.Distance(c);
			if (d.isValid)
			{
				best = Mathf.Min(best, d.distance);
			}
		}
		return best;
	}

	private static void AddEnabled(GameObject go)
	{
		scratch.Clear();
		go.GetComponents(scratch);
		foreach (Collider2D c in scratch)
		{
			if (c != null && c.enabled)
			{
				colliders.Add(c);
			}
		}
		scratch.Clear();
	}

	[HarmonyPriority(Priority.Normal)]
	private static bool Prefix(Fsm __instance, FsmEvent fsmEvent, FsmEventData eventData, bool __runOriginal)
	{
		// Hot path: every FSM event in the game passes here.
		if (__instance == null || (__instance != p1Fsm && __instance != p2Fsm))
		{
			return true;
		}
		if (!__runOriginal || inner || fsmEvent == null || Enabled == null || !Enabled.Value)
		{
			return true;
		}
		bool flagSet = false;
		bool delivered = false;
		try
		{
			// A follow-up of a multi-hit sequence already running (MultiHitSequence.cs): owner only, in any state.
			if (MultiHitSequence.Count > 0)
			{
				Fsm exec = FsmExecutionStack.ExecutingFsm;
				MultiHitSequence.Seq seq = exec != null && exec != p1Fsm && exec != p2Fsm ? MultiHitSequence.Find(exec.GameObject) : null;
				if (seq != null && Coop.Bind() && Coop.P2Exists())
				{
					Fsm ownerFsm = seq.OwnerIsP1 ? p1Fsm : p2Fsm;
					if (__instance == ownerFsm)
					{
						MultiHitSequence.Kept(seq);
						return true;
					}
					HeroController owner = seq.Owner;
					HeroController notOwner = seq.OwnerIsP1 ? p2Hero : p1Hero;
					bool move = ownerFsm != null && Usable(owner) && !IsDown(seq.OwnerIsP1) && !MultiHitSequence.Shielded(owner);
					MultiHitSequence.Suppressed(seq, move);
					if (move)
					{
						inner = true;
						flagSet = true;
						delivered = true;
						Deliver(exec, __instance, notOwner, owner, ownerFsm, fsmEvent, eventData);
					}
					return false;
				}
			}
			if (__instance.ActiveStateName != "Idle" || !Coop.Bind() || !Coop.P2Exists())
			{
				return true;
			}
			bool receiverIsP1 = __instance == p1Fsm;
			HeroController receiver = receiverIsP1 ? p1Hero : p2Hero;
			HeroController other = receiverIsP1 ? p2Hero : p1Hero;
			Fsm otherFsm = receiverIsP1 ? p2Fsm : p1Fsm;
			if (!Usable(receiver) || !Usable(other) || otherFsm == null)
			{
				return true;
			}
			string dest = Destination(__instance, fsmEvent);
			if (dest == null)
			{
				return true;
			}

			// Quién lo manda, antes de mirar el nombre (sin construir textos todavía).
			Fsm sender = FsmExecutionStack.ExecutingFsm;
			bool fromOwn = sender != null && (sender == __instance || OwnedBy(sender, receiver));
			bool fromOther = sender != null && !fromOwn && OwnedBy(sender, other);
			bool canRedirect = sender != null && !fromOwn && !fromOther;

			// Candidato: nombre de herida, o cualquier salida de 'Idle' causada por una FSM ajena. Los rugidos no.
			string evName = fsmEvent.Name ?? "";
			bool named = IsWoundState(dest) || IsWoundState(evName);
			bool roar = dest.IndexOf("Roar", StringComparison.OrdinalIgnoreCase) >= 0
				|| evName.IndexOf("Roar", StringComparison.OrdinalIgnoreCase) >= 0;
			if (roar || (!named && !canRedirect))
			{
				return true;
			}

			// A wound/grab start (or an unknown external exit from 'Idle') on a hero: from here on the cost is fine.
			string me = receiverIsP1 ? "P1" : "P2";
			string them = receiverIsP1 ? "P2" : "P1";
			string senderDesc;
			if (sender == null)
			{
				senderDesc = "code (no executing FSM)";
			}
			else if (fromOwn)
			{
				senderDesc = "her own FSM";
			}
			else if (fromOther)
			{
				senderDesc = "the other hero's FSM";
			}
			else
			{
				GameObject sgo = sender.GameObject;
				senderDesc = (sgo != null ? sgo.name : "?") + "/" + sender.Name + " state '" + sender.ActiveStateName + "'";
			}

			colliders.Clear();
			string source = "none";
			float gapMe = 99f, gapThem = 99f;
			bool hostile = false;
			if (canRedirect)
			{
				GameObject sgo = sender.GameObject;
				if (sgo != null)
				{
					// Unión: colliders propios + los de cada DamageHero hijo (repetidos no importan, el gap es un mínimo).
					AddEnabled(sgo);
					int own = colliders.Count;
					DamageHero[] dhs = sgo.GetComponentsInChildren<DamageHero>(false);
					HealthManager hm = sgo.GetComponentInParent<HealthManager>();
					// Enemigo = tiene algún DamageHero o cuelga de un HealthManager; palancas y cinemáticas no.
					hostile = dhs.Length > 0 || hm != null;
					foreach (DamageHero dh in dhs)
					{
						if (dh != null)
						{
							AddEnabled(dh.gameObject);
						}
					}
					int children = colliders.Count - own;
					if (own > 0 && children > 0)
					{
						source = "own+DamageHero children";
					}
					else if (own > 0)
					{
						source = "own";
					}
					else if (children > 0)
					{
						source = "DamageHero children";
					}
					else
					{
						// Nada en el que lo manda: probar la raíz del enemigo (su HealthManager) y sus DamageHero.
						if (hm != null)
						{
							AddEnabled(hm.gameObject);
							foreach (DamageHero dh in hm.gameObject.GetComponentsInChildren<DamageHero>(false))
							{
								if (dh != null)
								{
									AddEnabled(dh.gameObject);
								}
							}
							if (colliders.Count > 0)
							{
								source = "enemy root";
							}
						}
					}
				}
				if (colliders.Count > 0)
				{
					gapMe = Gap(receiver, colliders);
					gapThem = Gap(other, colliders);
				}
			}
			int used = colliders.Count;
			colliders.Clear();

			string decision;
			bool redirect = false;
			bool drop = false;
			bool receiverDown = IsDown(receiverIsP1);
			bool otherDown = IsDown(!receiverIsP1);
			// Toucher exacto del callback de trigger en curso: manda sobre la estimación por distancia.
			HeroController toucher = canRedirect ? TriggerToucher.Current : null;
			bool toucherIsMe = toucher != null && ReferenceEquals(toucher, receiver);
			bool toucherIsThem = toucher != null && ReferenceEquals(toucher, other);
			string toucherDesc = toucherIsMe ? me : toucherIsThem ? them : "none";
			bool decided = false;
			decision = null;
			if ((toucherIsMe || toucherIsThem) && (named || hostile))
			{
				decided = true;
				if (toucherIsMe)
				{
					if (!receiverDown)
					{
						decision = "left as is: " + me + " touched the trigger";
					}
					else
					{
						decision = "dropped: the downed " + me + " touched the trigger";
						drop = true;
					}
				}
				else if (otherDown)
				{
					decision = "dropped: only the downed " + them + " touched the trigger";
					drop = true;
				}
				else
				{
					string otherState = otherFsm.ActiveStateName;
					if (otherState == "Idle")
					{
						decision = "redirected to " + them + " (touched the trigger)";
						redirect = true;
					}
					else
					{
						decision = "dropped: " + them + " touched the trigger and already has it ('" + otherState + "')";
						drop = true;
					}
				}
			}
			if (!decided)
			{
			if (receiverDown)
			{
				if (canRedirect && used > 0 && (named || hostile) && !otherDown && gapThem <= NearTouch)
				{
					string otherState = otherFsm.ActiveStateName;
					if (otherState == "Idle")
					{
						decision = "redirected to " + them + " (receiver is down)";
						redirect = true;
					}
					else
					{
						decision = "dropped: receiver is down and " + them + " already has it ('" + otherState + "')";
						drop = true;
					}
				}
				else
				{
					decision = "left as is: receiver is down";
				}
			}
			else if (canRedirect && used > 0 && OtherTouched(gapMe, gapThem) && !(named || hostile))
			{
				decision = "left as is: sender is not an enemy";
			}
			else if (canRedirect && used > 0 && OtherTouched(gapMe, gapThem) && (named || hostile) && otherDown)
			{
				decision = "dropped: only the downed " + them + " touched it";
				drop = true;
			}
			else if (canRedirect && used > 0 && OtherTouched(gapMe, gapThem) && (named || hostile))
			{
				string otherState = otherFsm.ActiveStateName;
				if (otherState != "Idle")
				{
					decision = "dropped: " + them + " already has it ('" + otherState + "')";
					drop = true;
				}
				else
				{
					decision = "redirected to " + them;
					redirect = true;
				}
			}
			else
			{
				decision = "left as is";
			}
			}

			// The other hero is in i-frames (just freed from the cocoon, just hit...): she takes nothing. Handing her the
			// sequence anyway let its quick damage (which ignores i-frames) bring her to 0 health while the finishing hit
			// (which respects them) was refused: alive with no masks.
			bool shieldedDrop = false;
			if (redirect && other != null && MultiHitSequence.Shielded(other))
			{
				redirect = false;
				drop = true;
				shieldedDrop = true; // the sequence is still hers: its follow-ups must not fall on the other hero
				decision = "dropped: " + them + " touched it but is invulnerable (i-frames)";
			}

			Plugin.Log.LogInfo($"[Wound start] {me} got '{fsmEvent.Name}' -> '{dest}' from {senderDesc}; {used} collider(s) ({source}); named {named}; hostile {hostile}; trigger toucher {toucherDesc}; gap {me} {gapMe:F2}, {them} {gapThem:F2}; in P2 context {Coop.InP2()}; {decision}");

			// The first event of a sequence fixes its owner: every follow-up from this sender goes to her only.
			if (canRedirect && (named || hostile) && sender.GameObject != null)
			{
				HeroController owner = redirect || shieldedDrop || (drop && decision.Contains("already has it")) ? other : drop ? null : receiver;
				if (owner != null)
				{
					bool ownerIsP1 = ReferenceEquals(owner, p1Hero);
					MultiHitSequence.Begin(sender.GameObject, owner, ownerIsP1, receiverIsP1 ? gapMe : gapThem, receiverIsP1 ? gapThem : gapMe);
				}
			}

			// A grab that stays with the hero who received it is hers to the end (GrabOwner.cs).
			if (canRedirect && !redirect && (named || hostile) && IsGrab(dest, evName))
			{
				if (!drop)
				{
					GrabOwner.Assign(sender, receiver, receiverIsP1, "took '" + evName + "'", true);
				}
				else
				{
					Plugin.Log.LogWarning($"[Grab owner] grab start '{evName}' from '{sender.GameObjectName}' dropped ({decision}): its FSM goes on with its current target");
				}
			}
			if (drop)
			{
				return false;
			}
			if (!redirect)
			{
				return true;
			}
			inner = true;
			flagSet = true;
			delivered = true;
			Deliver(sender, __instance, receiver, other, otherFsm, fsmEvent, eventData);
			return false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Wound start] check failed, " + (delivered ? "already delivered to the other hero, original receiver skipped: " : "left as is: ") + e);
			return !delivered;
		}
		finally
		{
			if (flagSet)
			{
				inner = false;
			}
		}
	}

	// Kept out of Prefix: a lambda capturing Prefix's parameters would allocate its closure on every FSM event.
	private static void Deliver(Fsm sender, Fsm receiverFsm, HeroController receiver, HeroController other, Fsm otherFsm, FsmEvent ev, FsmEventData data)
	{
		// Copy the enemy-written GameObject variables (e.g. the damager read by 'Final Hit') to the other hero's FSM.
		try
		{
			int copied = 0;
			string firstName = null, firstValue = null;
			FsmGameObject[] vars = receiverFsm.Variables.GameObjectVariables;
			FsmVariables otherVars = otherFsm.Variables;
			foreach (FsmGameObject v in vars)
			{
				if (v == null || string.IsNullOrEmpty(v.Name))
				{
					continue;
				}
				GameObject value = v.Value;
				if (value == null)
				{
					continue;
				}
				Transform t = value.transform;
				if ((receiver != null && t.IsChildOf(receiver.transform)) || (other != null && t.IsChildOf(other.transform)))
				{
					continue;
				}
				FsmGameObject target = otherVars.FindFsmGameObject(v.Name);
				if (target == null || target.Value == value)
				{
					continue;
				}
				target.Value = value;
				if (copied == 0)
				{
					firstName = v.Name;
					firstValue = value.name;
				}
				copied++;
			}
			if (copied > 0)
			{
				string to = ReferenceEquals(other, p1Hero) ? "P1" : "P2";
				Plugin.Log.LogInfo($"[Wound start] sender variables copied to {to}: {copied} (e.g. '{firstName}' = '{firstValue}')");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Wound start] copying sender variables failed (event still delivered): " + e.Message);
		}

		if (GrabOwner.On && IsGrab(Destination(otherFsm, ev), ev.Name)
			&& GrabOwner.Assign(sender, other, ReferenceEquals(other, p1Hero), "touched the grab, redirected", true))
		{
			Coop.RunAs(other, () => otherFsm.ProcessEvent(ev, data));
			return;
		}
		if (!forceLooked)
		{
			forceLooked = true;
			forceTarget = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopTargeting"), "ForceTarget");
		}
		try
		{
			forceTarget?.Invoke(null, new object[] { sender, other, "touched the wound hitbox" });
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Wound start] retargeting the enemy failed (event still delivered): " + (e.InnerException ?? e).Message);
		}
		HandGrabWindow(sender, other, otherFsm, ev);
		Coop.RunAs(other, () => otherFsm.ProcessEvent(ev, data));
	}

	private static bool grabLooked;
	private static Action<Fsm> grabBegin;
	private static Action<Fsm, string> grabEnd;
	private static Func<Fsm, bool> grabHolds;
	private static Func<bool> grabHoldingP2;

	// A grab ('Hero Grab'...) handed to the other hero must take the enemy's FSM with it. Its later states drive the
	// grabbed hero through HeroController.instance and the 'Hero' global (take control, hide the body, carry, kill):
	// left in P1's context they hit P1 while P2's wound FSM plays the grab (Aqueduct_07: P2 carried up and killed by a
	// Swamp Barnacle, P1 left hidden with no control). The co-op mod already has that tool for grabs its own check
	// sends to P2: a grab window (CoopGrab.Begin), during which the enemy's FSM runs in P2 context until P2 is released
	// (or 1.5 s if the grab never takes hold). Handed to P2: open one; handed back to P1: close the mod's window.
	private static void HandGrabWindow(Fsm sender, HeroController other, Fsm otherFsm, FsmEvent ev)
	{
		try
		{
			if (sender == null || other == null || ev == null)
			{
				return;
			}
			string dest = Destination(otherFsm, ev) ?? "";
			string evName = ev.Name ?? "";
			if (dest.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) < 0 && evName.IndexOf("Grab", StringComparison.OrdinalIgnoreCase) < 0)
			{
				return;
			}
			if (!grabLooked)
			{
				grabLooked = true;
				try
				{
					Type t = AccessTools.TypeByName("SilksongCoop.CoopGrab");
					grabBegin = AccessTools.MethodDelegate<Action<Fsm>>(AccessTools.Method(t, "Begin", new[] { typeof(Fsm) }));
					grabEnd = AccessTools.MethodDelegate<Action<Fsm, string>>(AccessTools.Method(t, "End", new[] { typeof(Fsm), typeof(string) }));
					grabHolds = AccessTools.MethodDelegate<Func<Fsm, bool>>(AccessTools.Method(t, "Holds", new[] { typeof(Fsm) }));
					grabHoldingP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, "HoldingP2"));
				}
				catch (Exception e)
				{
					// Only a binding failure turns the hand-over off for good; a throw from a call below does not.
					grabBegin = null;
					Plugin.Log.LogWarning("[Wound start] SilksongCoop.CoopGrab not found, grab hand-over off: " + (e.InnerException ?? e).Message);
				}
			}
			if (grabBegin == null || grabEnd == null || grabHolds == null || grabHoldingP2 == null)
			{
				return;
			}
			bool toP2 = ReferenceEquals(other, p2Hero);
			bool held = grabHolds(sender);
			GameObject go = sender.GameObject;
			string name = (go != null ? go.name : "?") + "/" + sender.Name;
			if (toP2 && !held)
			{
				grabBegin(sender);
				Plugin.Log.LogInfo($"[Wound start] grab '{evName}' -> '{dest}' handed to P2: '{name}' runs in P2 context (the mod's grab window) so it holds P2, not P1");
			}
			else if (!toP2 && held && !grabHoldingP2())
			{
				// (Not while one of the mod's windows has really taken hold of P2: then P2 is the one being carried.)
				grabEnd(sender, "grab handed to P1 (she touched it)");
				Plugin.Log.LogInfo($"[Wound start] grab '{evName}' -> '{dest}' handed to P1: the mod's P2 grab window of '{name}' closed, so it holds P1");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Wound start] grab window hand-over failed, enemy FSM stays in its context: " + (e.InnerException ?? e).Message);
		}
	}
}

// Who is touching right now: set while PlayMaker's Fsm.OnTriggerEnter2D/OnTriggerStay2D runs, from the collider
// argument (a hero's Hero Box, layer 20, or the 'Player' layer). WoundStartFix reads it to know the exact toucher.
[HarmonyPatch]
internal static class TriggerToucher
{
	private static HeroController current;
	private static int playerLayer = int.MinValue;

	internal static HeroController Current => current;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		playerLayer = LayerMask.NameToLayer("Player");
		bool any = false;
		foreach (string n in new[] { "OnTriggerEnter2D", "OnTriggerStay2D" })
		{
			MethodInfo m = AccessTools.DeclaredMethod(typeof(Fsm), n, new[] { typeof(Collider2D) });
			if (m != null)
			{
				any = true;
				yield return m;
			}
		}
		if (!any)
		{
			Plugin.Log.LogWarning("[Wound start] Fsm.OnTriggerEnter2D/OnTriggerStay2D not found: exact trigger toucher unavailable, distance guess only");
		}
	}

	// Hot path: every PlayMaker trigger callback in the game.
	private static void Prefix(Collider2D __0, out HeroController __state)
	{
		__state = current;
		if (__0 != null)
		{
			int layer = __0.gameObject.layer;
			if (layer == 20 || layer == playerLayer)
			{
				current = __0.GetComponentInParent<HeroController>();
				return;
			}
		}
		current = null;
	}

	private static void Finalizer(HeroController __state)
	{
		current = __state;
	}
}
