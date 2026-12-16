// Two small watchers.
//
// P2Smooth: the game moves a hero by physics steps and interpolates the drawing between them. Standing on a platform
// or a lift sets the body's interpolation to None (HeroPlatformStick.DoParent), and only DoDeparent puts it back, and
// only if the platform is still the parent. Grabs, parking, the mod's own returns or HeroController can take P2 off the
// platform another way, and P2 (with her light) then moves in steps while P1 moves smoothly. With no parent, put it back.
//
// ModOptionsSlot: the "Silksong Mod Menu" plugin puts its MOD OPTIONS button at a fixed spot under Credits (y -100),
// where the Sea of Sorrow DLC now has its own button, so the two overlap. Move it below the last button and join it
// to the menu's up/down navigation.
//
// ModMenuPadPatch: the same plugin's MOD OPTIONS screen, made usable with a controller (see below).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace SilksongCoopCamera;

internal static class P2Smooth
{
	private static int fixes;
	private static float nextLog;

	public static void Tick()
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.transform.parent != null || p2.Body == null
			|| p2.Body.interpolation == RigidbodyInterpolation2D.Interpolate)
		{
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		if (p1 != null && p1.Body != null && p1.Body.interpolation != RigidbodyInterpolation2D.Interpolate && p1.transform.parent == null)
		{
			return; // the game has both without interpolation on purpose (P1 too): leave it
		}
		fixes++;
		if (fixes <= 20 || Time.unscaledTime >= nextLog)
		{
			Plugin.Log.LogInfo($"[P2 smooth] P2's body interpolation was {p2.Body.interpolation} with no parent (in '{UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}'); back to Interpolate (#{fixes})");
			nextLog = Time.unscaledTime + 5f;
		}
		p2.Body.interpolation = RigidbodyInterpolation2D.Interpolate;
	}
}

internal static class ModOptionsSlot
{
	private static readonly AccessTools.FieldRef<MenuButtonList, List<Selectable>> active =
		AccessTools.FieldRefAccess<MenuButtonList, List<Selectable>>("activeSelectables");
	private static GameObject placed;

	public static void Tick()
	{
		GameManager gm = GameManager.UnsafeInstance; // UIManager.instance logs an error each call while there is none
		UIManager ui = gm != null ? gm.ui : null;
		MenuScreen extras = ui != null ? ui.extrasMenuScreen : null;
		if (extras == null || !extras.gameObject.activeInHierarchy)
		{
			return;
		}
		Transform mod = FindDeep(extras.transform, "ModOptionsButton");
		if (mod == null || !mod.gameObject.activeInHierarchy || !(mod is RectTransform modRt))
		{
			return;
		}
		// The menu's own buttons beside it, top to bottom.
		var siblings = mod.parent.Cast<Transform>()
			.Where(t => t != mod && (extras.backButton == null || t != extras.backButton.transform) && t.gameObject.activeInHierarchy && t is RectTransform && t.GetComponent<Selectable>() != null)
			.Select(t => (RectTransform)t).OrderByDescending(t => t.localPosition.y).ToList();
		if (siblings.Count == 0)
		{
			return;
		}
		float gap = 50f;
		if (siblings.Count >= 2)
		{
			var diffs = new List<float>();
			for (int i = 1; i < siblings.Count; i++)
			{
				float d = siblings[i - 1].localPosition.y - siblings[i].localPosition.y;
				if (d > 1f) diffs.Add(d);
			}
			if (diffs.Count > 0) gap = diffs.Min();
		}
		RectTransform last = siblings[siblings.Count - 1];
		float y = last.localPosition.y - gap;
		if (Mathf.Abs(modRt.localPosition.y - y) > 0.5f)
		{
			modRt.localPosition = new Vector3(modRt.localPosition.x, y, modRt.localPosition.z);
			if (placed != mod.gameObject)
			{
				placed = mod.gameObject;
				Plugin.Log.LogInfo($"[Mod options] MOD OPTIONS button moved below '{last.name}' (y {y:0}, gap {gap:0}) so it doesn't cover the DLC's button");
			}
		}
		Link(extras, mod.GetComponent<Selectable>(), siblings.Select(t => t.GetComponent<Selectable>()).Reverse().ToList());
	}

