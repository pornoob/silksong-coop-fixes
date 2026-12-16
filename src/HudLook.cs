// El panel de P2 con gráficos del juego en vez de los dibujados por el mod:
// - Emblema: la imagen del emblema (ToolCrest.CrestSprite) en vez de su nombre en texto.
// - Máscaras: se copia la máscara que el juego dibuja en el HUD de P1 (tk2d o SpriteRenderer).
//   Si no se encuentra, quedan las del mod, y se escribe en el log lo que hay en el HUD para afinarlo.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class HudCrestPatch
{
	private static Type coopHud;
	private static Type coopBuild;
	private static MethodInfo outlined;
	private static FieldInfo smallStyle;
	private static PropertyInfo p2Crest;
	private static PropertyInfo hudTools;
	private static readonly Color P2Color = new Color(1f, 0.7f, 0.2f);

	private static MethodBase TargetMethod()
	{
		coopHud = AccessTools.TypeByName("SilksongCoop.CoopHud");
		coopBuild = AccessTools.TypeByName("SilksongCoop.CoopBuild");
		outlined = AccessTools.Method(coopHud, "Outlined");
		smallStyle = AccessTools.Field(coopHud, "smallStyle");
		p2Crest = AccessTools.Property(coopBuild, "P2Crest");
		hudTools = AccessTools.Property(coopBuild, "P2HudTools");
		return AccessTools.Method(coopHud, "DrawBuild");
	}

	private static bool Prefix(object __instance, float x, float y, float width, float scale)
	{
		if (HudSpool.Active)
		{
			return false;
		}
		try
		{
			var style = (GUIStyle)smallStyle.GetValue(__instance);
			float size = 44f * scale;
			float cx = x;
			string crestId = p2Crest.GetValue(null) as string;
			ToolCrest crest = string.IsNullOrEmpty(crestId) ? null : ToolItemManager.GetCrestByName(crestId);
			foreach (object o in (Array)hudTools.GetValue(null))
			{
				Type t = o.GetType();
				var icon = (Sprite)t.GetField("Icon").GetValue(o);
				if (icon == null)
				{
					continue;
				}
				var uv = (Rect)t.GetField("Uv").GetValue(o);
				bool empty = (bool)t.GetField("Empty").GetValue(o);
				bool showAmount = (bool)t.GetField("ShowAmount").GetValue(o);
				int amount = (int)t.GetField("Amount").GetValue(o);
				Rect r = icon.rect;
				float k = size / Mathf.Max(r.width, r.height);
				float w = r.width * k, h = r.height * k;
				GUI.color = empty ? new Color(1f, 1f, 1f, 0.35f) : Color.white;
				GUI.DrawTextureWithTexCoords(new Rect(cx + (size - w) / 2f, y + (size - h) / 2f, w, h), icon.texture, uv);
				GUI.color = Color.white;
				if (showAmount)
				{
					outlined.Invoke(null, new object[] { new Rect(cx, y + size * 0.55f, size, size * 0.5f), amount.ToString(), style, Color.white, scale });
				}
				cx += size + 6f * scale;
			}
			if (crest != null && !HudFramePatch.HasFrame)
			{
				outlined.Invoke(null, new object[] { new Rect(cx, y, x + width - cx, size), (string)crest.DisplayName, style, P2Color, scale });
			}
			return false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[HUD] crest drawing failed, using the mod's: " + e.Message);
			return true;
		}
	}

	private static void DrawSprite(Sprite s, Rect box, Color c)
	{
		Texture tex = s.texture;
		Rect tr = s.textureRect;
		var uv = new Rect(tr.x / tex.width, tr.y / tex.height, tr.width / tex.width, tr.height / tex.height);
		float k = Mathf.Min(box.width / tr.width, box.height / tr.height);
		float w = tr.width * k, h = tr.height * k;
		GUI.color = c;
		GUI.DrawTextureWithTexCoords(new Rect(box.x + (box.width - w) / 2f, box.y + (box.height - h) / 2f, w, h), tex, uv);
		GUI.color = Color.white;
	}
}

