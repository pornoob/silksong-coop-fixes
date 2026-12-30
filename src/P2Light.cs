// P2's light as if she were the main hero too: the same rules as P1's light, evaluated where P2 is.
//
// The mod (CoopLights) gives P2 a light of its own: a cutout with the first TransparentFX sprite it finds in the scene
// (one session it was 'ultrawide_cutout', a one-sided gradient: bright in front, dull behind, flipping with P2's facing),
// and every frame it copies P1's HeroLight colour and P1's character tint onto P2 (so P2 shows the lighting of P1's spot).
// Here, in three parts:
// 1. Tint: CharacterTint keeps its regions in a STATIC list shared by every character; make it per character, and stop
//    the mod's copy of P1's _CharacterTintColor onto P2 (P1's _AmbientLerp stays: it is scene state, not position).
// 2. HeroLight colour: P2 takes P1's scene base colour and alpha, and her own SceneAppearanceRegions do the rest.
// 3. Darkness hole: P1's visible light is the transparent centre of the Vignette sprite (vignette_large_v01) around P1,
//    sized by the Darkness Level. P2 gets a TransparentFX cutout made from that same sprite inverted (same shape), not
//    flipped with her facing, sized by the Darkness Level of the DarknessRegions P2 is inside (P1's level when the same).
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class ModLights
{
	internal static readonly Type Type = AccessTools.TypeByName("SilksongCoop.CoopLights");
	internal static readonly AccessTools.FieldRef<GameObject> P2Light =
		Type == null ? null : AccessTools.StaticFieldRefAccess<GameObject>(AccessTools.Field(Type, "p2Light"));
}

// ---- 1. Tint per character -------------------------------------------------------------------------------------

[HarmonyPatch(typeof(CharacterTint))]
internal static class TintPerCharacterPatch
{
	private static readonly List<SceneAppearanceRegion> Shared =
		(List<SceneAppearanceRegion>)AccessTools.Field(typeof(CharacterTint), "_regions").GetValue(null);
	private static readonly Dictionary<CharacterTint, List<SceneAppearanceRegion>> Per = new Dictionary<CharacterTint, List<SceneAppearanceRegion>>();
	internal static string DiagCounts()
	{
		int sum = 0;
		foreach (List<SceneAppearanceRegion> l in Per.Values)
		{
			sum += l?.Count ?? 0;
		}
		return $"tintPer {Per.Count} ({sum} regions), game tint regions {Shared?.Count ?? -1}";
	}
	private static bool hooked;

	private static List<SceneAppearanceRegion> Load(CharacterTint t)
	{
		if (!hooked)
		{
			hooked = true;
			UnityEngine.SceneManagement.SceneManager.sceneUnloaded += _ =>
			{
				var dead = new List<CharacterTint>();
				foreach (var k in Per.Keys)
				{
					if (k == null) dead.Add(k);
				}
				foreach (var k in dead) Per.Remove(k);
			};
		}
		if (!Per.TryGetValue(t, out var l))
		{
			Per[t] = l = new List<SceneAppearanceRegion>();
		}
		l.RemoveAll(r => r == null);
		Shared.Clear();
		Shared.AddRange(l);
		return l;
	}

	[HarmonyPrefix, HarmonyPatch("Awake")]
	private static void AwakePrefix() => Shared.Clear();

	[HarmonyPrefix, HarmonyPatch(nameof(CharacterTint.AddInside))]
	private static void AddPrefix(CharacterTint __instance, SceneAppearanceRegion region)
	{
		var l = Load(__instance);
		if (!l.Contains(region)) l.Add(region);
	}

	[HarmonyPrefix, HarmonyPatch(nameof(CharacterTint.RemoveInside))]
	private static void RemovePrefix(CharacterTint __instance, SceneAppearanceRegion region)
	{
		Load(__instance).Remove(region);
	}
}

// The mod writes P1's tint on P2 every frame: put P2's own back right after.
[HarmonyPatch]
internal static class NoTintCopyPatch
{
	private static readonly int Tint = Shader.PropertyToID("_CharacterTintColor");
	private static readonly MaterialPropertyBlock Block = new MaterialPropertyBlock();
	private static bool logged;

