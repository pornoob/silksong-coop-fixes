// El marco del emblema de P2 (la copia del "Bind Orb" en el carrete de P2) animado como el de P1: el mismo
// tk2dSpriteAnimator y los mismos clips que BindOrbHudFrame, pero movidos por el estado de P2 (su seda, sus
// gusanos, su furia, su modo segador, su combo, sus marcas). Antes era una imagen fija (primer cuadro del Idle):
// faltaban, por ejemplo, las cuerdas del arpa del Vagabundo con la seda llena.
// Fuera de alcance por ahora: barras del Cazador mejorado, halo del Segador, chispas de la Bestia y el destello de
// golpe extra (los mueven componentes que la copia no tiene); se apagan para que P2 no muestre los de P1.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class HudFrameP2
{
	private enum Phase { None, Disappear, Appear, Idle }

	private enum Kind { None, Wanderer, Warrior, Reaper, Toolmaster, Hunter2, Hunter3, Seafarer2 }

	private sealed class Anims
	{
		public string Appear, Idle, Disappear;
	}

	private static tk2dSpriteAnimator an;
	private static tk2dSprite spr;
	private static BindOrbHudFrame p1;
	private static SteelSoulAnimProxy proxy;
	private static tk2dSpriteAnimation lib;
	private static Phase phase;
	private static float until;
	private static string crest;
	private static Kind kind;
	private static string rejected; // last crest without an Idle clip (checked once, not every frame)
	private static Anims cur;
	private static bool wasLucky, wasRage, wasReaper, wasFull, wasFullB, couldBind;
	private static int lastBlue = -1;
	private static readonly tk2dSpriteAnimator[] pips = new tk2dSpriteAnimator[3];
	private static readonly bool[] pipOn = new bool[3];
	private static readonly Dictionary<string, FieldInfo> fields = new Dictionary<string, FieldInfo>();
	private static readonly HashSet<string> logged = new HashSet<string>();

	public static bool Ready => an != null && p1 != null;

	private static object F(string name)
	{
		if (!fields.TryGetValue(name, out FieldInfo f))
		{
			f = AccessTools.Field(typeof(BindOrbHudFrame), name);
			fields[name] = f;
		}
		return f?.GetValue(p1);
	}

	private static string S(string name) => F(name) as string;

	private static Anims A(string crestId)
	{
		object o = F(HudFramePatch.FieldFor(crestId));
		if (o == null)
		{
			return new Anims();
		}
		Type t = o.GetType();
		return new Anims
		{
			Appear = t.GetField("Appear")?.GetValue(o) as string,
			Idle = t.GetField("Idle")?.GetValue(o) as string,
			Disappear = t.GetField("Disappear")?.GetValue(o) as string,
		};
	}

	private static tk2dSpriteAnimationClip Clip(string n)
	{
		if (string.IsNullOrEmpty(n))
		{
			return null;
		}
		tk2dSpriteAnimationClip c = proxy != null ? proxy.GetClip(n) : null;
		return c ?? lib?.GetClipByName(n);
	}

	// Plays a clip from its first frame (as BindOrbHudFrame.PlayFrameAnim) and returns its length in seconds.
	private static float Play(string n)
	{
		tk2dSpriteAnimationClip c = Clip(n);
		if (c == null || c.frames == null || c.frames.Length == 0)
		{
			return 0f;
		}
		if (logged.Add(n))
		{
			Plugin.Log.LogInfo($"[HUD frame] P2 plays '{n}': {c.frames.Length} frame(s) at {c.fps} fps, {c.wrapMode}");
		}
		an.PlayFromFrame(c, 0);
		return c.frames.Length / Mathf.Max(1f, c.fps);
	}

	// Built with P2's spool copy. Owns the frame's state children so Sync doesn't mirror P1's bars, pips or effects.
	public static void Attach(Transform frameCopy, BindOrbHudFrame p1Frame, HashSet<Transform> ownAll)
	{
		Detach();
		var p1an = p1Frame != null ? p1Frame.GetComponent<tk2dSpriteAnimator>() : null;
		spr = frameCopy != null ? frameCopy.GetComponent<tk2dSprite>() : null;
		if (p1an == null || p1an.Library == null || spr == null)
		{
			Plugin.Log.LogInfo("[HUD frame] P1's frame animator not found; P2's frame stays a still picture");
			return;
		}
		p1 = p1Frame;
		lib = p1an.Library;
		proxy = p1Frame.GetComponent<SteelSoulAnimProxy>();
		an = frameCopy.GetComponent<tk2dSpriteAnimator>() ?? frameCopy.gameObject.AddComponent<tk2dSpriteAnimator>();
		an.Library = lib;
		an.playAutomatically = false;

		var p1Pips = F("seafarerV2PipAnimators") as tk2dSpriteAnimator[];
		foreach (Transform k in frameCopy)
		{
			string n = k.name;
			if (!(n.StartsWith("Hunter") || n.StartsWith("Seafarer v2 Pip") || n.StartsWith("Warrior Spark") || n == "crest_reaper_effects" || n == "Evolved"))
			{
				continue;
			}
			foreach (Transform d in k.GetComponentsInChildren<Transform>(true))
			{
				ownAll.Add(d);
			}
			if (n.StartsWith("Hunter Bar"))
			{
				// Tester holders (on in P1's HUD); only their bars are off.
				foreach (Transform d in k.GetComponentsInChildren<Transform>(true))
				{
					if (d != k) d.gameObject.SetActive(false);
				}
				continue;
			}
			k.gameObject.SetActive(false);
			if (n.StartsWith("Seafarer v2 Pip") && p1Pips != null && int.TryParse(n.Substring(n.Length - 1), out int idx) && idx >= 1 && idx <= 3)
			{
				var src = idx - 1 < p1Pips.Length ? p1Pips[idx - 1] : null;
				if (src != null && src.Library != null)
				{
					var pa = k.GetComponent<tk2dSpriteAnimator>() ?? k.gameObject.AddComponent<tk2dSpriteAnimator>();
					pa.Library = src.Library;
					pa.playAutomatically = false;
					pips[idx - 1] = pa;
				}
			}
		}
		Plugin.Log.LogInfo($"[HUD frame] P2's frame animated with P1's library '{lib.name}' (proxy {(proxy != null ? "yes" : "no")}), seafarer pips {Array.FindAll(pips, p => p != null).Length}/3");
	}

	public static void Detach()
	{
		an = null;
		spr = null;
		p1 = null;
		proxy = null;
		lib = null;
		phase = Phase.None;
		crest = null;
		rejected = null;
		kind = Kind.None;
		cur = null;
		lastBlue = -1;
		for (int i = 0; i < pips.Length; i++)
		{
			pips[i] = null;
			pipOn[i] = false;
		}
	}

	// Crest names are read once per change (UnityEngine.Object.name allocates).
	private static Kind KindOf(string id)
	{
		if (Is(id, GlobalSettings.Gameplay.WandererCrest)) return Kind.Wanderer;
		if (Is(id, GlobalSettings.Gameplay.WarriorCrest)) return Kind.Warrior;
		if (Is(id, GlobalSettings.Gameplay.ReaperCrest)) return Kind.Reaper;
		if (Is(id, GlobalSettings.Gameplay.ToolmasterCrest)) return Kind.Toolmaster;
		if (Is(id, GlobalSettings.Gameplay.HunterCrest2)) return Kind.Hunter2;
		if (Is(id, GlobalSettings.Gameplay.HunterCrest3)) return Kind.Hunter3;
		if (Is(id, GlobalSettings.Gameplay.SeafarerV2Crest)) return Kind.Seafarer2;
		return Kind.None;
	}

	// Hand the frame back to HudSpool's still picture: nothing of ours keeps playing over it.
	private static bool Bail()
	{
		if (an != null && an.Playing) an.Stop();
		HidePips();
		phase = Phase.None;
		crest = null;
		return false;
	}

	private static bool Is(string id, ToolCrest c) => c != null && c.name == id;

	private static void SetCrest(string id)
	{
		crest = id;
		kind = KindOf(id);
		cur = A(id);
	}

	// HUD hidden (bench, inventory...): a crest change there shows no transition, as P1's (instant refresh).
	public static void Snap()
	{
		phase = Phase.None;
		crest = null; // the next Tick enters idle with the current crest
	}

	// Each crest routine starts fresh when its frame reaches Idle (BindOrbHudFrame starts the coroutine then).
	private static void EnterIdle(int silk, int bindCost)
	{
		Play(cur?.Idle);
		phase = Phase.Idle;
		wasLucky = wasRage = wasReaper = wasFull = wasFullB = false;
		couldBind = silk >= bindCost;
		bool sea = kind == Kind.Seafarer2;
		for (int j = 0; j < pips.Length; j++)
		{
			if (pips[j] == null) continue;
			pips[j].gameObject.SetActive(sea);
			pipOn[j] = false;
			if (sea) PlayOn(pips[j], S("seafarerV2PipAppearAnim"));
		}
	}

	private static void PlayOn(tk2dSpriteAnimator a, string clip)
	{
		var c = !string.IsNullOrEmpty(clip) && a.Library != null ? a.Library.GetClipByName(clip) : null;
		if (c != null) a.PlayFromFrame(c, 0);
	}

	private static void HidePips()
	{
		foreach (var p in pips)
		{
			if (p != null && p.gameObject.activeSelf) p.gameObject.SetActive(false);
		}
	}

	// Returns false when not set up (HudSpool then keeps the still idle picture).
	public static bool Tick(string crestId, int silk, int bindCost)
	{
		if (!Ready || string.IsNullOrEmpty(crestId))
		{
			return false;
		}
		HeroController h2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
		if (h2 == null)
		{
			return Bail();
		}

		// Lifeblood tint, P2's own (BindOrbHudFrame.RefreshLifebloodTint). Sync only brings P1's alpha (HUD fades).
		int blue = h2.IsInLifebloodState ? 1 : 0;
		if (blue != lastBlue)
		{
			lastBlue = blue;
			Color tint = blue == 1 && F("lifebloodTint") is Color lt ? lt : Color.white;
			spr.color = new Color(tint.r, tint.g, tint.b, spr.color.a);
			if (blue == 1) spr.EnableKeyword("RECOLOUR"); else spr.DisableKeyword("RECOLOUR");
			foreach (var p in pips)
			{
				if (p != null && p.Sprite is tk2dSprite ps)
				{
					ps.color = new Color(tint.r, tint.g, tint.b, ps.color.a);
					if (blue == 1) ps.EnableKeyword("RECOLOUR"); else ps.DisableKeyword("RECOLOUR");
				}
			}
		}

		// The pips are P2's own (not synced): they follow the frame's alpha, which Sync takes from P1's HUD fade.
		foreach (var p in pips)
		{
			if (p != null && p.gameObject.activeSelf && p.Sprite is tk2dSprite pa && pa.color.a != spr.color.a)
			{
				pa.color = new Color(pa.color.r, pa.color.g, pa.color.b, spr.color.a);
			}
		}

		// Crest change: Disappear (old) -> Appear (new) -> Idle, as BindOrbHudFrame.DoChangeFrame.
		if (crestId == rejected)
		{
			return Bail();
		}
		if (crestId != crest && phase != Phase.Disappear)
		{
			Anims next = A(crestId);
			if (Clip(next.Idle) == null)
			{
				rejected = crestId; // unknown crest layout: HudSpool's still picture
				return Bail();
			}
			rejected = null;
			if (phase == Phase.None)
			{
				SetCrest(crestId); // first time / HUD back: straight to idle (AlreadyAppeared)
				EnterIdle(silk, bindCost);
			}
			else if (cur != null && cur.Idle == next.Idle && kind == Kind.None && KindOf(crestId) == Kind.None)
			{
				SetCrest(crestId);
				HidePips();
			}
			else
			{
				HidePips();
				until = Time.time + Play(cur?.Disappear);
				phase = Phase.Disappear;
			}
		}
		if (phase == Phase.Disappear && Time.time >= until)
		{
			SetCrest(crestId); // the latest crest, even if it changed again during Disappear
			if (Clip(cur.Idle) == null)
			{
				rejected = crestId;
				return Bail();
			}
			until = Time.time + Play(cur.Appear);
			phase = Phase.Appear;
		}
		if (phase == Phase.Appear && Time.time >= until)
		{
			EnterIdle(silk, bindCost);
		}
		if (phase != Phase.Idle || h2.IsPaused())
		{
			return true;
		}

		if (kind == Kind.Wanderer)
		{
			bool lucky = !h2.cState.isMaggoted && silk >= 9; // HeroController.IsWandererLucky, with P2's state
			if (lucky && !wasLucky) Play(S("wandererFullAnim"));
			else if (!lucky && wasLucky) Play(S("wandererFullEndAnim"));
			wasLucky = lucky;
		}
		else if (kind == Kind.Warrior)
		{
			bool rage = h2.WarriorState.RageEffectTimeLeft > 0f;
			if (rage && !wasRage) Play(S("warriorRageAnim"));
			else if (!rage && wasRage) Play(S("warriorRageEndAnim"));
			wasRage = rage;
		}
		else if (kind == Kind.Reaper)
		{
			bool r = h2.ReaperState.IsInReaperMode;
			if (r && !wasReaper) Play(S("reaperModeBeginAnim"));
			else if (!r && wasReaper) Play(S("reaperModeEndAnim"));
			wasReaper = r;
		}
		else if (kind == Kind.Toolmaster)
		{
			bool can = silk >= bindCost;
			if (can != couldBind) Play(S("toolmasterSilkGetAnim"));
			couldBind = can;
		}
		else if (kind == Kind.Hunter2 || kind == Kind.Hunter3)
		{
			bool v3 = kind == Kind.Hunter3;
			int hits = h2.HunterUpgState.CurrentMeterHits;
			int max = v3 ? GlobalSettings.Gameplay.HunterCombo2Hits : GlobalSettings.Gameplay.HunterComboHits;
			int extra = v3 ? GlobalSettings.Gameplay.HunterCombo2ExtraHits : 0;
			bool full = hits >= max;
			bool fullB = extra > 0 && hits - max >= extra;
			if (full && !wasFull) Play(S(v3 ? "hunterV3FullAnimA" : "hunterV2FullAnim"));
			if (fullB && !wasFullB) Play(S("hunterV3FullAnimB"));
			if (!full && wasFull) Play(cur?.Idle);
			wasFull = full;
			wasFullB = fullB;
		}
		else if (kind == Kind.Seafarer2)
		{
			int left = h2.SeafarerV2State.PipsLeft;
			for (int j = 0; j < pips.Length; j++)
			{
				if (pips[j] == null) continue;
				bool on = left > j;
				if (on != pipOn[j])
				{
					PlayOn(pips[j], S(on ? "seafarerV2PipActivateAnim" : "seafarerV2PipDeactivateAnim"));
					pipOn[j] = on;
				}
			}
		}
		return true;
	}
}
