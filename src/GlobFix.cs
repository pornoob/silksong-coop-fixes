// Saliva de los mosquitos de la losa (Slab Fly Glob, Slab_03/Slab_22): su FSM 'Control' atrapa siempre a P1 (usa
// HeroController.instance); si tocaba a P2, el "Event pull" del mod traía a P1 al glob, y luego el "cutscene follow"
// arrastraba a P2 junto a P1 atrapada: las dos quedaban presas. Aquí el glob es de quien lo toca primero: si es P2,
// su FSM entera corre en contexto de P2 hasta que el glob desaparece (sin pull de P1); si es P1, el follow no arranca
// y P2 sigue libre donde está. El otro jugador ya no dispara ese glob. Logs: [Trap], y una vez [Trap dump] de la FSM.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class GlobFix
{
	internal static ConfigEntry<bool> Enabled;

	// Trap objects: GameObject name prefix + PlayMaker FSM name. Add more traps here.
	// Life: a claim older than this is stale (e.g. pooled object reused without OnDisable).
	// EndState: for traps that stay in the scene after use, the claim ends when the FSM leaves this state.
	private sealed class Kind
	{
		public string Prefix, FsmName, EndState;
		public float Life;
		// The trap hears its detector through the PlayMaker *stay* proxy (every physics step while a hero is inside).
		public bool Stay;
		// Not something that holds P2 (the lure she casts): P2Held doesn't count it.
		public bool NotHeld;
	}

	private static readonly Kind[] Traps =
	{
		new Kind { Prefix = "Slab Fly Glob", FsmName = "Control", Life = 30f },
		// Bay_02 (DLC), spat by 'Bay Gull Large': 'Hero Caught' -> 'Release Hero' with a 2-damage burst, all through
		// HeroController.instance; same child 'Hero Detector' proxy. P2's touch used to pull P1 into it.
		new Kind { Prefix = "Bay Gull Glob", FsmName = "Control", Life = 30f },
		// Bay_Fort (DLC) cannons the heroes climb into ('Pirate_Cannon_Cart Variant', 'Pirate_Cannon_Mounted'):
		// 'Capture Hero' -> 'Fire' -> 'Fire End' (RegainControl), about 2.5 s; the cannon stays in the scene.
		new Kind { Prefix = "Pirate_Cannon_", FsmName = "cannon_control", EndState = "Fire End", Life = 30f, Stay = true },
	};

	private sealed class Claim
	{
		public Fsm Fsm;
		public Kind Kind;
		public string Name;
		public bool P2;
		public float Time;
		public bool OtherLogged, HoldLogged, PullLogged, DropLogged;
	}

	private static readonly List<Claim> claims = new List<Claim>();
	internal static int P2Claims;

	// Trigger proxy instance id -> trap FSM (null: not a trap). Trap FSM cache by instance.
	private static readonly Dictionary<int, Fsm> proxies = new Dictionary<int, Fsm>();
	private static readonly Dictionary<Fsm, bool> trapFsms = new Dictionary<Fsm, bool>();
	private static readonly HashSet<string> dumped = new HashSet<string>();
	private static readonly HashSet<Fsm> pullLogged = new HashSet<Fsm>();

	private static bool looked, broken;
	private static Func<bool> p1Down, p2Down, p2Parked, cutsceneActive;

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			cutsceneActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"));
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Trap] SilksongCoop internals not found, trap fix off: " + e.Message);
		}
		return !broken;
	}

	private static bool On => Enabled != null && Enabled.Value;

	private static string P(bool p2) => p2 ? "P2" : "P1";

	// The one place that says what a trap is.
	private static bool Matches(string objectName, string fsmName) => KindOf(objectName, fsmName) != null;

	private static Kind KindOf(string objectName, string fsmName)
	{
		for (int i = 0; i < Traps.Length; i++)
		{
			if ((fsmName == null || fsmName == Traps[i].FsmName) && objectName.StartsWith(Traps[i].Prefix, StringComparison.Ordinal))
			{
				return Traps[i];
			}
		}
		return null;
	}

	private static bool IsTrap(Fsm fsm)
	{
		if (fsm == null)
		{
			return false;
		}
		if (!trapFsms.TryGetValue(fsm, out bool trap))
		{
			GameObject go = fsm.GameObject;
			trap = go != null && Matches(go.name, fsm.Name);
			if (trapFsms.Count > 2048)
			{
				trapFsms.Clear();
			}
			trapFsms[fsm] = trap;
		}
		return trap;
	}

	// The trap FSM a trigger proxy feeds (the proxy sits on a child such as 'Hero Detector'), or null.
	private static Fsm TrapOf(Component proxy)
	{
		int id = proxy.GetInstanceID();
		if (proxies.TryGetValue(id, out Fsm cached))
		{
			return cached;
		}
		Fsm found = null;
		for (Transform t = proxy.transform; t != null && found == null; t = t.parent)
		{
			if (!Matches(t.name, null))
			{
				continue;
			}
			foreach (PlayMakerFSM pm in t.GetComponents<PlayMakerFSM>())
			{
				if (pm != null && pm.Fsm != null && Matches(t.name, pm.FsmName))
				{
					found = pm.Fsm;
					break;
				}
			}
		}
		if (proxies.Count > 1024)
		{
			proxies.Clear();
		}
		proxies[id] = found;
		return found;
	}

	private static Claim Find(Fsm fsm)
	{
		for (int i = claims.Count - 1; i >= 0; i--)
		{
			Claim c = claims[i];
			if (c.Fsm != fsm)
			{
				continue;
			}
			if (Time.time - c.Time <= c.Kind.Life)
			{
				return c;
			}
			Remove(i, $"stale after {c.Kind.Life:0}s");
		}
		return null;
	}

	private static void Remove(int i, string why)
	{
		Claim c = claims[i];
		claims.RemoveAt(i);
		if (c.P2)
		{
			P2Claims--;
		}
		Plugin.Log.LogInfo($"[Trap] '{c.Name}' released from {P(c.P2)} ({why}, after {Time.time - c.Time:0.0}s)");
	}

	private static string WhyNotP2(HeroController p1, HeroController p2)
	{
		if (p2 == null || p2Parked() || !p2.gameObject.activeInHierarchy)
		{
			return "P2 not out";
		}
		if (p2Down() || p2.cState.dead || p2.cState.hazardDeath || p2.cState.hazardRespawning)
		{
			return "P2 down or respawning";
		}
		if (p1 == null || p1Down())
		{
			return "P1 down";
		}
		if (p2.cState.transitioning || p1.cState.transitioning)
		{
			return "room change";
		}
		if (cutsceneActive())
		{
			return "the mod's cutscene follow is running";
		}
		return null;
	}

	// Prefix on PlayMakerTriggerEnter2D.OnTriggerEnter2D, after the mod's own guard. Runs for every PlayMaker
	// enter-trigger proxy: only hero bodies get past the first checks.
	internal static void OnTriggerEnter(Component proxy, Collider2D other, ref bool runOriginal)
	{
		if (other == null || !On)
		{
			return;
		}
		int layer = other.gameObject.layer;
		if ((layer != 9 && layer != 20) || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return;
		}
		Fsm fsm = TrapOf(proxy);
		if (fsm == null)
		{
			return;
		}
		Kind k = fsm.GameObject != null ? KindOf(fsm.GameObject.name, fsm.Name) : null;
		if (k != null && k.Stay)
		{
			// Stay traps are claimed in OnTriggerStay, only when they really take the hero.
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		bool isP2;
		if (p2 != null && other.transform.IsChildOf(p2.transform))
		{
			isP2 = true;
		}
		else if (p1 != null && other.transform.IsChildOf(p1.transform))
		{
			isP2 = false;
		}
		else
		{
			return;
		}
		Claim c = Find(fsm);
		if (c != null)
		{
			if (c.P2 != isP2)
			{
				// The other player touching a glob that already holds someone: it must not start again on her.
				runOriginal = false;
				if (!c.OtherLogged)
				{
					c.OtherLogged = true;
					Plugin.Log.LogInfo($"[Trap] '{c.Name}' touched by {P(isP2)}: ignored, it already belongs to {P(c.P2)}");
				}
			}
			return;
		}
		string name = fsm.GameObject != null ? fsm.GameObject.name : fsm.Name;
		if (!isP2)
		{
			if (!runOriginal)
			{
				return;
			}
			Add(fsm, name, false);
			Plugin.Log.LogInfo($"[Trap] '{name}' touched by P1: stays on P1; the mod's cutscene follow is held off while it holds her, P2 keeps her control and place");
			Dump(fsm, name);
			return;
		}
		string why = WhyNotP2(p1, p2);
		if (why != null)
		{
			// Left alone, P2's touch would make the glob trap P1 (its actions use HeroController.instance).
			runOriginal = false;
			Plugin.Log.LogInfo($"[Trap] '{name}' touched by P2: ignored ({why}); P1 is not trapped for it");
			return;
		}
		bool forced = !runOriginal;
		runOriginal = true;
		Add(fsm, name, true);
		Plugin.Log.LogInfo($"[Trap] '{name}' touched by P2: its FSM '{fsm.Name}' runs in P2 context until the glob goes away (P2 trapped where she is, no Event pull of P1)"
			+ (forced ? "; the mod had ignored P2's body, let through" : ""));
		Dump(fsm, name);
	}

	// Stay traps (cannons). The stay proxy fires every physics step, also while the FSM ignores it, so the claim is
	// tentative: it is made before the proxy runs (a P2 touch then runs the FSM in P2 context) and kept only if the
	// FSM changed state during the call (it captured her). pending/pendingState carry it to AfterTriggerStay.
	private static Claim pending;
	private static string pendingState;
	private static float staySkipLog = -100f;

	internal static void OnTriggerStay(Component proxy, Collider2D other, ref bool runOriginal)
	{
		pending = null;
		if (other == null || !On)
		{
			return;
		}
		int layer = other.gameObject.layer;
		if ((layer != 9 && layer != 20) || !Coop.Bind() || !Coop.P2Exists() || !Look())
		{
			return;
		}
		Fsm fsm = TrapOf(proxy);
		if (fsm == null || fsm.GameObject == null)
		{
			return;
		}
		Kind kind = KindOf(fsm.GameObject.name, fsm.Name);
		if (kind == null || !kind.Stay)
		{
			return;
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		bool isP2;
		if (p2 != null && other.transform.IsChildOf(p2.transform))
		{
			isP2 = true;
		}
		else if (p1 != null && other.transform.IsChildOf(p1.transform))
		{
			isP2 = false;
		}
		else
		{
			return;
		}
		Claim c = Find(fsm);
		if (c != null)
		{
			if (c.P2 != isP2)
			{
				runOriginal = false;
				if (!c.OtherLogged)
				{
					c.OtherLogged = true;
					Plugin.Log.LogInfo($"[Trap] '{c.Name}' touched by {P(isP2)}: ignored, it already belongs to {P(c.P2)}");
				}
			}
			return;
		}
		if (!isP2)
		{
			if (!runOriginal)
			{
				return;
			}
		}
		else
		{
			string why = WhyNotP2(p1, p2);
			if (why != null)
			{
				runOriginal = false;
				if (Time.time - staySkipLog > 5f)
				{
					staySkipLog = Time.time;
					Plugin.Log.LogInfo($"[Trap] '{fsm.GameObject.name}' touched by P2: ignored ({why}); P1 is not taken for it");
				}
				return;
			}
			runOriginal = true;
		}
		Add(fsm, fsm.GameObject.name, isP2);
		pending = claims[claims.Count - 1];
		pendingState = fsm.ActiveStateName;
	}

	internal static void AfterTriggerStay()
	{
		Claim c = pending;
		if (c == null)
		{
			return;
		}
		pending = null;
		int i = claims.IndexOf(c);
		if (i < 0)
		{
			return;
		}
		string now = c.Fsm.ActiveStateName;
		if (now == pendingState)
		{
			// The FSM didn't react to this touch: no claim.
			claims.RemoveAt(i);
			if (c.P2)
			{
				P2Claims--;
			}
			return;
		}
		Plugin.Log.LogInfo(c.P2
			? $"[Trap] '{c.Name}' took P2 ('{pendingState}' -> '{now}'): its FSM '{c.Fsm.Name}' runs in P2 context until it lets her go (no Event pull of P1)"
			: $"[Trap] '{c.Name}' took P1 ('{pendingState}' -> '{now}'): stays on P1; the mod's cutscene follow is held off while it holds her, P2 keeps her control and place");
		Dump(c.Fsm, c.Name);
	}

	private static void Add(Fsm fsm, string name, bool p2)
	{
		Kind kind = (fsm.GameObject != null ? KindOf(fsm.GameObject.name, fsm.Name) : null) ?? Traps[0];
		claims.Add(new Claim { Fsm = fsm, Kind = kind, Name = name, P2 = p2, Time = Time.time });
		if (p2)
		{
			P2Claims++;
		}
	}

	// Prefix of the Fsm entry points (hot: every FSM, every frame). Only called while P2Claims > 0. No allocations.
	internal static bool EnterFor(Fsm fsm)
	{
		for (int i = 0; i < claims.Count; i++)
		{
			Claim c = claims[i];
			if (c.Fsm != fsm)
			{
				continue;
			}
			if (!c.P2 || Coop.InP2() || Time.time - c.Time > c.Kind.Life || !Coop.P2Exists() || Coop.P2Hero() == null)
			{
				return false;
			}
			Coop.EnterP2();
			return true;
		}
		return false;
	}

	// Postfix of PlayMakerFSM.OnDisable: a glob going away (burst, pooled, scene unload) ends its claim.
	internal static void OnFsmDisabled(PlayMakerFSM pm)
	{
		if (claims.Count == 0 || pm == null)
		{
			return;
		}
		Fsm fsm = pm.Fsm;
		for (int i = claims.Count - 1; i >= 0; i--)
		{
			if (claims[i].Fsm == fsm)
			{
				Remove(i, "glob gone");
			}
		}
	}

	// Postfix of Fsm.ExitState: a trap that stays in the scene (a cannon) lets go when its FSM leaves its end state.
	internal static void OnExitState(Fsm fsm, FsmState state)
	{
		if (state == null)
		{
			return;
		}
		for (int i = claims.Count - 1; i >= 0; i--)
		{
			Claim c = claims[i];
			if (c.Fsm == fsm && c.Kind.EndState != null && state.Name == c.Kind.EndState)
			{
				Remove(i, "left '" + c.Kind.EndState + "'");
			}
		}
	}

	internal static bool AnyClaims => claims.Count > 0;

	// For FishingFix: an object P2 made (her Linecaster lure) runs its FSM in P2 context until it is disabled.
	private static readonly Kind OwnObject = new Kind { Prefix = "", FsmName = "", Life = 3600f, NotHeld = true };

	internal static bool ClaimForP2(Fsm fsm, string name)
	{
		if (fsm == null || Live(fsm) != null)
		{
			return false;
		}
		claims.Add(new Claim { Fsm = fsm, Kind = OwnObject, Name = name, P2 = true, Time = Time.time });
		P2Claims++;
		return true;
	}

	internal static void DumpFsm(Fsm fsm, string name) => Dump(fsm, name);

	internal static void ReleaseOwn(string why)
	{
		for (int i = claims.Count - 1; i >= 0; i--)
		{
			if (claims[i].Kind == OwnObject)
			{
				Remove(i, why);
			}
		}
	}

	// FSMs of a Linecaster lure (pooled, used by either player): for HeroActionCache they act on whoever is casting.
	private static readonly Dictionary<Fsm, bool> lureFsms = new Dictionary<Fsm, bool>();

	internal static bool IsLure(Fsm fsm)
	{
		if (!lureFsms.TryGetValue(fsm, out bool lure))
		{
			for (Transform t = fsm.GameObject != null ? fsm.GameObject.transform : null; t != null && !lure; t = t.parent)
			{
				lure = t.name.StartsWith("Linecaster Lure", StringComparison.Ordinal);
			}
			if (lureFsms.Count > 8192)
			{
				lureFsms.Clear();
			}
			lureFsms[fsm] = lure;
		}
		return lure;
	}

	// Prefix of Fsm.ProcessEvent: true drops the event. The glob's FSM assumes one hero: a new gooping sends REGOOPED
	// (the older glob recycles itself with no release) and FSM CANCEL (it bursts out) to every glob. With two heroes
	// the other player's glob must not get them: it would vanish leaving its hero hidden and without control, or
	// burst out in the sender's context and release the wrong hero. Only does work while a glob holds someone.
	internal static bool DropEvent(Fsm fsm, FsmEvent ev)
	{
		if (claims.Count == 0 || ev == null || !On)
		{
			return false;
		}
		Claim c = Live(fsm);
		if (c == null)
		{
			return false;
		}
		string n = ev.Name;
		if (n != "REGOOPED" && n != "FSM CANCEL" && n != "HERO DAMAGED")
		{
			return false;
		}
		// The context here is still the sender's (this prefix runs first): a glob only hears its own player's side.
		// P1's hits or cancels must not free P2, and anything from P2's side would release P2 instead of P1.
		bool fromP2 = Coop.InP2();
		if (fromP2 == c.P2)
		{
			return false;
		}
		string from = fromP2 ? "P2's side" : "P1's side";
		if (!c.DropLogged)
		{
			c.DropLogged = true;
			Plugin.Log.LogInfo($"[Trap] '{c.Name}' holding {P(c.P2)}: '{n}' from {from} dropped (state '{fsm.ActiveStateName}'); each player stays in her own glob");
		}
		return true;
	}

	// For HeroActionCache: true when fsm is a trap; p2 says whose it is (its claim, or the current context if unclaimed).
	internal static bool TrapOwner(Fsm fsm, out bool p2)
	{
		p2 = false;
		Claim c = Live(fsm);
		if (c != null && c.Kind == OwnObject)
		{
			p2 = c.P2;
			return true;
		}
		if (fsm != null && IsLure(fsm))
		{
			// Unclaimed lure: P1's cast (or P2's first frame, in her context).
			p2 = Coop.InP2();
			return true;
		}
		if (!On || !IsTrap(fsm))
		{
			return false;
		}
		p2 = c != null ? c.P2 : Coop.InP2();
		return true;
	}

	// The claim of a glob, without the stale check's side effects. No allocations.
	private static Claim Live(Fsm fsm)
	{
		for (int i = 0; i < claims.Count; i++)
		{
			if (claims[i].Fsm == fsm)
			{
				return claims[i];
			}
		}
		return null;
	}

	// Called from the mod's CoopEventPull.TryPull: true when the FSM taking P1's control is a trap.
	internal static bool BlockPull()
	{
		if (!On)
		{
			return false;
		}
		Fsm fsm = FsmExecutionStack.ExecutingFsm;
		if (!IsTrap(fsm))
		{
			return false;
		}
		Claim c = Find(fsm);
		bool log;
		if (c != null)
		{
			log = !c.PullLogged;
			c.PullLogged = true;
		}
		else
		{
			if (pullLogged.Count > 64)
			{
				pullLogged.Clear();
			}
			log = pullLogged.Add(fsm);
		}
		if (log)
		{
			string name = fsm.GameObject != null ? fsm.GameObject.name : fsm.Name;
			Plugin.Log.LogInfo($"[Trap] '{name}' touched by {(c != null ? P(c.P2) : "?")}: Event pull of P1 skipped (state '{FsmExecutionStack.ExecutingStateName}')");
		}
		return true;
	}

	// For P2Held (the mod's stuck watchdog): the name of a live glob claimed by P2, or null. No allocations.
	internal static string P2GlobName()
	{
		if (P2Claims <= 0 || !On)
		{
			return null;
		}
		float now = Time.time;
		for (int i = 0; i < claims.Count; i++)
		{
			Claim c = claims[i];
			if (!c.P2 || c.Kind.NotHeld || now - c.Time > c.Kind.Life)
			{
				continue;
			}
			GameObject go = c.Fsm.GameObject;
			if (go != null && go.activeInHierarchy)
			{
				return c.Name;
			}
		}
		return null;
	}

	// Hook for SlideFollowHoldPatch (the mod's CoopCutscene.WhyNotScripted): a reason while a live glob holds P1.
	internal static string FollowHoldReason(HeroController p1)
	{
		if (claims.Count == 0 || !On)
		{
			return null;
		}
		float now = Time.time;
		for (int i = 0; i < claims.Count; i++)
		{
			Claim c = claims[i];
			if (c.P2 || now - c.Time > c.Kind.Life)
			{
				continue;
			}
			GameObject go = c.Fsm.GameObject;
			if (go == null || !go.activeInHierarchy)
			{
				continue;
			}
			if (!c.HoldLogged)
			{
				c.HoldLogged = true;
				Plugin.Log.LogInfo($"[Trap] '{c.Name}' touched by P1: cutscene follow held off (P2 keeps her control and stays where she is)");
			}
			return "P1 held by a trap (GlobFix)";
		}
		return null;
	}

	// One-time dump of a trap FSM (per trap kind), to see what it does to the hero.
	private static void Dump(Fsm fsm, string name)
	{
		string kind = name;
		for (int i = 0; i < Traps.Length; i++)
		{
			if (name.StartsWith(Traps[i].Prefix, StringComparison.Ordinal))
			{
				kind = Traps[i].Prefix;
				break;
			}
		}
		if (!dumped.Add(kind))
		{
			return;
		}
		try
		{
			var sb = new StringBuilder();
			sb.Append("[Trap dump] '").Append(name).Append('/').Append(fsm.Name).Append("' start '").Append(fsm.StartState)
				.Append("', active '").Append(fsm.ActiveStateName).Append('\'');
			foreach (FsmTransition t in fsm.GlobalTransitions)
			{
				sb.Append("\n  global [").Append(t.EventName).Append(" -> ").Append(t.ToState).Append(']');
			}
			foreach (FsmState s in fsm.States)
			{
				sb.Append("\n  state '").Append(s.Name).Append('\'');
				foreach (FsmTransition t in s.Transitions)
				{
					sb.Append(" [").Append(t.EventName).Append(" -> ").Append(t.ToState).Append(']');
				}
				foreach (FsmStateAction a in s.Actions)
				{
					sb.Append("\n    ").Append(a.GetType().Name);
					if (!a.Enabled)
					{
						sb.Append(" (off)");
					}
					AppendFields(sb, a);
				}
			}
			foreach (NamedVariable v in fsm.Variables.GetAllNamedVariables())
			{
				sb.Append("\n  var ").Append(v.VariableType).Append(' ').Append(v.Name).Append(" = ").Append(v.ToString());
			}
			Plugin.Log.LogInfo(sb.ToString());
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning($"[Trap dump] '{name}' failed: {e.Message}");
		}
	}

	internal static void AppendFields(StringBuilder sb, FsmStateAction a)
	{
		int n = 0;
		foreach (FieldInfo f in a.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
		{
			object v = f.GetValue(a);
			string s;
			switch (v)
			{
				case null:
					continue;
				case NamedVariable nv:
					s = nv.UseVariable ? "$" + nv.Name : nv.ToString();
					break;
				case FsmOwnerDefault od:
					s = od.OwnerOption == OwnerDefaultOption.UseOwner ? "owner" : (od.GameObject != null ? (od.GameObject.UseVariable ? "$" + od.GameObject.Name : od.GameObject.ToString()) : "?");
					break;
				case FsmEvent ev:
					s = "ev:" + ev.Name;
					break;
				case UnityEngine.Object uo:
					s = uo != null ? uo.name : "null";
					break;
				case Array arr:
					s = "[" + arr.Length + "]";
					break;
				default:
					s = v.ToString();
					break;
			}
			if (s.Length > 40)
			{
				s = s.Substring(0, 40) + "…";
			}
			sb.Append(n++ == 0 ? " { " : ", ").Append(f.Name).Append('=').Append(s);
		}
		if (n > 0)
		{
			sb.Append(" }");
		}
	}
}

// Who touched the glob: the glob's 'Control' FSM listens to its child 'Hero Detector' through a Trigger2dEvent
// callback on the child's PlayMakerTriggerEnter2D proxy, not through Fsm.OnTriggerEnter2D (so TriggerToucher doesn't
// see it). The proxy call has the collider: decide here, before the callback fires the FSM's event.
[HarmonyPatch(typeof(PlayMakerTriggerEnter2D), "OnTriggerEnter2D")]
internal static class GlobTriggerPatch
{
	private static bool Prepare()
	{
		SlideFollowHoldPatch.OtherHold = GlobFix.FollowHoldReason;
		return true;
	}

	[HarmonyPriority(Priority.Last)]
	private static void Prefix(PlayMakerTriggerEnter2D __instance, Collider2D other, ref bool __runOriginal)
	{
		GlobFix.OnTriggerEnter(__instance, other, ref __runOriginal);
	}
}

// Cannons hear their 'Hero Detector' through the stay proxy (see GlobFix.OnTriggerStay).
[HarmonyPatch(typeof(PlayMakerTriggerStay2D), "OnTriggerStay2D")]
internal static class GlobTriggerStayPatch
{
	[HarmonyPriority(Priority.Last)]
	private static void Prefix(PlayMakerTriggerStay2D __instance, Collider2D other, ref bool __runOriginal)
	{
		GlobFix.OnTriggerStay(__instance, other, ref __runOriginal);
	}

	private static Exception Finalizer(Exception __exception)
	{
		GlobFix.AfterTriggerStay();
		return __exception;
	}
}

// A glob claimed by P2 runs every FSM entry point in P2 context (as the mod does for its grab windows).
[HarmonyPatch]
internal static class GlobContextPatch
{
	private static IEnumerable<MethodBase> TargetMethods()
	{
		foreach (string n in new[] { "ProcessEvent", "SwitchState", "UpdateStateChanges", "EnterState", "ExitState", "Update", "FixedUpdate", "LateUpdate" })
		{
			MethodInfo m = AccessTools.DeclaredMethod(typeof(Fsm), n);
			if (m == null)
			{
				Plugin.Log.LogWarning("[Trap] Fsm." + n + " not found: a P2 glob won't run that part in P2 context");
				continue;
			}
			yield return m;
		}
	}

	private static void Prefix(Fsm __instance, out bool __state)
	{
		__state = GlobFix.P2Claims > 0 && GlobFix.EnterFor(__instance);
	}

	private static Exception Finalizer(bool __state, Exception __exception)
	{
		if (__state)
		{
			Coop.ExitP2();
		}
		return __exception;
	}
}

// Events that one player's side sends must not end the other player's glob (see GlobFix.DropEvent).
[HarmonyPatch(typeof(Fsm), "ProcessEvent")]
internal static class GlobEventPatch
{
	[HarmonyPriority(Priority.First)]
	private static bool Prefix(Fsm __instance, FsmEvent fsmEvent) => !GlobFix.DropEvent(__instance, fsmEvent);
}

[HarmonyPatch(typeof(Fsm), "ExitState")]
internal static class GlobEndStatePatch
{
	private static void Postfix(Fsm __instance, FsmState state)
	{
		if (GlobFix.AnyClaims)
		{
			GlobFix.OnExitState(__instance, state);
		}
	}
}

[HarmonyPatch(typeof(PlayMakerFSM), "OnDisable")]
internal static class GlobDisablePatch
{
	private static void Postfix(PlayMakerFSM __instance) => GlobFix.OnFsmDisabled(__instance);
}

// The mod's Event pull moves P1 to P2 when P1's control is taken shortly after P2 touched a scene trigger. A trap's
// own control takes never pull.
[HarmonyPatch]
internal static class GlobPullPatch
{
	private static MethodBase target;

	private static bool Prepare()
	{
		target = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopEventPull"), "TryPull");
		if (target == null)
		{
			Plugin.Log.LogWarning("[Trap] CoopEventPull.TryPull not found (different mod version?): globs may still pull P1 to P2");
		}
		return target != null;
	}

	private static MethodBase TargetMethod() => target;

	private static bool Prefix() => !GlobFix.BlockPull();
}
