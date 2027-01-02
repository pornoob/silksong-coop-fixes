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
	// P1's masks by index ("Health 1", "Health 2"...), to show P2's masks with P1's live resting look.
	private static readonly List<tk2dBaseSprite> p1Masks = new List<tk2dBaseSprite>();
	private static readonly List<tk2dSprite> maskIdle = new List<tk2dSprite>();
	internal static string DiagCounts() => $"masks {masks.Count}, p1Masks {p1Masks.Count}, maskIdle {maskIdle.Count}";

	private static Func<bool> visible;
	private static Func<int> maxHealth, p2Health, p2Blue;
	private static Func<bool> p2Down, showHud;
	private static Func<float> hudScale;
	// CoopBuild.P2Crest is private: a compiled delegate (PropertyInfo.GetValue every frame went through reflection).
	private static Func<string> p2Crest;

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
		p2Crest = AccessTools.MethodDelegate<Func<string>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopBuild"), "P2Crest"));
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
			maskIdle.Clear();
			maskAnims.Clear();
			frameCrest = null;
		}
		p1Masks.Clear();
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
		// The other masks are clones of a hidden "Health 2+" template (InstantiateOnAwake, made once with a fixed
		// count), so they are found by their health_display FSM and ordered by its "Health Number".
		if (p1Mask.transform.parent != null)
		{
			var found = new List<(int n, tk2dBaseSprite tk)>();
			foreach (Transform t in p1Mask.transform.parent)
			{
				var tk = t.GetComponent<tk2dBaseSprite>();
				if (tk == null || !t.gameObject.activeSelf) continue;
				var fsm = FSMUtility.LocateFSM(t.gameObject, "health_display");
				var num = fsm != null ? fsm.FsmVariables.FindFsmInt("Health Number") : null;
				if (num != null) found.Add((num.Value, tk));
			}
			foreach (var f in found.OrderBy(f => f.n)) p1Masks.Add(f.tk);
		}
		Plugin.Log.LogInfo($"[HUD clone] P1's masks found: {p1Masks.Count}");
		DumpHud(p1Mask.transform);
		Plugin.Log.LogInfo($"[HUD clone] templates: mask '{p1Mask.name}' sprite {fullMaskId} layer {p1Mask.gameObject.layer}, frame '{p1Frame.name}'");
		return true;
	}

	private static bool Update()
	{
		bool diag = AllocDiag.On;
		AllocDiag.Mark am = diag ? AllocDiag.Begin() : default;
		bool show = visible() && showHud() && FindTemplates() && p1Mask.gameObject.activeInHierarchy;
		if (diag) AllocDiag.End("HudClone: templates", am);
		if (!show)
		{
			if (root != null)
			{
				root.SetActive(false);
			}
			StopMaskAnims();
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

		if (diag) am = AllocDiag.Begin();
		while (masks.Count < slots)
		{
			masks.Add(NewSprite("P2 Mask " + (masks.Count + 1), p1Mask, p1Mask.Collection, fullMaskId));
		}
		AnimateMasks(health, max);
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
			if (!isBlue && MaskAnimating(i))
			{
				s.color = Color.white;
				MirrorIdle(i, s, null);
				continue;
			}
			bool full = isBlue || i < health;
			tk2dBaseSprite look = isBlue ? null : P1MaskLook(full);
			if (!full && look == null && restEmpty.Coll == null) EmptyFromClip();
			MaskLook cached = full ? restFull : restEmpty;
			if (look != null)
			{
				Mirror(s, look);
				s.color = Color.white;
				MirrorIdle(i, s, look);
			}
			else if (!isBlue && cached.Coll != null)
			{
				// P1 shows no such mask at rest right now: its last resting look.
				// The face of a full mask is drawn by its "Idle" layer: the remembered one, as a still image.
				bool idleOk = cached.HasIdle && cached.IdleColl != null;
				if (s.Collection != cached.Coll || s.spriteId != cached.Id) s.SetSprite(cached.Coll, cached.Id);
				var r = s.GetComponent<Renderer>();
				bool baseOn = !idleOk || cached.BaseOn;
				if (r != null && r.enabled != baseOn) r.enabled = baseOn;
				s.color = Color.white;
				ApplyIdle(i, s, in cached, idleOk);
				if (full && !loggedRemembered)
				{
					loggedRemembered = true;
					Plugin.Log.LogInfo($"[HUD clone] P2's full masks use P1's remembered look (P1 has none now): base '{SpriteName(cached.Coll, cached.Id)}', idle '{(idleOk ? SpriteName(cached.IdleColl, cached.IdleId) : "none")}'");
				}
			}
			else
			{
				if (s.Collection != p1Mask.Collection || s.spriteId != fullMaskId) s.SetSprite(p1Mask.Collection, fullMaskId);
				var r = s.GetComponent<Renderer>();
				if (r != null && !r.enabled) r.enabled = true;
				s.color = isBlue ? new Color(0.45f, 0.75f, 1f, 1f) : full ? Color.white : new Color(0.35f, 0.35f, 0.35f, 0.55f);
				MirrorIdle(i, s, null);
			}
		}

		if (diag)
		{
			AllocDiag.End("HudClone: masks", am);
			am = AllocDiag.Begin();
		}

		// Frame: P2's crest idle frame, placed like P1's frame relative to P1's first mask.
		string crestId = p2Crest();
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
		if (diag)
		{
			AllocDiag.End("HudClone: frame", am);
			am = AllocDiag.Begin();
		}
		// Spool (with its own copy of the frame) and tools, shifted like the masks.
		HudSpool.Tick(firstMask - p1Mask.transform.position, crestId, p1Frame);
		if (diag) AllocDiag.End("HudSpool", am);
		frame.gameObject.SetActive(!HudSpool.Active);
		return true;
	}

	// P2's masks break and refill with the game's clips (FSM 'health_display' on each of P1's masks: 'Health Break' when
	// lost, 'Health Refill' when healed). At rest they show P1's look again.
	private static readonly List<(tk2dSpriteAnimator anim, float until)> maskAnims = new List<(tk2dSpriteAnimator anim, float until)>();
	private static int animHealth = -1, animMax = -1;

	private static void StopMaskAnims()
	{
		animHealth = -1; // what changes while hidden isn't animated
		for (int i = 0; i < maskAnims.Count; i++)
		{
			if (maskAnims[i].until <= 0f) continue;
			if (maskAnims[i].anim != null) maskAnims[i].anim.Stop();
			maskAnims[i] = (maskAnims[i].anim, 0f);
		}
	}

	private static void AnimateMasks(int health, int max)
	{
		int from = animHealth;
		bool known = from >= 0 && animMax == max;
		animHealth = health;
		animMax = max;
		if (!known || from == health) return;
		tk2dSpriteAnimationClip clip = MaskClip(health < from ? "Health Break" : "Health Refill");
		if (clip == null) return;
		for (int i = Mathf.Min(from, health); i < Mathf.Max(from, health) && i < masks.Count; i++)
		{
			while (maskAnims.Count <= i) maskAnims.Add((null, 0f));
			tk2dSpriteAnimator a = maskAnims[i].anim;
			if (a == null)
			{
				a = masks[i].GetComponent<tk2dSpriteAnimator>() ?? masks[i].gameObject.AddComponent<tk2dSpriteAnimator>();
				a.Library = p1Mask.GetComponent<tk2dSpriteAnimator>().Library;
			}
			masks[i].gameObject.SetActive(true);
			var r = masks[i].GetComponent<Renderer>();
			if (r != null) r.enabled = true;
			a.Stop();
			a.Play(clip);
			maskAnims[i] = (a, Time.unscaledTime + 3f); // never longer than this, whatever the clip does
		}
	}

	private static bool MaskAnimating(int i)
	{
		if (i >= maskAnims.Count || maskAnims[i].until <= 0f) return false;
		tk2dSpriteAnimator a = maskAnims[i].anim;
		if (a != null && a.Playing && Time.unscaledTime < maskAnims[i].until) return true;
		if (a != null) a.Stop();
		maskAnims[i] = (a, 0f);
		return false;
	}

	// The game's own choice of clip (Steel Soul has its own).
	private static tk2dSpriteAnimationClip MaskClip(string name)
	{
		var a = p1Mask.GetComponent<tk2dSpriteAnimator>();
		if (a == null || a.Library == null) return null;
		var proxy = p1Mask.GetComponent<SteelSoulAnimProxy>();
		return proxy != null ? proxy.GetClip(name) : a.Library.GetClipByName(name);
	}

	// P1 hasn't lost a mask yet, so there is no empty one to copy: the last frame of the game's 'Health Empty'.
	private static void EmptyFromClip()
	{
		tk2dSpriteAnimationClip clip = MaskClip("Health Empty");
		if (clip == null || clip.frames == null || clip.frames.Length == 0) return;
		var f = clip.frames[clip.frames.Length - 1];
		if (f.spriteCollection != null) restEmpty = new MaskLook { Coll = f.spriteCollection, Id = f.spriteId, BaseOn = true };
	}

	private struct MaskLook
	{
		public tk2dSpriteCollectionData Coll;
		public int Id;
		public bool BaseOn; // the base sprite's renderer (the mask may be drawn by its Idle layer alone)
		public bool HasIdle; // an active "Idle" layer, at rest:
		public tk2dSpriteCollectionData IdleColl;
		public int IdleId;
		public Vector3 IdlePos, IdleScale;
		public Quaternion IdleRot;
		public Color IdleColor;
		public bool IdleOn;
		public int IdleSortLayer, IdleSortOrder;
	}

	private static MaskLook restFull, restEmpty;
	private static bool loggedRemembered;
	private static int lastP1Health = -1, prevP1Health = -1;
	private static float p1HealthChanged;

	// A P1 mask showing the wanted state at rest, also remembered for when P1 has none: full = P1's first mask, empty
	// = P1's last empty mask (not the one that just broke: it is playing its break animation). Null if none now.
	private static tk2dBaseSprite P1MaskLook(bool full)
	{
		var pd = PlayerData.instance;
		if (pd == null || p1Masks.Count == 0) return null;
		int p1Health = pd.health;
		if (p1Health != lastP1Health)
		{
			prevP1Health = lastP1Health;
			lastP1Health = p1Health;
			p1HealthChanged = Time.unscaledTime;
		}
		bool settling = Time.unscaledTime - p1HealthChanged < 1f;
		tk2dBaseSprite m = null;
		if (full)
		{
			if (p1Health >= 1 && p1Masks[0] != null && p1Masks[0].gameObject.activeInHierarchy) m = p1Masks[0];
		}
		else
		{
			for (int k = Mathf.Min(p1Masks.Count, pd.maxHealth) - 1; k >= Mathf.Max(0, p1Health); k--)
			{
				if (settling && k >= p1Health && k < prevP1Health) continue; // breaking right now
				var c = p1Masks[k];
				if (c != null && c.gameObject.activeInHierarchy) { m = c; break; }
			}
		}
		if (m == null || !Visible(m)) return null;
		if (!settling)
		{
			var look = new MaskLook { Coll = m.Collection, Id = m.spriteId };
			var r = m.GetComponent<Renderer>();
			look.BaseOn = r == null || r.enabled;
			Transform idleT = m.transform.Find("Idle");
			var idle = idleT != null && idleT.gameObject.activeSelf ? idleT.GetComponent<tk2dBaseSprite>() : null;
			if (idle != null && idle.Collection != null)
			{
				var ir = idle.GetComponent<Renderer>();
				look.HasIdle = true;
				look.IdleColl = idle.Collection;
				look.IdleId = idle.spriteId;
				look.IdlePos = idleT.localPosition;
				look.IdleScale = idleT.localScale;
				look.IdleRot = idleT.localRotation;
				look.IdleColor = idle.color;
				look.IdleOn = ir == null || ir.enabled;
				look.IdleSortLayer = ir != null ? ir.sortingLayerID : 0;
				look.IdleSortOrder = ir != null ? ir.sortingOrder : 0;
			}
			if (full) restFull = look; else restEmpty = look;
		}
		return m;
	}

	// Drawn by its own renderer or by its "Idle" layer; other layers (hive, frost...) aren't mirrored.
	private static bool Visible(tk2dBaseSprite m)
	{
		var r = m.GetComponent<Renderer>();
		if (r != null && r.enabled) return true;
		Transform idle = m.transform.Find("Idle");
		var ir = idle != null && idle.gameObject.activeSelf ? idle.GetComponent<Renderer>() : null;
		return ir != null && ir.enabled;
	}

	private static void Mirror(tk2dBaseSprite dst, tk2dBaseSprite src)
	{
		if (dst.Collection != src.Collection || dst.spriteId != src.spriteId)
		{
			dst.SetSprite(src.Collection, src.spriteId);
		}
		var sr = src.GetComponent<Renderer>();
		var dr = dst.GetComponent<Renderer>();
		if (sr != null && dr != null && dr.enabled != sr.enabled) dr.enabled = sr.enabled;
	}

	// The mask's "Idle" child (its own animated layer in P1's HUD), mirrored onto P2's mask i.
	private static void MirrorIdle(int i, tk2dSprite s, tk2dBaseSprite look)
	{
		Transform srcT = look != null ? look.transform.Find("Idle") : null;
		var src = srcT != null ? srcT.GetComponent<tk2dBaseSprite>() : null;
		while (maskIdle.Count <= i) maskIdle.Add(null);
		tk2dSprite d = maskIdle[i];
		if (src == null || !srcT.gameObject.activeSelf)
		{
			if (d != null && d.gameObject.activeSelf) d.gameObject.SetActive(false);
			return;
		}
		if (d == null)
		{
			d = NewSprite("Idle", src, src.Collection, src.spriteId);
			d.transform.SetParent(s.transform, false);
			maskIdle[i] = d;
		}
		if (!d.gameObject.activeSelf) d.gameObject.SetActive(true);
		d.transform.localPosition = srcT.localPosition;
		d.transform.localScale = srcT.localScale;
		d.transform.localRotation = srcT.localRotation;
		Mirror(d, src);
		d.color = src.color;
	}

	// P1's remembered "Idle" layer (still, no animation) on P2's mask i; hidden if there was none.
	private static void ApplyIdle(int i, tk2dSprite s, in MaskLook look, bool idleOk)
	{
		while (maskIdle.Count <= i) maskIdle.Add(null);
		tk2dSprite d = maskIdle[i];
		if (!idleOk)
		{
			if (d != null && d.gameObject.activeSelf) d.gameObject.SetActive(false);
			return;
		}
		if (d == null)
		{
			// P2's own mask as template (its layer); the sorting is P1's Idle layer's.
			d = NewSprite("Idle", s, look.IdleColl, look.IdleId);
			d.transform.SetParent(s.transform, false);
			var nr = d.GetComponent<Renderer>();
			if (nr != null)
			{
				nr.sortingLayerID = look.IdleSortLayer;
				nr.sortingOrder = look.IdleSortOrder;
			}
			maskIdle[i] = d;
		}
		if (!d.gameObject.activeSelf) d.gameObject.SetActive(true);
		d.transform.localPosition = look.IdlePos;
		d.transform.localScale = look.IdleScale;
		d.transform.localRotation = look.IdleRot;
		if (d.Collection != look.IdleColl || d.spriteId != look.IdleId) d.SetSprite(look.IdleColl, look.IdleId);
		var dr = d.GetComponent<Renderer>();
		if (dr != null && dr.enabled != look.IdleOn) dr.enabled = look.IdleOn;
		d.color = look.IdleColor;
	}

	private static string SpriteName(tk2dSpriteCollectionData col, int id)
	{
		var defs = col != null ? col.spriteDefinitions : null;
		return defs != null && id >= 0 && id < defs.Length && defs[id] != null ? defs[id].name : "?";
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