	// Insert the button in the menu's up/down chain right after the last button of its group.
	private static void Link(MenuScreen extras, Selectable mod, List<Selectable> upwards)
	{
		MenuButtonList list = extras.GetComponent<MenuButtonList>() ?? extras.GetComponentInChildren<MenuButtonList>(true);
		if (list == null || mod == null)
		{
			return;
		}
		List<Selectable> chain = active(list);
		if (chain == null)
		{
			return;
		}
		// the nearest button above it that is in the menu's chain
		Selectable above = upwards.FirstOrDefault(s => s != null && chain.Contains(s));
		if (above == null)
		{
			return;
		}
		int i = chain.IndexOf(above);
		Navigation na = above.navigation;
		if (na.mode != Navigation.Mode.Explicit || na.selectOnDown == mod)
		{
			return; // already linked (the game rebuilds the chain in SetupActive; then this runs again)
		}
		Selectable below = chain[(i + 1) % chain.Count];
		na.selectOnDown = mod;
		above.navigation = na;
		Navigation nm = mod.navigation;
		nm.mode = Navigation.Mode.Explicit;
		nm.selectOnUp = above;
		nm.selectOnDown = below;
		mod.navigation = nm;
		if (below != null && below != mod)
		{
			Navigation nb = below.navigation;
			if (nb.mode == Navigation.Mode.Explicit)
			{
				nb.selectOnUp = mod;
				below.navigation = nb;
			}
		}
	}

	private static Transform FindDeep(Transform t, string name)
	{
		if (t.name == name)
		{
			return t;
		}
		foreach (Transform c in t)
		{
			Transform r = FindDeep(c, name);
			if (r != null)
			{
				return r;
			}
		}
		return null;
	}
}

// Silksong Mod Menu's MOD OPTIONS screen can't be used with a controller: its rows copy the explicit up/down links of
// the game's Achievements row, which point at rows it destroyed. After it builds the list: rows chained top to bottom,
// then its other buttons (RESTART GAME) and Back, wrapping around, with the first row highlighted first.
[HarmonyPatch]
internal static class ModMenuPadPatch
{
	private static Type menu;
	private static readonly HashSet<Transform> before = new HashSet<Transform>();

	private static bool Prepare()
	{
		menu = AccessTools.TypeByName("ModUINamespace.SilksongModMenu");
		return menu != null && AccessTools.Method(menu, "BuildModsList") != null;
	}

	private static MethodBase TargetMethod() => AccessTools.Method(menu, "BuildModsList");

	private static Transform Content() => AccessTools.Field(menu, "modsContentParent")?.GetValue(null) as Transform;

	// The old rows are only Destroy()ed (end of frame): remember them so they aren't linked.
	private static void Prefix()
	{
		before.Clear();
		Transform content = Content();
		if (content == null) return;
		foreach (Transform t in content) before.Add(t);
	}

	private static void Postfix()
	{
		try
		{
			Link();
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Mod options] controller links failed: " + e.Message);
		}
	}

	private static void Link()
	{
		Transform content = Content();
		var screen = AccessTools.Field(menu, "modOptionsMenuScreen")?.GetValue(null) as MenuScreen;
		if (content == null || screen == null) return;
		var rows = new List<Selectable>();
		foreach (Transform row in content)
		{
			if (before.Contains(row) || !row.gameObject.activeSelf || !row.name.StartsWith("Row_")) continue;
			foreach (Transform k in row)
			{
				var s = k.name.Contains("Option") ? k.GetComponent<Selectable>() : null;
				if (s == null) continue;
				rows.Add(s);
				break;
			}
		}
		before.Clear();
		if (rows.Count == 0) return;
		Selectable back = screen.backButton;
		var chain = new List<Selectable>(rows);
		// The screen is still inactive here (shown after this): search inactive too, keep the buttons that are on.
		var buttons = screen.GetComponentsInChildren<MenuButton>(true)
			.Where(b => b != back && b.interactable && b.gameObject.activeSelf)
			.OrderByDescending(b => b.transform.position.y)
			.ToList();
		chain.AddRange(buttons);
		if (back != null) chain.Add(back);
		for (int i = 0; i < chain.Count; i++)
		{
			var nav = new Navigation
			{
				mode = Navigation.Mode.Explicit,
				selectOnUp = chain[(i - 1 + chain.Count) % chain.Count],
				selectOnDown = chain[(i + 1) % chain.Count],
			};
			chain[i].navigation = nav;
		}
		screen.defaultHighlight = rows[0];
		Plugin.Log.LogInfo($"[Mod options] {rows.Count} mod row(s) linked for the controller, then {buttons.Count} button(s) and Back {(back != null ? "found" : "not found")}, wrapping around");
	}
}