[HarmonyPatch]
internal static class HudMaskPatch
{
	private static Type coopHud;
	private static FieldInfo maskFull;
	private static FieldInfo maskEmpty;
	private static bool done;
	private static float nextTry;
	private static int tries;

	private static MethodBase TargetMethod()
	{
		coopHud = AccessTools.TypeByName("SilksongCoop.CoopHud");
		maskFull = AccessTools.Field(coopHud, "maskFull");
		maskEmpty = AccessTools.Field(coopHud, "maskEmpty");
		return AccessTools.Method(coopHud, "EnsureTextures");
	}

	private static Texture2D clear, savedFull, savedEmpty;

	private static void Postfix()
	{
		if (HudClone.Active)
		{
			if (clear == null)
			{
				clear = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
				clear.SetPixel(0, 0, Color.clear);
				clear.Apply();
			}
			if (maskFull.GetValue(null) != clear)
			{
				savedFull = (Texture2D)maskFull.GetValue(null);
				savedEmpty = (Texture2D)maskEmpty.GetValue(null);
				maskFull.SetValue(null, clear);
				maskEmpty.SetValue(null, clear);
			}
			return;
		}
		if (clear != null && maskFull.GetValue(null) == clear)
		{
			maskFull.SetValue(null, savedFull);
			maskEmpty.SetValue(null, savedEmpty);
		}
		if (done || Time.unscaledTime < nextTry)
		{
			return;
		}
		nextTry = Time.unscaledTime + 2f;
		tries++;
		try
		{
			Texture2D full = FindGameMask(out string from, tries == 1);
			if (full == null)
			{
				if (tries >= 5)
				{
					done = true;
					Plugin.Log.LogWarning("[HUD] no health mask found in the game's HUD; P2 keeps the mod's masks (see the dump above)");
				}
				return;
			}
			done = true;
			maskFull.SetValue(null, full);
			maskEmpty.SetValue(null, Dim(full));
			Plugin.Log.LogInfo("[HUD] P2's masks now use the game's mask from " + from);
		}
		catch (Exception e)
		{
			done = true;
			Plugin.Log.LogWarning("[HUD] mask copy failed, P2 keeps the mod's masks: " + e);
		}
	}

