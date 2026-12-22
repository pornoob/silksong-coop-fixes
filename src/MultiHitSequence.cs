// Secuencias de golpe múltiple: cada una es de UNA sola jugadora.
//
// Un objeto que pega varias veces (p. ej. el 'Sprite' de los taladros/púas que lanza el taladrador pequeño de
// Coral_27/Coral_23, FSM 'FSM' estado 'Hit') manda 'MULTI HIT NO EFFECT' a "la heroína" (P1) y la FSM 'Roar and
// Wound States' de quien lo recibe hace el daño ('Damage Check 6' -> 'Multihit No Effect 2', DamageHeroDirectly).
// WoundStartFix redirigía bien el primer evento a P2 (la que tocó), pero justo después el objeto aparece pegado a
// P1 (gap P1 ~0, P2 = lo que antes era el gap de P1) y manda el evento otra vez: llegaba a P1 'Idle', la medida
// decía "P1 lo toca" y P1 recibía el daño sin haberlo tocado nunca. Un contacto en P2 = daño en las dos.
//
// Regla: el primer evento de un emisor fija la dueña (la que tocó, por la medida de WoundStartFix). Mientras dure
// la secuencia, todo lo que venga de ese emisor (más eventos a 'Roar and Wound States', DamageHeroDirectly en su
// FSM o en la FSM de herida de la otra, TakeQuickDamage) va solo a la dueña y a la otra se le suprime. Un toque
// real del cuerpo de la otra (golpe de contacto fuera de una FSM, con el gap dentro de la tolerancia) sí cuenta.
// La secuencia acaba cuando la FSM de herida de la dueña vuelve a 'Idle' y pasa un margen sin actividad, o si la
// dueña cae / desaparece. Al acabar deja una línea [Multi-hit] con los recuentos.
using System;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class MultiHitSequence
{
	// Margin after the owner's wound FSM is back in 'Idle' before the sequence is over.
	private const float Grace = 0.6f;
	// Without any follow-up for this long the sequence is over even if the owner's FSM stays busy.
	private const float MaxQuiet = 5f;
	// A body touch within this gap counts as a real contact of the other hero.
	internal const float Touch = 0.5f;

	internal sealed class Seq
	{
		internal GameObject Sender;
		internal string Name, Path;
		internal HeroController Owner;
		internal bool OwnerIsP1;
		internal float GapP1, GapP2;
		internal float Until, LastActivity;
		internal float Started; // unscaled time of the first event
		internal int Kept, Suppressed, Moved;
	}

	private static readonly List<Seq> active = new List<Seq>();
	// >0 while a deliberate second hit runs (MultiWoundToucher "caught both"): never filtered.
	internal static int AllowDepth;
	private static bool quickInner;

	internal static int Count => active.Count;

	private static string PathOf(Transform t)
	{
		string p = t.name;
		int depth = 0;
		for (Transform x = t.parent; x != null && depth < 4; x = x.parent, depth++)
		{
			p = x.name + "/" + p;
		}
		return p;
	}

	internal static void Begin(GameObject sender, HeroController owner, bool ownerIsP1, float gapP1, float gapP2)
	{
		if (sender == null || owner == null || Find(sender) != null)
		{
			return;
		}
		float now = Time.unscaledTime;
		active.Add(new Seq
		{
			Sender = sender,
			Name = sender.name,
			Path = PathOf(sender.transform),
			Owner = owner,
			OwnerIsP1 = ownerIsP1,
			GapP1 = gapP1,
			GapP2 = gapP2,
			Until = now + Grace,
			LastActivity = now,
			Started = now,
		});
	}

	internal static Seq Find(GameObject go)
	{
		if (go == null)
		{
			return null;
		}
		foreach (Seq s in active)
		{
			if (s.Sender != null && (s.Sender == go || go.transform.IsChildOf(s.Sender.transform)))
			{
				return s;
			}
		}
		return null;
	}

	private static void Touched(Seq s)
	{
		float now = Time.unscaledTime;
		s.LastActivity = now;
		s.Until = Mathf.Max(s.Until, now + Grace);
	}

	internal static void Kept(Seq s)
	{
		s.Kept++;
		Touched(s);
	}

	internal static void Suppressed(Seq s, bool moved)
	{
		s.Suppressed++;
		if (moved)
		{
			s.Moved++;
			s.Kept++;
		}
		Touched(s);
	}

	// Per frame (from WoundStartFix.Tick).
	internal static void Tick(Fsm p1Fsm, Fsm p2Fsm, Func<bool, bool> isDown)
	{
		if (active.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		for (int i = active.Count - 1; i >= 0; i--)
		{
			Seq s = active[i];
			HeroController o = s.Owner;
			string why = null;
			if (o == null || !o.gameObject.activeInHierarchy || o.cState.dead || o.cState.hazardDeath)
			{
				why = "owner gone";
			}
			else if (isDown(s.OwnerIsP1))
			{
				why = "owner down";
			}
			else
			{
				Fsm f = s.OwnerIsP1 ? p1Fsm : p2Fsm;
				bool busy = f != null && f.ActiveStateName != "Idle";
				if (busy && s.Sender != null && now - s.LastActivity < MaxQuiet)
				{
					s.Until = Mathf.Max(s.Until, now + Grace);
				}
				else if (now > s.Until)
				{
					why = null;
					End(i, null);
					continue;
				}
			}
			if (why != null)
			{
				End(i, why);
			}
		}
	}

	internal static void Clear()
	{
		for (int i = active.Count - 1; i >= 0; i--)
		{
			End(i, "cleared");
		}
	}

	private static void End(int i, string why)
	{
		Seq s = active[i];
		active.RemoveAt(i);
		Plugin.Log.LogInfo($"[Multi-hit] '{s.Name}' sequence -> {(s.OwnerIsP1 ? "P1" : "P2")} (gap P1 {s.GapP1:F2}, P2 {s.GapP2:F2}); {s.Kept} follow-ups kept, {s.Suppressed} suppressed for the other"
			+ (s.Moved > 0 ? $" ({s.Moved} of them moved to the owner)" : "") + $"; sender '{s.Path}'" + (why != null ? "; ended: " + why : ""));
	}

	private static bool HoldsSender(Fsm fsm, GameObject sender)
	{
		FsmGameObject[] vars = fsm?.Variables?.GameObjectVariables;
		if (vars == null)
		{
			return false;
		}
		foreach (FsmGameObject v in vars)
		{
			if (v != null && v.Value != null && v.Value == sender)
			{
				return true;
			}
		}
		return false;
	}

	internal enum Verdict { Allow, Suppress, Move }

	// A hit (TakeDamage with its damager, or TakeQuickDamage with go == null) about to land on hero.
	internal static Verdict Decide(HeroController hero, GameObject go, out HeroController owner)
	{
		owner = null;
		if (AllowDepth > 0 || active.Count == 0 || hero == null)
		{
			return Verdict.Allow;
		}
		Fsm exec = FsmExecutionStack.ExecutingFsm;
		GameObject execGo = exec?.GameObject;
		bool fromHeroFsm = execGo != null && execGo.transform.IsChildOf(hero.transform);
		Seq s = Find(go) ?? (fromHeroFsm ? null : Find(execGo));
		if (s == null && fromHeroFsm)
		{
			foreach (Seq x in active)
			{
				if (x.Sender != null && HoldsSender(exec, x.Sender))
				{
					s = x;
					break;
				}
			}
		}
		if (s == null)
		{
			return Verdict.Allow;
		}
		if (hero == s.Owner)
		{
			Kept(s);
			return Verdict.Allow;
		}
		// A real body touch by the other hero (contact hit outside any FSM, inside the tolerance) is her own hit.
		// (Buffered contact hits are applied a frame later: 1 unit of slack, as for the event's toucher.)
		if (exec == null && DirectHitMark.Depth == 0 && go != null && HitFixPatch.GapTo(hero, go) <= 1f)
		{
			return Verdict.Allow;
		}
		HeroController o = s.Owner;
		bool ownerOk = o != null && o.gameObject.activeInHierarchy && !o.cState.dead && !o.cState.hazardDeath && !o.cState.hazardRespawning;
		// From the sender's own FSM (it aims at "the hero" = P1): the owner takes it. From the other hero's wound
		// FSM (a sequence that leaked into her): dropped, the owner's own FSM deals the owner's damage.
		bool move = ownerOk && !fromHeroFsm && exec != null;
		Suppressed(s, move);
		owner = move ? o : null;
		return move ? Verdict.Move : Verdict.Suppress;
	}

	[HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeQuickDamage), new[] { typeof(int), typeof(bool), typeof(bool) })]
	private static class QuickDamagePatch
	{
		private static float nextInvulnLog;

		private static bool Prefix(HeroController __instance, int damageAmount, bool playEffects, bool allowFracturedMaskBreak)
		{
			if (WoundStartFix.Enabled == null || !WoundStartFix.Enabled.Value)
			{
				return true;
			}
			if (!quickInner && active.Count > 0)
			{
				// A running sequence decides first whose tick this is; a tick moved to the owner comes back in here.
				try
				{
					Verdict v = Decide(__instance, null, out HeroController owner);
					if (v == Verdict.Move)
					{
						quickInner = true;
						try
						{
							Coop.RunAs(owner, () => owner.TakeQuickDamage(damageAmount, playEffects, allowFracturedMaskBreak));
						}
						finally
						{
							quickInner = false;
						}
						return false;
					}
					if (v != Verdict.Allow)
					{
						return false;
					}
				}
				catch (Exception e)
				{
					Plugin.Log.LogWarning("[Multi-hit] quick damage check failed, left as is: " + e.Message);
					return true;
				}
			}
			try
			{
				// P2 shielded (i-frames, parry) takes no quick damage from her own multi-hit wound states: it cannot kill,
				// so at her last mask it left her alive at 0 health when the finishing hit was refused for the same shield.
				Fsm exec = FsmExecutionStack.ExecutingFsm;
				if (__instance != null && exec != null && exec.Name == "Roar and Wound States" && Coop.Bind() && Coop.P2Exists()
					&& ReferenceEquals(__instance, Coop.P2Hero()) && Shielded(__instance))
				{
					if (Time.unscaledTime >= nextInvulnLog)
					{
						nextInvulnLog = Time.unscaledTime + 5f;
						Plugin.Log.LogInfo("[Multi-hit] quick damage on P2 skipped: she is invulnerable (i-frames or parry)");
					}
					return false;
				}
			}
			catch (Exception e)
			{
				Plugin.Log.LogWarning("[Multi-hit] i-frames check failed, left as is: " + e.Message);
			}
			return true;
		}
	}

	// What makes the game refuse an enemy hit on this hero: quick damage ignores all of it.
	internal static bool Shielded(HeroController h)
	{
		return h != null && (h.cState.Invulnerable || h.cState.invulnerable || h.parryInvulnTimer > 0f);
	}
}
