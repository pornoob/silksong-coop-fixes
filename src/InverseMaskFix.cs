// The inverse mask of a masked area in co-op (seen in Library_02: 'Grouped Remasker' with 'Main Mask' + 'Inverse Mask').
//
// A Remasker (not a tunnel blackout) covers a hidden area with black sprites and fades them out while the hero is inside.
// Its linkedInverseGroup does the opposite: Remasker.OnAlphaChanged sets its AlphaSelf to 1 - the Remasker's AlphaTotal,
// so with someone inside it covers everything OUTSIDE the area. In co-op, with one player inside and the other outside,
// that cover hid the outside player's part of the room (a black band with a straight edge).
// Here, as BlackoutFix does for the tunnel curtain: with exactly one player inside the Remasker's trigger, the inverse
// group fades to 0 (both are seen); once they're no longer apart it fades back to what the game wants (1 - the Remasker's
// AlphaTotal, the value OnAlphaChanged would write; the game only writes it when the Remasker's alpha changes), and is left
// to the game. The inside (the Remasker's own sprites) is never touched.
//
// Second case (seen in Belltown_04: 'Remasker New (1)'): a Remasker with its own 'inverse' flag and no linked group. Its
// FadeWatch fades its own AlphaSelf to 1 while someone is inside (uncovered) and to 0 while covered, so the Remasker
// itself is the cover of everything outside; with P2 inside it blacked out P1's part of the room. Same rule: with
// exactly one player inside its trigger its own alpha fades to 0. The game's FadeAlpha coroutine writes AlphaSelf every
// frame while it fades, so this keeps its own value (Shown) and writes it every frame while it handles the entry; once
// the players aren't apart it fades to what the game wants for an inverse (1 uncovered, 0 covered) and lets go.
// A Remasker with both (inverse and a linked group) is left to the first case only.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using TeamCherry.NestedFadeGroup;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class InverseMaskFix
{
	internal static ConfigEntry<bool> On;

	private const float FadeTime = 0.3f;
	private static readonly FieldInfo InverseField = AccessTools.Field(typeof(Remasker), "linkedInverseGroup");
	private static readonly FieldInfo BlackoutField = AccessTools.Field(typeof(Remasker), "blackoutMask");
	private static readonly FieldInfo SelfInverseField = AccessTools.Field(typeof(Remasker), "inverse");
	private static readonly Func<Remasker, bool> CoveredGetter = MakeCoveredGetter();

	private sealed class Entry
	{
		public Remasker R;
		public NestedFadeGroupBase Inv;
		public Collider2D[] Triggers;
		public string Path;
		public bool SelfInverse; // Inv is the Remasker itself (its own 'inverse' flag)
		public float Shown; // SelfInverse: the alpha this writes every frame while Managed
		public bool Mixed, Managed, LoggedHide;
		public int Logs;
	}

	private static readonly List<Entry> entries = new List<Entry>();
	private static int scene = -1;
	private static float nextScan, nextProbe;
	private static bool warned, failed;

	internal static void LateTick()
	{
		if (failed) return;
		try
		{
			Inner();
		}
		catch (Exception e)
		{
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Inverse mask] failed (logged once), fix off: " + e);
			}
			failed = true;
			ReleaseAll(true);
		}
	}

	private static void Inner()
	{
		bool on = On != null && On.Value && InverseField != null && Coop.Bind() && Coop.P2Exists();
		if (!on)
		{
			if (entries.Count > 0) ReleaseAll(true);
			return;
		}
		float now = Time.unscaledTime;
		int h = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
		if (h != scene || now >= nextScan)
		{
			if (h != scene)
			{
				ReleaseAll(true);
				scene = h;
			}
			nextScan = now + 3f;
			Scan();
		}
		if (entries.Count == 0) return;
		if (now >= nextProbe)
		{
			nextProbe = now + 0.1f;
			HeroController p1 = Coop.P1Hero(), p2 = Coop.P2Hero();
			Collider2D b1 = Body(p1), b2 = Body(p2);
			for (int i = 0; i < entries.Count; i++)
			{
				Entry e = entries[i];
				bool mixed = false;
				if (b1 != null && b2 != null && e.R != null && e.R.isActiveAndEnabled)
				{
					mixed = In(e, b1) != In(e, b2);
				}
				if (mixed != e.Mixed)
				{
					e.Mixed = mixed;
					if (mixed && !e.Managed)
					{
						e.Managed = true;
						if (e.SelfInverse && e.Inv != null) e.Shown = e.Inv.AlphaSelf;
					}
					if (e.Logs < 6 && (mixed ? !e.LoggedHide : e.LoggedHide))
					{
						e.Logs++;
						e.LoggedHide = mixed;
						string kind = e.SelfInverse ? " (self-inverse)" : "";
						Plugin.Log.LogInfo(mixed
							? $"[Inverse mask] '{e.Path}'{kind} hidden while the players are apart (one inside '{e.R.name}', one outside)"
							: $"[Inverse mask] '{e.Path}'{kind} back to the game");
					}
				}
			}
		}
		float step = Time.unscaledDeltaTime / FadeTime;
		for (int i = 0; i < entries.Count; i++)
		{
			Entry e = entries[i];
			if (!e.Managed) continue;
			if (e.Inv == null || e.R == null)
			{
				e.Managed = false;
				continue;
			}
			if (e.SelfInverse)
			{
				// The game's FadeAlpha may write AlphaSelf this frame too: keep our own value and write it every frame.
				float target = e.Mixed ? 0f : GameWants(e.R);
				e.Shown = Mathf.MoveTowards(e.Shown, target, step);
				e.Inv.AlphaSelf = e.Shown;
				if (!e.Mixed && Mathf.Abs(e.Shown - target) < 0.001f) e.Managed = false; // back to the game
				continue;
			}
			float want = e.Mixed ? 0f : 1f - e.R.AlphaTotal;
			float cur = e.Inv.AlphaSelf;
			float next = Mathf.MoveTowards(cur, want, step);
			if (next != cur) e.Inv.AlphaSelf = next;
			if (!e.Mixed && Mathf.Abs(next - want) < 0.001f) e.Managed = false; // back to the game
		}
	}

	// The Remaskers of the scene with an inverse group, or that are themselves inverse (tunnel blackouts are BlackoutFix's).
	private static void Scan()
	{
		var seen = new HashSet<Remasker>();
		foreach (Entry e in entries)
		{
			if (e.R != null) seen.Add(e.R);
		}
		foreach (Remasker r in UnityEngine.Object.FindObjectsByType<Remasker>(FindObjectsSortMode.None))
		{
			if (r == null || seen.Contains(r)) continue;
			if (BlackoutField != null && (bool)BlackoutField.GetValue(r)) continue;
			bool self = false;
			if (!(InverseField.GetValue(r) is NestedFadeGroupBase inv) || inv == null)
			{
				if (SelfInverseField == null || CoveredGetter == null || !(bool)SelfInverseField.GetValue(r)) continue;
				inv = r;
				self = true;
			}
			var trig = new List<Collider2D>();
			foreach (Collider2D c in r.GetComponents<Collider2D>())
			{
				if (c != null && c.isTrigger) trig.Add(c);
			}
			if (trig.Count == 0) continue;
			entries.Add(new Entry { R = r, Inv = inv, SelfInverse = self, Triggers = trig.ToArray(), Path = Path(inv.transform) });
		}
		for (int i = entries.Count - 1; i >= 0; i--)
		{
			Entry e = entries[i];
			if ((e.R == null || e.Inv == null) && !e.Managed) entries.RemoveAt(i);
		}
	}

	private static Collider2D Body(HeroController h)
	{
		if (h == null || !h.gameObject.activeInHierarchy || h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning) return null;
		Collider2D b = h.GetComponent<Collider2D>();
		return b != null && b.enabled ? b : null;
	}

	private static bool In(Entry e, Collider2D body)
	{
		foreach (Collider2D c in e.Triggers)
		{
			if (c != null && c.enabled && Physics2D.Distance(c, body).isOverlapped) return true;
		}
		return false;
	}

	// Leaving a room, P2 gone or the fix off: what the game wants, at once.
	private static void ReleaseAll(bool clear)
	{
		foreach (Entry e in entries)
		{
			if (e.Managed && e.Inv != null && e.R != null) e.Inv.AlphaSelf = e.SelfInverse ? GameWants(e.R) : 1f - e.R.AlphaTotal;
			e.Managed = e.Mixed = false;
		}
		if (clear) entries.Clear();
	}

	// What the game wants for an inverse Remasker's own alpha (FadeWatch): 1 while uncovered, 0 while covered.
	private static float GameWants(Remasker r) => CoveredGetter(r) ? 0f : 1f;

	// Remasker.IsCovered (private: isCovered && !ForceUncovered) as a delegate, so reading it doesn't box every frame.
	private static Func<Remasker, bool> MakeCoveredGetter()
	{
		try
		{
			MethodInfo get = AccessTools.PropertyGetter(typeof(Remasker), "IsCovered");
			if (get != null) return AccessTools.MethodDelegate<Func<Remasker, bool>>(get);
			AccessTools.FieldRef<Remasker, bool> covered = AccessTools.FieldRefAccess<Remasker, bool>("isCovered");
			return r => covered(r) && !r.ForceUncovered;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Inverse mask] Remasker.IsCovered not found, self-inverse masks left to the game: " + e.Message);
			return null;
		}
	}

	private static string Path(Transform t)
	{
		string p = t.name;
		for (int i = 0; i < 2 && t.parent != null; i++)
		{
			t = t.parent;
			p = t.name + "/" + p;
		}
		return p;
	}
}
