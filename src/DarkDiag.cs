// Diagnosis only (no game change): which dark covers hide the area around P2 and not P1.
//
// Seen in Library_02: P1 in a dark zone, P2 away (camera on P2), and everything below/left of P2 opaque black with a
// straight edge under her feet, while P2's hole was up. This logs, at most every 4 s and only when the set changes, the
// big dark or mask-like renderers over P2's surroundings, with what the game uses to decide they are on or off.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class DarkDiag
{
	internal static ConfigEntry<bool> On;

	private static readonly Vector2[] Offsets = { Vector2.zero, new Vector2(0f, -4f), new Vector2(0f, -8f), new Vector2(-6f, 0f), new Vector2(6f, 0f) };
	private static readonly string[] OffsetNames = { "P2", "down4", "down8", "left6", "right6" };
	private static readonly string[] Interesting = { "Mask", "Remask", "Blackout", "Darkness", "Fade" };

	private static float nextSweep, lastLogged = -100f;
	private static int scene = -1, logsInScene;
	private static string lastSig;
	private static bool warned;
	private static int uiLayer = -2, hudLayer = -2;
	private static readonly Dictionary<Type, PropertyInfo> AlphaProp = new Dictionary<Type, PropertyInfo>();

	private struct Cand
	{
		public Renderer R;
		public int Mask;
		public bool P1, Dark;
		public float Area;
		public Color C;
		public string Comps;
	}

	internal static void Tick()
	{
		if (On == null || !On.Value || Time.unscaledTime < nextSweep) return;
		if (!Coop.Bind() || !Coop.P2Exists()) return;
		HeroController p2 = Coop.P2Hero(), p1 = Coop.P1Hero();
		if (p1 == null || p2 == null || !p2.gameObject.activeInHierarchy) return;
		GameManager gm = GameManager.instance;
		if (gm == null || gm.GameState != GlobalEnums.GameState.PLAYING) return;
		Vector2 a = p1.transform.position, b = p2.transform.position;
		if ((a - b).sqrMagnitude <= 64f && CameraFocus.Focus == 0) return;
		nextSweep = Time.unscaledTime + 2f;
		try
		{
			Sweep(p1, p2, a, b);
		}
		catch (Exception e)
		{
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Dark diag] sweep failed (logged once): " + e);
			}
		}
	}

	private static void Sweep(HeroController p1, HeroController p2, Vector2 a, Vector2 b)
	{
		var sceneObj = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
		if (sceneObj.handle != scene)
		{
			scene = sceneObj.handle;
			logsInScene = 0;
			lastSig = null;
		}
		if (logsInScene >= 40) return;
		if (uiLayer == -2)
		{
			uiLayer = LayerMask.NameToLayer("UI");
			hudLayer = LayerMask.NameToLayer("HUD");
		}
		var pts = new Vector2[Offsets.Length];
		for (int i = 0; i < pts.Length; i++) pts[i] = b + Offsets[i];

		var cands = new List<Cand>();
		foreach (Renderer r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
		{
			if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
			if (!(r is SpriteRenderer) && !(r is MeshRenderer)) continue;
			int layer = r.gameObject.layer;
			if (layer == uiLayer || layer == hudLayer) continue;
			Bounds bd = r.bounds;
			if (bd.size.x < 3f || bd.size.y < 3f) continue;
			int mask = 0;
			for (int i = 0; i < pts.Length; i++)
			{
				if (pts[i].x >= bd.min.x && pts[i].x <= bd.max.x && pts[i].y >= bd.min.y && pts[i].y <= bd.max.y) mask |= 1 << i;
			}
			if (mask == 0) continue;
			if (Ours(r.transform)) continue;
			Color c;
			bool known = ColorOf(r, out c);
			bool dark = known && c.a > 0.3f && 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b < 0.2f;
			string comps = Comps(r.transform, out bool interesting);
			if (!dark && !interesting) continue;
			cands.Add(new Cand
			{
				R = r,
				Mask = mask,
				P1 = a.x >= bd.min.x && a.x <= bd.max.x && a.y >= bd.min.y && a.y <= bd.max.y,
				Dark = dark,
				Area = bd.size.x * bd.size.y,
				C = known ? c : new Color(-1f, -1f, -1f, -1f),
				Comps = comps
			});
		}
		cands.Sort((x, y) =>
		{
			int gx = !x.P1 ? 0 : 1, gy = !y.P1 ? 0 : 1;
			if (gx != gy) return gx - gy;
			if (x.Dark != y.Dark) return x.Dark ? -1 : 1;
			return y.Area.CompareTo(x.Area);
		});
		if (cands.Count > 20) cands.RemoveRange(20, cands.Count - 20);

		var sig = new StringBuilder();
		foreach (Cand k in cands) sig.Append(k.R.GetInstanceID()).Append(':').Append(k.Mask).Append(k.P1 ? 'a' : 'b').Append(';');
		string s = sig.ToString();
		if (s == lastSig || Time.unscaledTime - lastLogged < 4f) return;
		lastSig = s;
		lastLogged = Time.unscaledTime;
		logsInScene++;

		var sb = new StringBuilder();
		Camera cam = GameCameras.instance != null ? GameCameras.instance.mainCamera : null;
		Vector3 cp = cam != null ? cam.transform.position : Vector3.zero;
		sb.Append($"[Dark diag] scene {sceneObj.name} (#{logsInScene}), P1 ({a.x:0.0},{a.y:0.0}) P2 ({b.x:0.0},{b.y:0.0}) cam ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0})");
		if (cam != null) sb.Append(cam.orthographic ? $" ortho {cam.orthographicSize:0.0}" : $" fov {cam.fieldOfView:0.0}");
		sb.Append($" focus {CameraFocus.Focus}, P2 hole {(P2Light.HoleActive ? "on" : "off")} at ({P2Light.HolePos.x:0.0},{P2Light.HolePos.y:0.0},{P2Light.HolePos.z:0.0}) scale {P2Light.HoleScale:0.00} level1 {P2Light.LastLevel1} level2 {P2Light.Level2}");
		SpriteRenderer vig = p1.vignette;
		if (vig != null)
		{
			Vector3 vp = vig.transform.position;
			Bounds vb = vig.bounds;
			string st = p1.vignetteFSM != null ? p1.vignetteFSM.ActiveStateName : "?";
			sb.Append($", P1 vignette {(vig.enabled && vig.gameObject.activeInHierarchy ? "on" : "off")} at ({vp.x:0.0},{vp.y:0.0},{vp.z:0.0}) local {vig.transform.localScale.x:0.00} lossy {vig.transform.lossyScale.x:0.00} bounds {vb.center.x:0.0},{vb.center.y:0.0} size {vb.size.x:0.0}x{vb.size.y:0.0} FSM '{st}' (covers P2: {Inside(vb, b)})");
		}
		sb.Append($"; {cands.Count} cover(s):");
		foreach (Cand k in cands)
		{
			Renderer r = k.R;
			Bounds bd = r.bounds;
			sb.Append("\n    ").Append(Path(r.transform)).Append(" [").Append(r.GetType().Name).Append(']');
			if (r is SpriteRenderer sr) sb.Append(" sprite '").Append(sr.sprite != null ? sr.sprite.name : "-").Append('\'');
			Material m = r.sharedMaterial;
			sb.Append(" mat '").Append(m != null ? m.name : "-").Append("' shader '").Append(m != null && m.shader != null ? m.shader.name : "-").Append('\'');
			sb.Append(k.C.a < 0f ? " colour ?" : $" colour ({k.C.r:0.00},{k.C.g:0.00},{k.C.b:0.00},{k.C.a:0.00})");
			sb.Append(k.Dark ? " DARK" : "");
			sb.Append($" bounds ({bd.center.x:0.0},{bd.center.y:0.0}) size {bd.size.x:0.0}x{bd.size.y:0.0} z {r.transform.position.z:0.00}");
			sb.Append(" layer ").Append(LayerMask.LayerToName(r.gameObject.layer)).Append(" sort ").Append(r.sortingLayerName).Append('/').Append(r.sortingOrder);
			sb.Append(" covers [");
			bool first = true;
			for (int i = 0; i < OffsetNames.Length; i++)
			{
				if ((k.Mask & (1 << i)) == 0) continue;
				if (!first) sb.Append(',');
				sb.Append(OffsetNames[i]);
				first = false;
			}
			sb.Append("] P1 ").Append(k.P1 ? "too" : "no");
			if (k.Comps.Length > 0) sb.Append(" {").Append(k.Comps).Append('}');
		}
		Extras(sb, b, pts);
		Plugin.Log.LogInfo(sb.ToString());
	}

	// Remaskers and DarknessRegions over P2's points, the tunnel curtain's state, and the darkness camera.
	private static void Extras(StringBuilder sb, Vector2 b, Vector2[] pts)
	{
		sb.Append("\n  Remaskers over P2's points:");
		int n = 0;
		Type rt = RemaskerType;
		foreach (UnityEngine.Object o in rt != null ? UnityEngine.Object.FindObjectsByType(rt, FindObjectsSortMode.None) : new UnityEngine.Object[0])
		{
			if (!(o is MonoBehaviour r) || r == null || !Over(r, pts)) continue;
			n++;
			sb.Append(' ').Append(Path(r.transform)).Append('(').Append(RemaskerState(r)).Append(')');
		}
		if (n == 0) sb.Append(" none");
		sb.Append("\n  DarknessRegions over P2's points:");
		n = 0;
		foreach (DarknessRegion d in UnityEngine.Object.FindObjectsByType<DarknessRegion>(FindObjectsSortMode.None))
		{
			if (d == null || !Over(d, pts)) continue;
			n++;
			sb.Append(' ').Append(Path(d.transform)).Append($"(level {Field(d, "darknessLevel")}, priority {Field(d, "priority")}, enabled {d.isActiveAndEnabled}, inside {d.InsideCount})");
		}
		if (n == 0) sb.Append(" none");
		var inside = typeof(MaskerBlackout).GetField("_insideMasks", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as HashSet<UnityEngine.Object>;
		var active = typeof(MaskerBlackout).GetField("_activeBlackouts", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as HashSet<MaskerBlackout>;
		sb.Append($"\n  MaskerBlackout: inside masks {inside?.Count ?? -1}, active curtains {active?.Count ?? -1}, Mixed {BlackoutFix.Mixed}");
		foreach (DarknessCameraEffect d in UnityEngine.Object.FindObjectsByType<DarknessCameraEffect>(FindObjectsSortMode.None))
		{
			Camera c = d != null ? d.GetComponent<Camera>() : null;
			if (c == null) continue;
			sb.Append($"\n  Darkness camera '{d.name}': enabled {c.enabled && d.isActiveAndEnabled}, clear {c.clearFlags} {c.backgroundColor}, mask {c.cullingMask:X} [{Layers(c.cullingMask)}], pos ({c.transform.position.x:0.0},{c.transform.position.y:0.0},{c.transform.position.z:0.0}), {(c.orthographic ? $"ortho {c.orthographicSize:0.0}" : $"fov {c.fieldOfView:0.0}")}");
		}
	}

	private static string Layers(int mask)
	{
		var l = new List<string>();
		for (int i = 0; i < 32; i++)
		{
			if ((mask & (1 << i)) != 0)
			{
				string n = LayerMask.LayerToName(i);
				l.Add(string.IsNullOrEmpty(n) ? i.ToString() : n);
			}
		}
		return string.Join(",", l);
	}

	private static bool Over(Component c, Vector2[] pts)
	{
		foreach (Collider2D col in c.GetComponents<Collider2D>())
		{
			if (col == null) continue;
			foreach (Vector2 p in pts)
			{
				if (col.OverlapPoint(p)) return true;
			}
		}
		return false;
	}

	private static bool Inside(Bounds bd, Vector2 p) => p.x >= bd.min.x && p.x <= bd.max.x && p.y >= bd.min.y && p.y <= bd.max.y;

	private static bool Ours(Transform t)
	{
		for (; t != null; t = t.parent)
		{
			string n = t.name;
			if (n.StartsWith("CoopFix_", StringComparison.Ordinal) || n.IndexOf("Hud", StringComparison.OrdinalIgnoreCase) >= 0) return true;
		}
		return false;
	}

	private static bool ColorOf(Renderer r, out Color c)
	{
		Material m = r.sharedMaterial;
		bool matColor = m != null && m.HasProperty("_Color");
		if (r is SpriteRenderer sr)
		{
			c = sr.color * (matColor ? m.color : Color.white);
			return true;
		}
		tk2dBaseSprite tk = r.GetComponent<tk2dBaseSprite>();
		if (tk != null)
		{
			c = tk.color * (matColor ? m.color : Color.white);
			return true;
		}
		c = matColor ? m.color : Color.white;
		return matColor;
	}

	// Mask/fade/darkness components on the object and its ancestors, with their state where easy.
	private static string Comps(Transform t, out bool interesting)
	{
		interesting = false;
		var sb = new StringBuilder();
		int depth = 0;
		for (Transform x = t; x != null && depth < 8; x = x.parent, depth++)
		{
			foreach (Component c in x.GetComponents<Component>())
			{
				if (c == null) continue;
				string tn = c.GetType().Name;
				bool hit = false;
				foreach (string k in Interesting)
				{
					if (tn.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)
					{
						hit = true;
						break;
					}
				}
				if (!hit) continue;
				interesting = true;
				if (sb.Length > 0) sb.Append(", ");
				if (depth > 0) sb.Append('^').Append(depth).Append(' ');
				sb.Append(tn);
				if (tn == "Remasker" && c is MonoBehaviour rm)
				{
					sb.Append('(').Append(RemaskerState(rm)).Append(')');
				}
				else if (c is DarknessRegion d)
				{
					sb.Append($"(level {Field(d, "darknessLevel")}, inside {d.InsideCount})");
				}
				else if (tn == "MaskByYPos")
				{
					sb.Append($"(aboveY {Field(c, "maskIfAboveY")} {Field(c, "aboveYPos")}, belowY {Field(c, "maskIfBelowY")} {Field(c, "belowYPos")}, shown {Field(c, "wasActive")})");
				}
				else if (Alpha(c, out float al))
				{
					sb.Append($"(alpha {al:0.00})");
				}
			}
		}
		return sb.ToString();
	}

	private static readonly Type RemaskerType = HarmonyLib.AccessTools.TypeByName("Remasker");

	private static string RemaskerState(MonoBehaviour r) =>
		$"enabled {r.isActiveAndEnabled}, inside {Field(r, "isInside")}, covered {Field(r, "isCovered")}, uncoveredOnce {Field(r, "hasBeenUncovered")}, frozen {Field(r, "isFrozen")}, blackout {Field(r, "blackoutMask")}, inverse {Field(r, "inverse")}, forceUncovered {r.GetType().GetProperty("ForceUncovered")?.GetValue(r)}, alpha {(Alpha(r, out float a) ? a.ToString("0.00") : "?")}";

	private static bool Alpha(Component c, out float a)
	{
		a = 0f;
		Type t = c.GetType();
		if (!AlphaProp.TryGetValue(t, out PropertyInfo p))
		{
			p = t.GetProperty("AlphaSelf", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
			AlphaProp[t] = p;
		}
		if (p == null || p.PropertyType != typeof(float)) return false;
		a = (float)p.GetValue(c);
		return true;
	}

	private static string Field(object o, string name)
	{
		for (Type t = o.GetType(); t != null; t = t.BaseType)
		{
			FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
			if (f != null)
			{
				object v = f.GetValue(o);
				return v is float fl ? fl.ToString("0.00") : (v?.ToString() ?? "null");
			}
		}
		return "?";
	}

	private static string Path(Transform t)
	{
		var parts = new List<string>();
		for (int i = 0; t != null && i < 5; i++, t = t.parent) parts.Add(t.name);
		if (t != null) parts.Add("..");
		parts.Reverse();
		return string.Join("/", parts);
	}
}
