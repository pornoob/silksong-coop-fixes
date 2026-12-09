// HUD de P2 dibujado por el propio juego: piezas tk2d como las del HUD de P1 (el marco del emblema de P2 y
// las máscaras), en la cámara del HUD, al mismo tamaño y estilo. Se colocan donde el mod pone las máscaras de
// P2 (arriba a la derecha), con el marco en la misma posición relativa que el de P1 respecto de su primera
// máscara. Mientras esto funciona, las máscaras y el marco dibujados por el mod (IMGUI) se ocultan.
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class HudClone
{
	public static bool Active { get; private set; }

	// Pixels the whole P2 HUD moves down so its masks sit at the height of P1's masks.
	public static float OffsetY { get; private set; }

	private static bool failed;
	private static GameObject root;
	private static tk2dSprite frame;
	private static readonly List<tk2dSprite> masks = new List<tk2dSprite>();
	private static string frameCrest;
	private static float nextLookup;

	// P1's HUD pieces used as templates.
	private static tk2dBaseSprite p1Mask;
	private static BindOrbHudFrame p1Frame;
	private static tk2dBaseSprite p1FrameSprite;
	private static int fullMaskId = -1;

	private static Func<bool> visible;
	private static Func<int> maxHealth, p2Health, p2Blue;
	private static Func<bool> p2Down, showHud;
	private static Func<float> hudScale;
	private static System.Reflection.PropertyInfo p2Crest;

	private static void Bind()
	{
		Type hud = AccessTools.TypeByName("SilksongCoop.CoopHud");
		visible = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(hud, "Visible"));
		Type h = AccessTools.TypeByName("SilksongCoop.CoopHealth");
		maxHealth = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(h, "MaxHealth"));
		p2Health = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(h, "P2Health"));
		p2Blue = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(h, "P2Blue"));
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(h, "P2Down"));
		Type cfg = AccessTools.TypeByName("SilksongCoop.CoopConfig");
		var show = (BepInEx.Configuration.ConfigEntry<bool>)AccessTools.Field(cfg, "ShowP2Hud").GetValue(null);
		var scale = (BepInEx.Configuration.ConfigEntry<float>)AccessTools.Field(cfg, "HudScale").GetValue(null);
		showHud = () => show.Value;
		hudScale = () => scale.Value;
		p2Crest = AccessTools.Property(AccessTools.TypeByName("SilksongCoop.CoopBuild"), "P2Crest");
	}

	public static void LateTick()
	{
		if (failed)
		{
			Active = false;
			return;
		}
		try
		{
			if (visible == null)
			{
				Bind();
			}
			Active = Update();
		}
		catch (Exception e)
		{
			failed = true;
			Active = false;
			if (root != null)
			{
				UnityEngine.Object.Destroy(root);
			}
			Plugin.Log.LogWarning("[HUD clone] failed, P2 keeps the mod's HUD: " + e);
		}
	}

	private static bool FindTemplates()
	{
		if (p1Mask != null && p1Frame != null && p1FrameSprite != null)
		{
			return true;
		}
		if (root != null)
		{
			// P1's HUD was rebuilt: our copies point at dead pieces.
			UnityEngine.Object.Destroy(root);
			root = null;
			frame = null;
			masks.Clear();
			frameCrest = null;
		}
		if (Time.unscaledTime < nextLookup)
		{
			return false;
		}
		nextLookup = Time.unscaledTime + 1f;
		GameCameras gc = GameCameras.instance;
		if (gc == null || gc.hudCamera == null)
		{
			return false;
		}
		Transform hud = gc.hudCamera.transform;
		p1Mask = hud.GetComponentsInChildren<tk2dBaseSprite>(true).FirstOrDefault(s => s.name == "Health 1");
		p1Frame = hud.GetComponentInChildren<BindOrbHudFrame>(true);
		p1FrameSprite = p1Frame != null ? p1Frame.GetComponent<tk2dBaseSprite>() : null;
		if (p1Mask == null || p1FrameSprite == null)
		{
			return false;
		}
		fullMaskId = p1Mask.Collection.GetSpriteIdByName("add_health_appear0013", -1);
		if (fullMaskId < 0)
		{
			fullMaskId = p1Mask.spriteId;
		}
		DumpHud(p1Mask.transform);
		Plugin.Log.LogInfo($"[HUD clone] templates: mask '{p1Mask.name}' sprite {fullMaskId} layer {p1Mask.gameObject.layer}, frame '{p1Frame.name}'");
		return true;
	}

	private static bool Update()
	{
		bool show = visible() && showHud() && FindTemplates() && p1Mask.gameObject.activeInHierarchy;
		if (!show)
		{
			if (root != null)
			{
				root.SetActive(false);
			}
			HudSpool.Hide();
			return false;
		}
		Camera cam = GameCameras.instance.hudCamera;
		if (root == null)
		{
			root = new GameObject("SilksongCoopFixes P2 HUD");
			UnityEngine.Object.DontDestroyOnLoad(root);
			root.layer = p1Mask.gameObject.layer;
		}
		root.SetActive(true);

		// Same numbers as CoopHud.OnGUI: P2's masks start at x0 (screen pixels, from the left), y0 from the top.
		int max = maxHealth();
		bool down = p2Down();
		int health = down ? 0 : Mathf.Clamp(p2Health(), 0, max);
		int blue = down ? 0 : Mathf.Max(0, p2Blue());
		int slots = max + blue;
		float scale = Mathf.Max(0.5f, Screen.height / 1080f) * hudScale();
		float m = 44f * scale, gap = 6f * scale;
		float width = 56f * scale + slots * m + (slots - 1) * gap;
		float x0 = Screen.width - 24f * scale - width + 56f * scale;
		float y0 = 24f * scale;
		float depth = p1Mask.transform.position.z - cam.transform.position.z;
		float p1MaskY = Screen.height - cam.WorldToScreenPoint(p1Mask.transform.position).y;
		OffsetY = Mathf.Max(0f, p1MaskY - (y0 + m / 2f));
		y0 += OffsetY;

		while (masks.Count < slots)
		{
			masks.Add(NewSprite("P2 Mask " + (masks.Count + 1), p1Mask, p1Mask.Collection, fullMaskId));
		}
		for (int i = 0; i < masks.Count; i++)
		{
			tk2dSprite s = masks[i];
			bool on = i < slots;
			s.gameObject.SetActive(on);
			if (!on)
			{
				continue;
			}
			Vector3 c = ScreenToWorld(cam, x0 + i * (m + gap) + m / 2f, y0 + m / 2f, depth);
			s.transform.position = c;
			s.transform.localScale = p1Mask.transform.lossyScale;
			bool isBlue = i >= max;
			bool full = isBlue || i < health;
			s.color = isBlue ? new Color(0.45f, 0.75f, 1f, 1f) : full ? Color.white : new Color(0.35f, 0.35f, 0.35f, 0.55f);
		}

		// Frame: P2's crest idle frame, placed like P1's frame relative to P1's first mask.
		string crestId = p2Crest.GetValue(null) as string;
		if (frame == null)
		{
			frame = NewSprite("P2 Frame", p1FrameSprite, p1FrameSprite.Collection, p1FrameSprite.spriteId);
		}
		if (crestId != frameCrest)
		{
			frameCrest = crestId;
			if (IdleFrame(crestId, out tk2dSpriteCollectionData col, out int id))
			{
				frame.SetSprite(col, id);
				Plugin.Log.LogInfo($"[HUD clone] P2 frame set for crest '{crestId}' (sprite '{col.spriteDefinitions[id].name}')");
			}
		}
		Vector3 offset = p1FrameSprite.transform.position - p1Mask.transform.position;
		Vector3 firstMask = ScreenToWorld(cam, x0 + m / 2f, y0 + m / 2f, depth);
		frame.transform.position = firstMask + offset;
		frame.transform.localScale = p1FrameSprite.transform.lossyScale;
		// Spool (with its own copy of the frame) and tools, shifted like the masks.
		HudSpool.Tick(firstMask - p1Mask.transform.position, crestId, p1Frame);
		frame.gameObject.SetActive(!HudSpool.Active);
		return true;
	}

	// One-time dump of P1's HUD (Hud Canvas) for building the spool and tools: names, components, sprites,
	// positions on screen.
	private static void DumpHud(Transform anyHudChild)
	{
		Transform canvas = anyHudChild;
		while (canvas != null && canvas.name != "Hud Canvas")
		{
			canvas = canvas.parent;
		}
		if (canvas == null)
		{
			return;
		}
		Camera cam = GameCameras.instance.hudCamera;
		var sb = new System.Text.StringBuilder("[HUD dump] P1's Hud Canvas:");
		Dump(sb, canvas, 0, cam);
		Plugin.Log.LogInfo(sb.ToString());
	}

	private static void Dump(System.Text.StringBuilder sb, Transform t, int depth, Camera cam)
	{
		if (depth > 7 || t.name.StartsWith("Health 2+"))
		{
			return;
		}
		Vector3 sp = cam.WorldToScreenPoint(t.position);
		sb.Append('\n').Append(' ', depth * 2).Append(t.name).Append(t.gameObject.activeSelf ? "" : " (off)")
			.Append($" scr=({sp.x:F0},{Screen.height - sp.y:F0}) ls={t.lossyScale.x:F2}")
			.Append(" [").Append(string.Join(",", t.GetComponents<Component>().Where(c => c != null && !(c is Transform)).Select(c => c.GetType().Name))).Append(']');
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
		foreach (Transform c in t)
		{
			Dump(sb, c, depth + 1, cam);
		}
	}

	private static Vector3 ScreenToWorld(Camera cam, float guiX, float guiY, float depth)
	{
		return cam.ScreenToWorldPoint(new Vector3(guiX, Screen.height - guiY, depth));
	}

	private static tk2dSprite NewSprite(string name, tk2dBaseSprite template, tk2dSpriteCollectionData col, int id)
	{
		var go = new GameObject(name);
		go.layer = template.gameObject.layer;
		go.transform.SetParent(root.transform, false);
		tk2dSprite s = tk2dSprite.AddComponent(go, col, id);
		var src = template.GetComponent<Renderer>();
		var dst = go.GetComponent<Renderer>();
		if (src != null && dst != null)
		{
			dst.sortingLayerID = src.sortingLayerID;
			dst.sortingOrder = src.sortingOrder;
		}
		return s;
	}

	public static bool IdleFrameFor(string crestId, out tk2dSpriteCollectionData col, out int id) => IdleFrame(crestId, out col, out id);

	private static bool IdleFrame(string crestId, out tk2dSpriteCollectionData col, out int id)
	{
		col = null;
		id = -1;
		if (string.IsNullOrEmpty(crestId) || p1Frame == null)
		{
			return false;
		}
		object anims = AccessTools.Field(typeof(BindOrbHudFrame), HudFramePatch.FieldFor(crestId)).GetValue(p1Frame);
		string idle = anims != null ? (string)anims.GetType().GetField("Idle").GetValue(anims) : null;
		var animator = p1Frame.GetComponent<tk2dSpriteAnimator>();
		tk2dSpriteAnimationClip clip = (animator != null && animator.Library != null && !string.IsNullOrEmpty(idle)) ? animator.Library.GetClipByName(idle) : null;
		if (clip == null || clip.frames == null || clip.frames.Length == 0)
		{
			return false;
		}
		col = clip.frames[0].spriteCollection;
		id = clip.frames[0].spriteId;
		return true;
	}
}