	private static Texture2D FindGameMask(out string from, bool dump)
	{
		from = null;
		GameCameras gc = GameCameras.instance;
		Transform root = gc != null && gc.hudCamera != null ? gc.hudCamera.transform : null;
		if (root == null)
		{
			return null;
		}
		var all = root.GetComponentsInChildren<Transform>(true);
		var healths = all.Where(t => t.name.IndexOf("health", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
		if (dump)
		{
			var sb = new StringBuilder("[HUD] game HUD objects named like 'health':");
			foreach (Transform t in healths.Take(40))
			{
				sb.Append("\n   ").Append(Path(t, root)).Append(" active=").Append(t.gameObject.activeInHierarchy)
					.Append(" [").Append(string.Join(",", t.GetComponents<Component>().Select(c => c == null ? "null" : c.GetType().Name))).Append(']');
				var tk = t.GetComponent<tk2dBaseSprite>();
				if (tk != null && tk.CurrentSprite != null)
				{
					sb.Append(" tk2d='").Append(tk.CurrentSprite.name).Append('\'');
				}
				var sr = t.GetComponent<SpriteRenderer>();
				if (sr != null && sr.sprite != null)
				{
					sb.Append(" sprite='").Append(sr.sprite.name).Append('\'');
				}
			}
			Plugin.Log.LogInfo(sb.ToString());
		}
		// The masks are children like "Health 1", "Health 2"... Take the first active one with a picture.
		foreach (Transform t in healths.Where(t => t.gameObject.activeInHierarchy).OrderBy(t => t.name))
		{
			var tk = t.GetComponent<tk2dBaseSprite>();
			if (tk != null && tk.CurrentSprite != null && tk.CurrentSprite.material != null && tk.CurrentSprite.material.mainTexture != null)
			{
				tk2dSpriteDefinition def = tk.CurrentSprite;
				Vector2[] uvs = def.uvs;
				float u0 = uvs.Min(v => v.x), u1 = uvs.Max(v => v.x), v0 = uvs.Min(v => v.y), v1 = uvs.Max(v => v.y);
				Texture2D tex = Crop(def.material.mainTexture, u0, v0, u1, v1, def.flipped != tk2dSpriteDefinition.FlipMode.None);
				from = Path(t, root) + " (tk2d '" + def.name + "')";
				return tex;
			}
			var sr = t.GetComponent<SpriteRenderer>();
			if (sr != null && sr.sprite != null)
			{
				Sprite s = sr.sprite;
				Texture st = s.texture;
				Rect r = s.textureRect;
				Texture2D tex = Crop(st, r.xMin / st.width, r.yMin / st.height, r.xMax / st.width, r.yMax / st.height, rotated: false);
				from = Path(t, root) + " (sprite '" + s.name + "')";
				return tex;
			}
		}
		return null;
	}

	public static Texture2D CropDef(tk2dSpriteDefinition def)
	{
		Vector2[] uvs = def.uvs;
		float u0 = uvs.Min(v => v.x), u1 = uvs.Max(v => v.x), v0 = uvs.Min(v => v.y), v1 = uvs.Max(v => v.y);
		return Crop(def.material.mainTexture, u0, v0, u1, v1, def.flipped != tk2dSpriteDefinition.FlipMode.None);
	}

	private static string Path(Transform t, Transform root)
	{
		var parts = new List<string>();
		for (Transform c = t; c != null && c != root; c = c.parent)
		{
			parts.Add(c.name);
		}
		parts.Reverse();
		return string.Join("/", parts);
	}

	// Copies a region of a (possibly unreadable) texture into a new square texture, centred.
	private static Texture2D Crop(Texture src, float u0, float v0, float u1, float v1, bool rotated)
	{
		int w = Mathf.Max(1, Mathf.RoundToInt((u1 - u0) * src.width));
		int h = Mathf.Max(1, Mathf.RoundToInt((v1 - v0) * src.height));
		RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
		RenderTexture prev = RenderTexture.active;
		Graphics.Blit(src, rt, new Vector2(u1 - u0, v1 - v0), new Vector2(u0, v0));
		RenderTexture.active = rt;
		var region = new Texture2D(w, h, TextureFormat.RGBA32, false);
		region.ReadPixels(new Rect(0, 0, w, h), 0, 0);
		region.Apply();
		RenderTexture.active = prev;
		RenderTexture.ReleaseTemporary(rt);
		if (rotated)
		{
			// tk2d stores rotated sprites 90 degrees turned in the atlas: turn it back.
			var turned = new Texture2D(h, w, TextureFormat.RGBA32, false);
			for (int i = 0; i < w; i++)
			{
				for (int j = 0; j < h; j++)
				{
					turned.SetPixel(j, w - 1 - i, region.GetPixel(i, j));
				}
			}
			turned.Apply();
			UnityEngine.Object.Destroy(region);
			region = turned;
			(w, h) = (h, w);
		}
		int n = Mathf.Max(w, h);
		var sq = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
		var clear = new Color[n * n];
		sq.SetPixels(clear);
		sq.SetPixels((n - w) / 2, (n - h) / 2, w, h, region.GetPixels());
		sq.Apply();
		UnityEngine.Object.Destroy(region);
		return sq;
	}

	private static Texture2D Dim(Texture2D full)
	{
		var t = new Texture2D(full.width, full.height, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
		Color[] px = full.GetPixels();
		for (int i = 0; i < px.Length; i++)
		{
			Color c = px[i];
			float g = (c.r + c.g + c.b) / 3f * 0.25f;
			px[i] = new Color(g, g, g, c.a * 0.55f);
		}
		t.SetPixels(px);
		t.Apply();
		return t;
	}
}

// El marco del HUD original (el carrete con el adorno de cada emblema), dibujado a la izquierda de las
// máscaras de P2. Se toma del BindOrbHudFrame del juego: el primer cuadro de la animación "Idle" del emblema de P2.
[HarmonyPatch]
internal static class HudFramePatch
{
	private static Type coopHud;
	private static Type coopBuild;
	private static PropertyInfo p2Crest;
	private static Func<bool> visible;
	private static readonly Dictionary<string, Texture2D> cache = new Dictionary<string, Texture2D>();
	private static string drawnCrest;

	public static bool HasFrame { get; private set; }

	private static MethodBase TargetMethod()
	{
		coopHud = AccessTools.TypeByName("SilksongCoop.CoopHud");
		coopBuild = AccessTools.TypeByName("SilksongCoop.CoopBuild");
		p2Crest = AccessTools.Property(coopBuild, "P2Crest");
		visible = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(coopHud, "Visible"));
		return AccessTools.Method(coopHud, "OnGUI");
	}

	// The mod writes "P2" where the frame goes: leave it out when the frame is drawn.
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		foreach (CodeInstruction ins in code)
		{
			if (ins.opcode == System.Reflection.Emit.OpCodes.Ldstr && (string)ins.operand == "P2")
			{
				yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(HudFramePatch), nameof(Label)));
				continue;
			}
			yield return ins;
		}
	}

	public static string Label() => HasFrame ? "" : "P2";

	private static void Postfix()
	{
		if (Event.current.type != EventType.Repaint)
		{
			return;
		}
		try
		{
			if (!visible() || !CoopConfigShowHud())
			{
				HasFrame = false;
				return;
			}
			if (HudClone.Active)
			{
				HasFrame = true;
				return;
			}
			string crestId = p2Crest.GetValue(null) as string;
			Texture2D frame = Frame(crestId);
			HasFrame = frame != null;
			if (frame == null)
			{
				return;
			}
			// Same layout numbers as CoopHud.OnGUI: masks start at x0, top at y0.
			float scale = Mathf.Max(0.5f, Screen.height / 1080f) * HudScale();
			int slots = MaskSlots();
			float mask = 44f * scale, gap = 6f * scale;
			float width = 56f * scale + slots * mask + (slots - 1) * gap;
			float left = Screen.width - 24f * scale - width;
			float x0 = left + 56f * scale;
			float y0 = 24f * scale;
			// The game's frame is about 2.6 masks tall; it sits left of the masks, top-aligned with them.
			float h = mask * 2.9f;
			float w = h * frame.width / frame.height;
			GUI.DrawTexture(new Rect(x0 - w + mask * 0.35f, y0 - mask * 0.55f, w, h), frame);
			if (drawnCrest != crestId)
			{
				drawnCrest = crestId;
				Plugin.Log.LogInfo($"[HUD] P2's HUD frame now drawn for crest '{crestId}' ({frame.width}x{frame.height})");
			}
		}
		catch (Exception e)
		{
			HasFrame = false;
			Plugin.Log.LogWarning("[HUD] frame drawing failed: " + e.Message);
		}
	}

	private static Func<bool> showHud;
	private static Func<float> hudScale;
	private static Func<int> maxHealth;
	private static Func<bool> p2Down;
	private static Func<int> p2Blue;

	private static void Bind()
	{
		if (showHud != null)
		{
			return;
		}
		Type cfg = AccessTools.TypeByName("SilksongCoop.CoopConfig");
		var show = (BepInEx.Configuration.ConfigEntry<bool>)AccessTools.Field(cfg, "ShowP2Hud").GetValue(null);
		var scale = (BepInEx.Configuration.ConfigEntry<float>)AccessTools.Field(cfg, "HudScale").GetValue(null);
		showHud = () => show.Value;
		hudScale = () => scale.Value;
		Type h = AccessTools.TypeByName("SilksongCoop.CoopHealth");
		maxHealth = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(h, "MaxHealth"));
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(h, "P2Down"));
		p2Blue = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(h, "P2Blue"));
	}

	private static bool CoopConfigShowHud()
	{
		Bind();
		return showHud();
	}

	private static float HudScale() => hudScale();

	private static int MaskSlots() => maxHealth() + (p2Down() ? 0 : Mathf.Max(0, p2Blue()));

	private static Texture2D Frame(string crestId)
	{
		if (string.IsNullOrEmpty(crestId))
		{
			return null;
		}
		if (cache.TryGetValue(crestId, out Texture2D tex))
		{
			return tex;
		}
		BindOrbHudFrame hud = UnityEngine.Object.FindObjectOfType<BindOrbHudFrame>(true);
		if (hud == null)
		{
			return null; // HUD not built yet, try again later.
		}
		tex = null;
		try
		{
			string field = FieldFor(crestId);
			object anims = AccessTools.Field(typeof(BindOrbHudFrame), field).GetValue(hud);
			string idle = anims != null ? (string)anims.GetType().GetField("Idle").GetValue(anims) : null;
			var animator = hud.GetComponent<tk2dSpriteAnimator>();
			tk2dSpriteAnimationClip clip = (animator != null && animator.Library != null && !string.IsNullOrEmpty(idle)) ? animator.Library.GetClipByName(idle) : null;
			if (clip != null && clip.frames != null && clip.frames.Length > 0)
			{
				tk2dSpriteAnimationFrame f = clip.frames[0];
				tk2dSpriteDefinition def = f.spriteCollection.spriteDefinitions[f.spriteId];
				tex = HudMaskPatch.CropDef(def);
				Plugin.Log.LogInfo($"[HUD] frame for crest '{crestId}': {field}.Idle = clip '{idle}', sprite '{def.name}'");
			}
			else
			{
				Plugin.Log.LogWarning($"[HUD] no frame clip for crest '{crestId}' ({field}.Idle = '{idle}')");
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning($"[HUD] frame for crest '{crestId}' failed: {e.Message}");
		}
		cache[crestId] = tex;
		return tex;
	}

	// Same choice as BindOrbHudFrame.Refresh, by crest asset name.
	public static string FieldFor(string id)
	{
		(ToolCrest crest, string field)[] map =
		{
			(GlobalSettings.Gameplay.HunterCrest, "defaultFrameAnims"),
			(GlobalSettings.Gameplay.HunterCrest2, "hunterV2FrameAnims"),
			(GlobalSettings.Gameplay.HunterCrest3, "hunterV3FrameAnims"),
			(GlobalSettings.Gameplay.CloaklessCrest, "cloaklessFrameAnims"),
			(GlobalSettings.Gameplay.WarriorCrest, "warriorFrameAnims"),
			(GlobalSettings.Gameplay.ReaperCrest, "reaperFrameAnims"),
			(GlobalSettings.Gameplay.WandererCrest, "wandererFrameAnims"),
			(GlobalSettings.Gameplay.CursedCrest, "cursedV1FrameAnims"),
			(GlobalSettings.Gameplay.WitchCrest, "witchFrameAnims"),
			(GlobalSettings.Gameplay.ToolmasterCrest, "toolmasterFrameAnims"),
			(GlobalSettings.Gameplay.SpellCrest, "spellFrameAnims"),
			(GlobalSettings.Gameplay.SeafarerV1Crest, "seafarerV1FrameAnims"),
			(GlobalSettings.Gameplay.SeafarerV2Crest, "seafarerV2FrameAnims"),
		};
		foreach (var (crest, field) in map)
		{
			if (crest != null && crest.name == id)
			{
				return field;
			}
		}
		return "defaultFrameAnims";
	}
}


// Moves everything the mod draws for P2 (silk bar, tools, editing banner aside) down by HudClone.OffsetY,
// so it stays under the game-drawn masks.
[HarmonyPatch]
internal static class HudShiftPatch
{
	private static Matrix4x4 saved;
	private static bool shifted;

	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopHud"), "OnGUI");

	[HarmonyPriority(Priority.First)]
	private static void Prefix()
	{
		shifted = HudClone.Active && HudClone.OffsetY > 0f;
		if (shifted)
		{
			saved = GUI.matrix;
			GUI.matrix = Matrix4x4.Translate(new Vector3(0f, HudClone.OffsetY, 0f)) * saved;
		}
	}

	[HarmonyPriority(Priority.Last)]
	private static void Postfix()
	{
		if (shifted)
		{
			GUI.matrix = saved;
			shifted = false;
		}
	}
}