	private static MethodBase TargetMethod() => AccessTools.Method(ModLights.Type, "MirrorShaderPositions");

	private static void Prefix(HeroController p2, out Color __state)
	{
		__state = Color.white;
		MeshRenderer r = p2 != null ? p2.GetComponent<MeshRenderer>() : null;
		if (r == null) return;
		r.GetPropertyBlock(Block);
		if (p2.GetComponent<CharacterTint>() != null && Block.HasColor(Tint))
		{
			__state = Block.GetColor(Tint);
		}
	}

	private static void Postfix(HeroController p2, Color __state)
	{
		MeshRenderer r = p2 != null ? p2.GetComponent<MeshRenderer>() : null;
		if (r == null) return;
		r.GetPropertyBlock(Block);
		Block.SetColor(Tint, __state);
		r.SetPropertyBlock(Block);
		if (!logged)
		{
			logged = true;
			Plugin.Log.LogInfo($"[P2 light] P2 keeps her own character tint {__state} (not P1's) (logged once)");
		}
	}
}

// ---- 2. HeroLight colour by P2's own regions ----------------------------------------------------------------------

[HarmonyPatch]
internal static class OwnHeroLightPatch
{
	private static bool logged;

	private static MethodBase TargetMethod() => AccessTools.Method(ModLights.Type, "MirrorHeroLight");

	private static bool Prefix(HeroController p1, HeroController p2)
	{
		try
		{
			if (p1 == null || p2 == null || !p2.gameObject.activeInHierarchy) return false;
			HeroLight h1 = p1.heroLight, h2 = p2.heroLight;
			Transform t1 = p1.transform.Find("HeroLight"), t2 = p2.transform.Find("HeroLight");
			SpriteRenderer s1 = t1 != null ? t1.GetComponent<SpriteRenderer>() : null;
			SpriteRenderer s2 = t2 != null ? t2.GetComponent<SpriteRenderer>() : null;
			if (h1 == null || h2 == null || s1 == null || s2 == null) return true; // not the usual layout: the mod's way
			if (h2.MaterialColor != h1.MaterialColor) h2.MaterialColor = h1.MaterialColor;
			// Scene state from P1; the setters recompute the colour with P2's own region lerp.
			h2.BaseColor = h1.BaseColor;
			h2.Alpha = h1.Alpha;
			// As the mod did: no double glow where the two stand together.
			float ext = Mathf.Max(s1.bounds.extents.x, 0.01f);
			float f = Mathf.Clamp01(Vector2.Distance(p1.transform.position, p2.transform.position) / ext);
			f *= f;
			Color c = s2.color;
			c.a *= f;
			s2.color = c;
			s2.enabled = s1.enabled;
			t2.localScale = t1.localScale;
			Transform d1 = t1.Find("white_light_donut"), d2 = t2.Find("white_light_donut");
			SpriteRenderer ds1 = d1 != null ? d1.GetComponent<SpriteRenderer>() : null;
			SpriteRenderer ds2 = d2 != null ? d2.GetComponent<SpriteRenderer>() : null;
			if (ds1 != null && ds2 != null)
			{
				Color dc = ds2.color;
				dc.a *= f;
				ds2.color = dc;
				ds2.enabled = ds1.enabled;
				d2.localScale = d1.localScale;
			}
			if (!logged)
			{
				logged = true;
				Plugin.Log.LogInfo($"[P2 light] P2's HeroLight follows her own regions (base {h1.BaseColor}, alpha {h1.Alpha:0.##}) (logged once)");
			}
			return false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[P2 light] HeroLight: " + e.Message);
			return true;
		}
	}
}

// ---- 3. Darkness hole: P1's vignette shape, P2's own darkness level -----------------------------------------------

// While our cutout is up, the mod doesn't build its own.
[HarmonyPatch]
internal static class NoModCutoutPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(ModLights.Type, "EnsureP2Light");

	private static bool Prefix() => !P2Light.Ready;
}

// Diagnosis of the darkness level flips seen in Cog_Bench (Darkness Control in 'In Hazard Death', level 0/1/0/1).
[HarmonyPatch(typeof(DarknessRegion), nameof(DarknessRegion.SetDarknessLevel))]
internal static class DarknessLevelLogPatch
{
	private static void Prefix(int darknessLevel) => P2Light.NoteLevelChange(darknessLevel);
}

// The camera on P2 alone (L3+R3): the darkness swaps sides. P1's vignette is a finite sprite centred on P1 with solid
// black borders around it ('Darkness Border'); the top and bottom ones start 58 u from the centre (at scale 5.5). With
// the camera on P2 that far from P1 (seen in Greymoor_03, P2 100 u above P1) the border's straight edge crossed the
// screen: darker on the border's side, P2's hole doesn't clear it as it clears the sprite. So while the camera follows
// only P2 the vignette sits on P2 (at P1's darkness level) and the hole goes to P1.
// The mod's CoopVignette.Tick puts the rig on P1 every frame: right after it, here.
[HarmonyPatch]
internal static class VignetteOnFocusPatch
{
	private static readonly Type Vig = AccessTools.TypeByName("SilksongCoop.CoopVignette");
	private static readonly AccessTools.FieldRef<Transform> Rig =
		Vig == null || AccessTools.Field(Vig, "rig") == null ? null : AccessTools.StaticFieldRefAccess<Transform>(AccessTools.Field(Vig, "rig"));
	private static bool logged;

	private static bool Prepare() => Vig != null && AccessTools.Method(Vig, "Tick") != null && Rig != null;

	private static MethodBase TargetMethod() => AccessTools.Method(Vig, "Tick");

	// True while P1's vignette is centred on P2.
	internal static bool Swapped { get; private set; }

	private static void Postfix()
	{
		Swapped = false;
		if (CameraFocus.Focus != 2 || !P2Light.Ready || !Coop.Bind() || !Coop.P2Exists())
		{
			return; // without our hole (it goes to P1) nothing would light P1: leave it as it was
		}
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Hero();
		Transform rig = Rig();
		// A detached vignette (HeroLight.Detach) doesn't move with the rig: the hole must then stay with P2.
		if (p1 == null || p1.vignette == null || rig == null || p1.vignette.transform.parent != rig
			|| p2 == null || !p2.gameObject.activeInHierarchy)
		{
			return;
		}
		Vector3 p = p2.transform.position;
		rig.position = new Vector3(p.x, p.y, rig.position.z);
		Swapped = true;
		if (!logged)
		{
			logged = true;
			Plugin.Log.LogInfo("[P2 light] camera on P2 alone: P1's vignette sits on P2 and the hole on P1 (logged once)");
		}
	}
}

internal static class P2Light
{
	internal static bool Ready => go != null; // built: the mod doesn't put its own back
	// For the diagnosis (DarkDiag): the hole's state as of the last LateTick.
	internal static int LastLevel1 = int.MinValue;
	internal static int Level2 => level2;
	internal static bool HoleActive => go != null && go.activeSelf;
	internal static Vector3 HolePos => go != null ? go.transform.position : Vector3.zero;
	internal static float HoleScale => go != null ? go.transform.localScale.x : 0f;

	private static GameObject go;
	private static SpriteRenderer sr;
	private static Sprite inverted, invertedFrom;
	private static bool invertFailed;
	internal static readonly Dictionary<int, float> ScaleOf = new Dictionary<int, float> { { -1, 10.5f }, { 0, 5.5f }, { 1, 2.7f } };
	private static readonly AccessTools.FieldRef<DarknessRegion, int> RegionLevel = AccessTools.FieldRefAccess<DarknessRegion, int>("darknessLevel");
	private static readonly AccessTools.FieldRef<DarknessRegion, int> RegionPriority = AccessTools.FieldRefAccess<DarknessRegion, int>("priority");
	private static readonly List<DarknessRegion> P1Inside =
		(List<DarknessRegion>)AccessTools.Field(typeof(DarknessRegion), "_insideRegions").GetValue(null);

	private static DarknessRegion[] regions = new DarknessRegion[0];
	private static int regionsScene = -1;
	private static float nextRegionScan, nextProbe;
	private static readonly List<DarknessRegion> inside = new List<DarknessRegion>();
	internal static string DiagCounts() => $"inside {inside.Count}, regions {regions?.Length ?? 0}, game P1Inside {P1Inside?.Count ?? -1}";
	private static int level2 = int.MinValue, pendingLevel = int.MinValue;
	private static float pendingSince, scale2 = -1f, scaleVel;
	private static int stableLevel = int.MinValue;
	private static float stableSince;
	private static int lastLog = int.MinValue;

	// darkness level change diagnosis
	private static float checkAt = -1f;
	private static int checkLevel;
	private static float nextLevelLog;

	public static void LateTick()
	{
		LevelCheck();
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			Hide();
			return;
		}
		HeroController p1 = Coop.P1Hero(), p2 = Coop.P2Hero();
		if (p1 == null || p2 == null || p1.vignette == null || p1.vignetteFSM == null || !p2.gameObject.activeInHierarchy
			|| !p1.vignette.enabled || !p1.vignette.gameObject.activeInHierarchy)
		{
			Hide();
			return;
		}
		Transform vig = p1.vignette.transform;
		float local = Mathf.Abs(vig.localScale.x);
		if (local < 0.001f)
		{
			Hide();
			return;
		}
		float rig = Mathf.Abs(vig.lossyScale.x) / local; // the mod's rig (zoom) and any parent scale

		int level1 = p1.vignetteFSM.FsmVariables.GetFsmInt("Darkness Level").Value;
		LastLevel1 = level1;
		Learn(p1, level1, local);
		int want = P2Level(p2, level1);
		float now = Time.unscaledTime;
		if (want != pendingLevel)
		{
			pendingLevel = want;
			pendingSince = now;
		}
		if (level2 == int.MinValue || (want != level2 && now - pendingSince >= 0.3f))
		{
			if (level2 != int.MinValue)
			{
				Plugin.Log.LogInfo($"[P2 light] P2's darkness level {level2} -> {want} (P1 {level1}; P2 inside [{Names(inside)}])");
			}
			level2 = want;
		}
		// Swapped (camera on P2 alone): the hole is P1's, on the vignette's own level (P1's), so it follows it exactly.
		bool swapped = VignetteOnFocusPatch.Swapped && CameraFocus.Focus == 2;
		float target = level2 == level1 || swapped ? local : (ScaleOf.TryGetValue(level2, out float s) ? s : local);
		bool locked = swapped || (level2 == level1 && Mathf.Abs(scale2 - target) < 0.05f); // already with P1: follow her exactly
		if (scale2 < 0f || locked)
		{
			scale2 = target;
			scaleVel = 0f;
		}
		else
		{
			scale2 = Mathf.SmoothDamp(scale2, target, ref scaleVel, level2 == level1 ? 0.15f : 0.5f, Mathf.Infinity, Time.deltaTime);
		}

		if (!Ensure(p1, p2))
		{
			Hide();
			return;
		}
		if (!go.activeSelf)
		{
			go.SetActive(true);
		}
		GameObject mod = ModLights.P2Light != null ? ModLights.P2Light() : null; // ours is up: no mod cutout
		if (mod != null)
		{
			UnityEngine.Object.Destroy(mod);
			ModLights.P2Light() = null;
		}
		Vector3 offset = vig.position - (swapped ? p2 : p1).transform.position; // the vignette sits just below its hero (and nearer the camera)
		if (((Vector2)offset).sqrMagnitude > 4f * rig * rig)
		{
			offset = new Vector3(0f, -0.58f * rig, offset.z); // vignette detached (HeroLight.Detach), or the swap's first or last frame: use its usual spot
		}
		Vector3 pos = (swapped ? p1 : p2).transform.position + new Vector3(offset.x, offset.y, 0f);
		pos.z = vig.position.z;
		go.transform.position = pos;
		float w = scale2 * rig;
		go.transform.localScale = new Vector3(w, w, 1f);
		int key = level2 * 1000 + Mathf.RoundToInt(scale2 * 10f);
		if (!swapped && key != lastLog && Mathf.Abs(scale2 - target) < 0.05f)
		{
			lastLog = key;
			Plugin.Log.LogInfo($"[P2 light] P2's hole: level {level2}, scale {scale2:0.00} x rig {rig:0.00} (P1 level {level1}, scale {local:0.00})");
		}
	}

	private static void Hide()
	{
		if (go != null && go.activeSelf) go.SetActive(false);
	}

	// Learn level -> scale from P1 when her vignette has been steady for 1 s.
	private static void Learn(HeroController p1, int level1, float local)
	{
		string state = p1.vignetteFSM.ActiveStateName;
		if (level1 != stableLevel || state != "Idle")
		{
			stableLevel = state != "Idle" ? int.MinValue : level1;
			stableSince = Time.unscaledTime;
			return;
		}
		if (Time.unscaledTime - stableSince > 1f && (!ScaleOf.TryGetValue(level1, out float old) || Mathf.Abs(old - local) > 0.05f))
		{
			ScaleOf[level1] = local;
			Plugin.Log.LogInfo($"[P2 light] darkness level {level1} = vignette scale {local:0.00} (learned from P1)");
		}
	}

	// The level P1 would have where P2 stands: same rules as DarknessRegion.OnInsideStateChanged.
	private static int P2Level(HeroController p2, int level1)
	{
		float now = Time.unscaledTime;
		int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
		if (scene != regionsScene || now >= nextRegionScan)
		{
			if (scene != regionsScene)
			{
				inside.Clear();
				level2 = int.MinValue;
			}
			regionsScene = scene;
			nextRegionScan = now + 3f;
			regions = UnityEngine.Object.FindObjectsByType<DarknessRegion>(FindObjectsSortMode.None);
		}
		if (now >= nextProbe)
		{
			nextProbe = now + 0.1f;
			Collider2D body = p2.GetComponent<Collider2D>();
			Vector2 p = p2.transform.position;
			inside.RemoveAll(r => r == null || !Touches(r, body, p));
			foreach (DarknessRegion r in regions)
			{
				if (r != null && !inside.Contains(r) && Touches(r, body, p))
				{
					inside.Add(r); // entry order, as the game keeps it
				}
			}
		}
		if (inside.Count == 0)
		{
			GameManager gm = GameManager.SilentInstance;
			return P1Inside.Count > 0 && gm != null && gm.sm != null ? gm.sm.darknessLevel : level1;
		}
		DarknessRegion pick = inside[inside.Count - 1];
		for (int i = inside.Count - 1; i >= 0; i--)
		{
			if (RegionPriority(pick) > RegionPriority(inside[i]))
			{
				break; // the game stops here (it keeps the level it had); the pick so far is the closest equivalent
			}
			pick = inside[i];
		}
		return RegionLevel(pick);
	}

	private static bool Touches(DarknessRegion r, Collider2D body, Vector2 p)
	{
		if (!r.isActiveAndEnabled) return false;
		Collider2D c = r.GetComponent<Collider2D>();
		if (c == null || !c.enabled) return false;
		return body != null ? c.Distance(body).isOverlapped : c.OverlapPoint(p);
	}

	private static string Names(List<DarknessRegion> l)
	{
		var n = new List<string>();
		foreach (var r in l) if (r != null) n.Add($"{r.name}:{RegionLevel(r)}");
		return string.Join(", ", n);
	}

	private static bool Ensure(HeroController p1, HeroController p2)
	{
		Sprite src = p1.vignette.sprite;
		if (src == null) return false;
		if (inverted == null || invertedFrom != src)
		{
			if (invertFailed && invertedFrom == src) return false;
			invertedFrom = src;
			inverted = Invert(src);
			invertFailed = inverted == null;
			if (inverted == null) return false;
			if (sr != null) sr.sprite = inverted;
		}
		if (go != null) return true;
		Transform refT = p2.transform.Find("Charm Effects/White Circlet Light") ?? p1.transform.Find("Charm Effects/White Circlet Light");
		SpriteRenderer refSr = refT != null ? refT.GetComponent<SpriteRenderer>() : null;
		if (refSr == null || refSr.sharedMaterial == null)
		{
			return false;
		}
		go = new GameObject("CoopFix_P2VignetteCutout") { layer = refT.gameObject.layer };
		UnityEngine.Object.DontDestroyOnLoad(go);
		go.SetActive(false);
		sr = go.AddComponent<SpriteRenderer>();
		sr.sprite = inverted;
		sr.sharedMaterial = refSr.sharedMaterial;
		Color c = refSr.color;
		c.a = 1f;
		sr.color = c;
		sr.sortingLayerID = refSr.sortingLayerID;
		sr.sortingOrder = refSr.sortingOrder;
		Plugin.Log.LogInfo($"[P2 light] P2's darkness hole built from P1's vignette '{src.name}' (material '{refSr.sharedMaterial.name}', colour {c}, layer {go.layer}); the mod's cutout is off");
		return true;
	}

	// The vignette's darkness turned into a cutout: light where the vignette is clear. Works with unreadable textures.
	private static Sprite Invert(Sprite s)
	{
		RenderTexture prev = RenderTexture.active, rt = null;
		try
		{
			Texture2D t = s.texture;
			Rect r = s.textureRect;
			rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
			Graphics.Blit(t, rt);
			RenderTexture.active = rt;
			int w = Mathf.RoundToInt(r.width), h = Mathf.RoundToInt(r.height);
			var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
			tex.ReadPixels(new Rect(r.x, r.y, w, h), 0, 0);
			tex.Apply();
			Color32[] px = tex.GetPixels32();
			// Which channel holds the darkness: the one that differs most between the centre and a corner.
			Color32 mid = px[(h / 2) * w + w / 2], corner = px[(h / 16) * w + w / 16];
			int da = Math.Abs(mid.a - corner.a), dr = Math.Abs(mid.r - corner.r);
			bool useAlpha = da >= dr;
			bool midHigh = useAlpha ? mid.a > corner.a : mid.r > corner.r; // the centre must come out lit
			for (int i = 0; i < px.Length; i++)
			{
				int v = useAlpha ? px[i].a : px[i].r;
				byte a = (byte)(midHigh ? v : 255 - v);
				px[i] = new Color32(255, 255, 255, a);
			}
			tex.SetPixels32(px);
			tex.wrapMode = TextureWrapMode.Clamp;
			tex.Apply(false, true);
			Plugin.Log.LogInfo($"[P2 light] vignette '{s.name}' {w}x{h} (rect {r}, packed {s.packed}): centre {mid}, corner {corner}; cutout from {(useAlpha ? "alpha" : "red")}{(midHigh ? "" : " inverted")}");
			Vector2 piv = s.pivot - s.textureRectOffset; // pivot in pixels inside the copied rect
			return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(piv.x / w, piv.y / h), s.pixelsPerUnit, 0, SpriteMeshType.FullRect);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[P2 light] could not copy the vignette sprite, P2 keeps the mod's light: " + e.Message);
			return null;
		}
		finally
		{
			RenderTexture.active = prev;
			if (rt != null) RenderTexture.ReleaseTemporary(rt);
		}
	}

	internal static void NoteLevelChange(int level)
	{
		try
		{
			NoteLevelChangeInner(level);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Darkness level] " + e.Message);
		}
	}

	private static void NoteLevelChangeInner(int level)
	{
		HeroController h = HeroController.SilentInstance;
		if (h == null || h.vignetteFSM == null || h.vignette == null) return;
		int cur = h.vignetteFSM.FsmVariables.GetFsmInt("Darkness Level").Value;
		if (cur == level) return;
		if (Time.unscaledTime >= nextLevelLog)
		{
			nextLevelLog = Time.unscaledTime + 0.25f;
			Plugin.Log.LogInfo($"[Darkness level] {cur} -> {level}; Darkness Control in '{h.vignetteFSM.ActiveStateName}', vignette scale {h.vignette.transform.localScale.x:0.00}");
		}
		checkAt = Time.unscaledTime + 0.6f;
		checkLevel = level;
	}

	private static void LevelCheck()
	{
		if (checkAt < 0f || Time.unscaledTime < checkAt) return;
		checkAt = -1f;
		HeroController h = HeroController.SilentInstance;
		if (h == null || h.vignetteFSM == null || h.vignette == null) return;
		Plugin.Log.LogInfo($"[Darkness level] 0.6 s after -> {checkLevel}: Darkness Control in '{h.vignetteFSM.ActiveStateName}', vignette scale {h.vignette.transform.localScale.x:0.00}");
	}
}
