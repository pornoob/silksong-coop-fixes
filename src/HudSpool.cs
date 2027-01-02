// Carrete de seda y herramientas de P2 con las piezas del HUD de P1.
//
// Se copian los objetos "Spool" (carrete + marco Bind Orb) y "Tool Icons" de P1 bajo un padre inactivo, así no
// corre su Awake, y se les quitan todos los componentes que no dibujan (FSM, animadores, EventRegister...).
// Quedan sprites estáticos. Luego se ajustan a P2: el largo del carrete según su seda máxima, un hilo por cada
// unidad de seda de P2, el marco de su emblema y los íconos de sus herramientas. Todo se desplaza para quedar
// junto a las máscaras de P2 (el mismo desfase que hay entre P1 y sus máscaras).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class HudSpool
{
	public static bool Active { get; private set; }
	internal static BepInEx.Configuration.ConfigEntry<bool> OrbFollowsP2;

	private static int failures;
	private static float retryAt;
	private static GameObject holder; // inactive, for cloning
	private static GameObject root;
	private static Transform spool, tools;
	private static Transform p1Spool, p1Tools;
	private static PositionRelativeTo p1ToolsPlace;
	private static SilkSpool p1SilkSpool;
	private static Transform chunkParent, capR, capRAnchored, seg1, frame;
	private static GameObject chunkTemplate;
	private static readonly List<GameObject> chunks = new List<GameObject>();
	private static readonly List<SpriteRenderer> toolIcons = new List<SpriteRenderer>();
	private static readonly List<GameObject> toolSlots = new List<GameObject>();
	private static int lastMax = -1;
	// P1 piece -> its copy, synced every frame (visibility, transform, colour, sprite) except P2's own parts.
	private static readonly List<(Transform orig, Transform copy)> pairs = new List<(Transform, Transform)>();
	private static readonly HashSet<Transform> ownPosition = new HashSet<Transform>();
	private static readonly HashSet<Transform> ownSprite = new HashSet<Transform>();
	internal static string DiagCounts() => $"chunks {chunks.Count}, toolIcons {toolIcons.Count}, toolSlots {toolSlots.Count}, pairs {pairs.Count}, ownPosition {ownPosition.Count}, ownSprite {ownSprite.Count}, ownAll {ownAll.Count}, chunkGlow {chunkGlow.Count}, chunkOn {chunkOn.Count}, rings {rings.Count}, ringsBg {ringsBg.Count}, toolBySprite {toolBySprite.Count}";
	private static string lastCrest;

	// The bind orb ("Bind Orb/Orb" and its glow) shows whether there is silk to bind. Mirroring P1's emptied P2's
	// orb whenever P1 spent silk. Snapshots of P1's orb pieces when settled ready / not ready; P2's copy shows the
	// one matching P2's silk when it differs from P1's state (live mirror when they match, to keep the animation).
	private sealed class Look
	{
		public bool Active, SrOn, MrOn;
		public Vector3 Pos, Scale;
		public Sprite Sprite; // null when loaded from disk: the copy keeps its own sprite
		public Color SrColor, TkColor;
		public tk2dSpriteCollectionData Coll; // null when loaded from disk: the copy's own collection
		public int Id = -1;
		public string CollName, SprName; // resolved by name when loaded from disk (ids can change with a game update)
		public tk2dSpriteCollectionData CollNameOf; // the collection CollName was read from (Object.name allocates)
	}
	// Keyed by the piece's path under "Bind Orb" ("Orb", "Burst Anim"...): survives HUD rebuilds, and is saved to
	// disk so P2's orb is right from the start of a session, before P1 has been in that state (test of 01:40:
	// P1 never reached the bind cost while P2 filled up, so there was no "ready" look and P2 mirrored P1's dark orb).
	private static readonly Dictionary<string, Look>[] orbLook = { new Dictionary<string, Look>(), new Dictionary<string, Look>() };
	private static readonly bool[] orbSaved = new bool[2];
	private static bool orbLoaded;
	private static Transform p1Orb;
	private static bool p1Ready, haveP1Ready;
	private static float p1ReadySince;

	private static string OrbFile => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "SilksongCoopFixes.bindorb.txt");

	private static bool UnderOrb(Transform t)
	{
		if (p1Orb == null || t == null) return false;
		if (t == p1Orb || t.IsChildOf(p1Orb)) return true;
		// The ready burst/flash siblings: P2 must not flash when only P1 reaches the bind cost.
		return t.parent == p1Orb.parent && (t.name == "Burst Anim" || t.name == "White Flash");
	}

	private static string OrbPath(Transform t)
	{
		Transform top = p1Orb != null ? p1Orb.parent : null;
		string path = t.name;
		for (Transform x = t.parent; x != null && x != top; x = x.parent)
		{
			path = x.name + "/" + path;
		}
		return path;
	}

	// Captured every frame while P1's orb is settled: the Look already in the dictionary is overwritten in place (a new
	// one per piece per frame was garbage), with the same result as a fresh one.
	private static void Capture(Dictionary<string, Look> dict, string path, Transform o)
	{
		if (!dict.TryGetValue(path, out Look l))
		{
			l = new Look();
			dict[path] = l;
		}
		tk2dSpriteCollectionData nameOf = l.CollNameOf;
		string collName = l.CollName;
		l.Active = o.gameObject.activeSelf; l.Pos = o.localPosition; l.Scale = o.localScale;
		l.SrOn = false; l.Sprite = null; l.SrColor = default;
		l.MrOn = false;
		l.TkColor = default; l.Coll = null; l.Id = -1; l.CollName = null; l.SprName = null; l.CollNameOf = null;
		var sr = o.GetComponent<SpriteRenderer>();
		if (sr != null) { l.SrOn = sr.enabled; l.Sprite = sr.sprite; l.SrColor = sr.color; }
		var tk = o.GetComponent<tk2dBaseSprite>();
		if (tk != null)
		{
			l.Coll = tk.Collection; l.Id = tk.spriteId; l.TkColor = tk.color;
			if (l.Coll == null) l.Id = -1; // a tk2d piece without a collection: nothing to restore (avoids a resolve/clear loop)
			if (l.Coll == null) l.CollName = "";
			else if (collName != null && ReferenceEquals(nameOf, l.Coll)) { l.CollName = collName; l.CollNameOf = nameOf; }
			else { l.CollName = l.Coll.name; l.CollNameOf = l.Coll; }
			l.SprName = tk.CurrentSprite != null ? tk.CurrentSprite.name : "";
		}
		var mr = o.GetComponent<MeshRenderer>();
		if (mr != null) { l.MrOn = mr.enabled; }
	}

	// Per P1 piece, what its name and place say (Object.name allocates a new string on every read, and Sync asked for
	// every piece and all its parents every frame): computed once per piece. Cleared with the copy (Reset).
	private const byte NotMaggots = 0, InMaggots = 1, IsMaggots = 2;
	private static readonly Dictionary<Transform, byte> maggotKind = new Dictionary<Transform, byte>();

	private static byte MaggotKind(Transform o)
	{
		if (!maggotKind.TryGetValue(o, out byte k))
		{
			k = o.parent != null && UnderMaggots(o.parent) ? InMaggots : o.name == "Maggots" ? IsMaggots : NotMaggots;
			maggotKind[o] = k;
		}
		return k;
	}

	// UnderOrb + OrbPath, once per piece while p1Orb stays the same: the path, or null if not part of the orb.
	private static readonly Dictionary<Transform, string> orbPathOf = new Dictionary<Transform, string>();
	private static Transform orbPathsFor;

	private static string OrbPiece(Transform o)
	{
		if (p1Orb == null || o == null)
		{
			return null;
		}
		if (!ReferenceEquals(orbPathsFor, p1Orb))
		{
			orbPathOf.Clear();
			orbPathsFor = p1Orb;
		}
		if (!orbPathOf.TryGetValue(o, out string path))
		{
			path = UnderOrb(o) ? OrbPath(o) : null;
			orbPathOf[o] = path;
		}
		return path;
	}

	// false: a look loaded from disk whose sprite can't be resolved any more.
	private static bool Apply(Transform c, Look l)
	{
		if (c.gameObject.activeSelf != l.Active) c.gameObject.SetActive(l.Active);
		if (!ownPosition.Contains(c)) { c.localPosition = l.Pos; c.localScale = l.Scale; }
		var sr = c.GetComponent<SpriteRenderer>();
		if (sr != null) { sr.enabled = l.SrOn; if (l.Sprite != null) sr.sprite = l.Sprite; sr.color = l.SrColor; }
		var tk = c.GetComponent<tk2dBaseSprite>();
		if (tk != null && l.Id >= 0)
		{
			if (l.Coll == null) // loaded from disk: resolve once, by name
			{
				var coll = tk.Collection;
				if (coll == null || (!string.IsNullOrEmpty(l.CollName) && coll.name != l.CollName))
				{
					coll = CollectionNamed(l.CollName);
				}
				int id = coll != null && !string.IsNullOrEmpty(l.SprName) ? coll.GetSpriteIdByName(l.SprName, -1) : -1;
				if (id < 0)
				{
					return false;
				}
				l.Coll = coll;
				l.Id = id;
			}
			if (tk.Collection != l.Coll || tk.spriteId != l.Id) tk.SetSprite(l.Coll, l.Id);
			if (tk.color != l.TkColor) tk.color = l.TkColor;
		}
		var mr = c.GetComponent<MeshRenderer>();
		if (mr != null) { mr.enabled = l.MrOn; }
		return true;
	}

	// Its own method: the lambda capturing the name, inline in Apply, made Apply allocate its closure on every call
	// (every orb piece, every frame).
	private static tk2dSpriteCollectionData CollectionNamed(string name)
	{
		return Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>().FirstOrDefault(d => d.name == name);
	}

	private static string F(float v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
	private static float P(string v) => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
	private static string V(Vector3 v) => F(v.x) + "," + F(v.y) + "," + F(v.z);
	private static string C(Color c) => F(c.r) + "," + F(c.g) + "," + F(c.b) + "," + F(c.a);
	private static Vector3 PV(string v) { var a = v.Split(','); return new Vector3(P(a[0]), P(a[1]), P(a[2])); }
	private static Color PC(string v) { var a = v.Split(','); return new Color(P(a[0]), P(a[1]), P(a[2]), P(a[3])); }

	private static void SaveOrb()
	{
		try
		{
			var lines = new List<string>();
			for (int st = 0; st < 2; st++)
			{
				foreach (var kv in orbLook[st])
				{
					Look l = kv.Value;
					lines.Add(string.Join("\t", st.ToString(), kv.Key, l.Active ? "1" : "0", l.SrOn ? "1" : "0", l.MrOn ? "1" : "0",
						l.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), C(l.TkColor), C(l.SrColor), V(l.Pos), V(l.Scale), l.CollName ?? "", l.SprName ?? ""));
				}
			}
			System.IO.File.WriteAllLines(OrbFile, lines);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[HUD spool] could not save the bind orb looks: " + e.Message);
		}
	}

	private static void LoadOrb()
	{
		orbLoaded = true;
		try
		{
			if (!System.IO.File.Exists(OrbFile))
			{
				return;
			}
			int n = 0;
			foreach (string line in System.IO.File.ReadAllLines(OrbFile))
			{
				var f = line.Split('\t');
				if (f.Length != 12)
				{
					continue;
				}
				int st = int.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture);
				if (st < 0 || st > 1 || orbLook[st].ContainsKey(f[1]))
				{
					continue;
				}
				orbLook[st][f[1]] = new Look
				{
					Active = f[2] == "1", SrOn = f[3] == "1", MrOn = f[4] == "1",
					Id = int.Parse(f[5], System.Globalization.CultureInfo.InvariantCulture),
					TkColor = PC(f[6]), SrColor = PC(f[7]), Pos = PV(f[8]), Scale = PV(f[9]), CollName = f[10], SprName = f[11],
				};
				n++;
			}
			Plugin.Log.LogInfo($"[HUD spool] bind orb looks loaded from disk: {n} piece(s) (ready {orbLook[1].Count}, not ready {orbLook[0].Count})");
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[HUD spool] could not load the bind orb looks: " + e.Message);
		}
	}

	private static bool loggedOrb;

	// Returns which snapshot P2's orb must use, or -1 for the live mirror.
	private static int OrbMode()
	{
		if (OrbFollowsP2 != null && !OrbFollowsP2.Value)
		{
			return -1; // option off: P2's bind orb mirrors P1's live (behaviour before 0.2.0)
		}
		var pd = PlayerData.instance;
		if (p1Orb == null && p1Spool != null)
		{
			p1Orb = p1Spool.Find("Bind Orb/Orb");
		}
		if (pd == null || p1Orb == null || p2Silk == null)
		{
			return -1;
		}
		if (!orbLoaded)
		{
			LoadOrb();
		}
		float cost = SilkSpool.BindCost;
		bool ready = pd.silk >= cost;
		if (!haveP1Ready || ready != p1Ready)
		{
			haveP1Ready = true;
			p1Ready = ready;
			p1ReadySince = Time.unscaledTime;
		}
		bool settled = Time.unscaledTime - p1ReadySince >= 1.5f && p1Orb.gameObject.activeInHierarchy;
		if (settled)
		{
			int st = ready ? 1 : 0;
			var dict = orbLook[st];
			foreach (var (o, _) in pairs)
			{
				string path = o != null ? OrbPiece(o) : null;
				if (path != null) Capture(dict, path, o);
			}
			if (!orbSaved[st] && dict.Count > 0)
			{
				orbSaved[st] = true;
				SaveOrb();
				Plugin.Log.LogInfo($"[HUD spool] bind orb '{(ready ? "ready" : "not ready")}' look captured from P1 and saved ({dict.Count} piece(s))");
			}
		}
		bool p2Ready = p2Silk() >= cost;
		int want = p2Ready ? 1 : 0;
		if (orbLook[want].Count == 0)
		{
			return -1; // never seen P1 in that state (not even in an earlier session)
		}
		if (!loggedOrb)
		{
			loggedOrb = true;
			Plugin.Log.LogInfo($"[HUD spool] P2's bind orb follows P2's silk ({(p2Ready ? "ready" : "not ready")}, P1 {(ready ? "ready" : "not ready")}; logged once)");
		}
		return want;
	}

	private static Func<int> p2Silk, p2SilkMax;

	// P2's own spool state, read inside the mod's P2 build scope (CoopBuild.PushScope/PopScope) twice a second:
	// the bar is as long as the basic maximum (spool upgrades), and the Spool Extender piece shows only when P2's
	// own maximum includes it. P1's HUD pieces for these (extender, right cap, bind notch) are not mirrored.
	private static MethodInfo pushScope, popScope;
	private static float nextSpoolRead;
	private static int p2Basic = -1, p2Max = -1;
	private static string lastSpoolDiag;
	private static Transform extTool, extSprite, p1ExtTool, p1ExtSprite, p1CapRAnchored, notch;
	private static bool extSpriteSet;
	// Copies that Sync() leaves alone entirely (P2's own state decides them).
	private static readonly HashSet<Transform> ownAll = new HashSet<Transform>();
	private static readonly Dictionary<GameObject, bool> chunkGlow = new Dictionary<GameObject, bool>();
	private const int BindCost = 9; // SilkSpool.BindCost

	private static string SpoolState(PlayerData pd)
	{
		ToolItem ext = GlobalSettings.Gameplay.SpoolExtenderTool;
		string tool = ext == null ? "no extender tool" : $"extender equipped {ext.IsEquipped} (by name, uncached: {ToolItemManager.IsToolEquipped(ext.name)})";
		return $"silkMax {pd.silkMax}, basic {pd.CurrentSilkMaxBasic}, max {pd.CurrentSilkMax}, {tool}, tools state {ToolItemManager.ActiveState}, crest '{pd.CurrentCrestID}'";
	}

	private static void ReadSpoolState()
	{
		if (Time.unscaledTime < nextSpoolRead)
		{
			return;
		}
		nextSpoolRead = Time.unscaledTime + 0.5f;
		PlayerData pd = PlayerData.instance;
		if (pd == null || pushScope == null || popScope == null || (Coop.Bind() && Coop.InP2()))
		{
			return;
		}
		string p1 = SpoolState(pd), p2;
		bool pushed = false;
		try
		{
			pushScope.Invoke(null, null);
			pushed = true;
			p2Basic = pd.CurrentSilkMaxBasic;
			p2Max = pd.CurrentSilkMax;
			p2 = SpoolState(pd);
		}
		finally
		{
			if (pushed) popScope.Invoke(null, null);
		}
		// Diagnostic for P2's maximum flipping between 9 and 11: one line whenever any of these change.
		string diag = $"P1: {p1} | P2: {p2}";
		if (diag != lastSpoolDiag)
		{
			lastSpoolDiag = diag;
			Plugin.Log.LogInfo($"[HUD spool] silk maximum (mod says P2 max {p2SilkMax()}, P2 silk {p2Silk()}): {diag}");
		}
	}

	// After Sync(): P2's own extender piece, right cap and bind notch.
	private static void ApplyOwnSpoolParts(bool ext, int basic)
	{
		if (extTool != null && p1ExtTool != null)
		{
			// The game keeps the piece at a fixed offset from the bar's right end (PositionRelativeTo, 1.13).
			float off = p1CapRAnchored != null ? p1ExtTool.localPosition.x - p1CapRAnchored.localPosition.x : 1.13f;
			float x = (capRAnchored != null ? capRAnchored.localPosition.x : p1ExtTool.localPosition.x - off) + off;
			extTool.localPosition = new Vector3(x, p1ExtTool.localPosition.y, p1ExtTool.localPosition.z);
			extTool.localScale = p1ExtTool.localScale;
			if (!extTool.gameObject.activeSelf) extTool.gameObject.SetActive(true);
		}
		if (extSprite != null)
		{
			if (extSprite.gameObject.activeSelf != ext) extSprite.gameObject.SetActive(ext);
			if (ext)
			{
				var mr = extSprite.GetComponent<MeshRenderer>();
				if (mr != null && !mr.enabled) mr.enabled = true;
				var tk = extSprite.GetComponent<tk2dBaseSprite>();
				if (tk != null && !extSpriteSet)
				{
					// Its resting look: the last frame of 'Spool Extender Appear'.
					var lib = p1ExtSprite != null ? p1ExtSprite.GetComponent<tk2dSpriteAnimator>()?.Library : null;
					var clip = lib != null ? lib.GetClipByName("Spool Extender Appear") : null;
					if (clip != null && clip.frames != null && clip.frames.Length > 0)
					{
						var f = clip.frames[clip.frames.Length - 1];
						tk.SetSprite(f.spriteCollection, f.spriteId);
						extSpriteSet = true;
					}
				}
				if (tk != null && tk.color != Color.white) tk.color = Color.white;
			}
		}
		if (capR != null)
		{
			// With the extender on, the game hides the right cap (Cap R's 'Shatter' FSM).
			var mr = capR.GetComponent<MeshRenderer>();
			if (mr != null && mr.enabled == ext) mr.enabled = !ext;
		}
		if (notch != null)
		{
			// SilkSpool.RefreshBindNotch: shown when the basic maximum is above the bind cost.
			bool show = basic > BindCost;
			if (notch.gameObject.activeSelf != show) notch.gameObject.SetActive(show);
			if (show)
			{
				Vector3 lp = notch.localPosition;
				notch.localPosition = new Vector3(p1SilkSpool.firstChunk_x + p1SilkSpool.chunkDistance_x * BindCost, lp.y, lp.z);
			}
		}
	}
	private static PropertyInfo hudTools;

	// P2's HUD tools (CoopBuild.P2HudTools: an array of the mod's HudTool struct) read through small compiled getters.
	// Cast<object>().ToList(), boxing each struct and Type.GetField + FieldInfo.GetValue per tool per frame was garbage.
	private static Func<int> toolCount;
	private static Func<int, Sprite> toolIcon;
	private static Func<int, bool> toolEmpty;
	private static Func<int, int> toolAmount;

	private static void BindTools(PropertyInfo prop)
	{
		MethodInfo getter = prop.GetGetMethod(true);
		Type elem = getter.ReturnType.GetElementType();
		try
		{
			toolCount = EmitToolCount(getter);
			toolIcon = EmitToolField<Sprite>(getter, elem, "Icon");
			toolEmpty = EmitToolField<bool>(getter, elem, "Empty");
			toolAmount = EmitToolField<int>(getter, elem, "Amount");
			// Run them once here: bad IL would only throw when called, and in Tick that would count as spool failures.
			if (toolCount() > 0)
			{
				toolIcon(0);
				toolEmpty(0);
				toolAmount(0);
			}
		}
		catch (Exception e)
		{
			// Same reads by reflection (allocates a little per tool, as before).
			Plugin.Log.LogWarning("[HUD spool] compiled tool getters unavailable, using reflection: " + e.Message);
			FieldInfo fi = elem.GetField("Icon"), fe = elem.GetField("Empty"), fa = elem.GetField("Amount");
			toolCount = () => prop.GetValue(null) is Array a ? a.Length : 0;
			toolIcon = i => (Sprite)fi.GetValue(((Array)prop.GetValue(null)).GetValue(i));
			toolEmpty = i => (bool)fe.GetValue(((Array)prop.GetValue(null)).GetValue(i));
			toolAmount = i => (int)fa.GetValue(((Array)prop.GetValue(null)).GetValue(i));
		}
	}

	private static Func<int> EmitToolCount(MethodInfo getter)
	{
		var dm = new System.Reflection.Emit.DynamicMethod("P2HudToolCount", typeof(int), Type.EmptyTypes, typeof(HudSpool).Module, true);
		var il = dm.GetILGenerator();
		var ok = il.DefineLabel();
		il.Emit(System.Reflection.Emit.OpCodes.Call, getter);
		il.Emit(System.Reflection.Emit.OpCodes.Dup);
		il.Emit(System.Reflection.Emit.OpCodes.Brtrue_S, ok);
		il.Emit(System.Reflection.Emit.OpCodes.Pop);
		il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
		il.Emit(System.Reflection.Emit.OpCodes.Ret);
		il.MarkLabel(ok);
		il.Emit(System.Reflection.Emit.OpCodes.Ldlen);
		il.Emit(System.Reflection.Emit.OpCodes.Conv_I4);
		il.Emit(System.Reflection.Emit.OpCodes.Ret);
		return (Func<int>)dm.CreateDelegate(typeof(Func<int>));
	}

	// P2HudTools[i].name, no boxing.
	private static Func<int, T> EmitToolField<T>(MethodInfo getter, Type elem, string name)
	{
		FieldInfo f = elem.GetField(name);
		if (f == null || f.FieldType != typeof(T))
		{
			throw new MissingFieldException(elem.FullName, name);
		}
		var dm = new System.Reflection.Emit.DynamicMethod("P2HudTool" + name, typeof(T), new[] { typeof(int) }, typeof(HudSpool).Module, true);
		var il = dm.GetILGenerator();
		il.Emit(System.Reflection.Emit.OpCodes.Call, getter);
		il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
		il.Emit(System.Reflection.Emit.OpCodes.Ldelema, elem);
		il.Emit(System.Reflection.Emit.OpCodes.Ldfld, f);
		il.Emit(System.Reflection.Emit.OpCodes.Ret);
		return (Func<int, T>)dm.CreateDelegate(typeof(Func<int, T>));
	}

	private static readonly HashSet<Type> keep = new HashSet<Type>
	{
		typeof(Transform), typeof(RectTransform), typeof(MeshFilter), typeof(MeshRenderer), typeof(SpriteRenderer),
		typeof(Canvas), typeof(CanvasRenderer), typeof(UnityEngine.UI.Image), typeof(UnityEngine.UI.CanvasScaler),
	};
	private static readonly List<UnityEngine.UI.Image> rings = new List<UnityEngine.UI.Image>();
	// Where P1's silk chunks sit once settled, by index (they drop in with an animation).
	private static readonly Dictionary<int, Vector3> chunkSpot = new Dictionary<int, Vector3>();
	private static Transform p1ChunkParentT;

	// Called by HudClone after it placed P2's masks. delta: P2's first mask minus P1's first mask (world).
	public static void Tick(Vector3 delta, string crestId, BindOrbHudFrame p1Frame)
	{
		if (failures >= 5 || Time.unscaledTime < retryAt)
		{
			Active = false;
			return;
		}
		try
		{
			// The game rebuilds its HUD (e.g. back from the main menu): start over from the new pieces.
			if (root != null && (p1Spool == null || p1Tools == null || p1SilkSpool == null))
			{
				Plugin.Log.LogInfo("[HUD spool] P1's HUD was rebuilt; rebuilding P2's copy");
				Reset();
			}
			Active = Update(delta, crestId, p1Frame);
			failures = 0;
		}
		catch (Exception e)
		{
			failures++;
			retryAt = Time.unscaledTime + 2f;
			Active = false;
			Reset();
			Plugin.Log.LogWarning($"[HUD spool] failed ({failures}/5), P2 uses the mod's silk bar for now: " + e);
		}
	}

	private static Vector3 chunkScale = Vector3.one;
	private static readonly Dictionary<Sprite, ToolItem> toolBySprite = new Dictionary<Sprite, ToolItem>();

	private static readonly List<UnityEngine.UI.Image> ringsBg = new List<UnityEngine.UI.Image>();
	private static Color activeColor = Color.white, inactiveColor = new Color(0.5f, 0.5f, 0.5f, 1f);
	private static bool colorsRead;

	private static ToolItem ToolFor(Sprite icon)
	{
		if (icon == null)
		{
			return null;
		}
		if (!toolBySprite.TryGetValue(icon, out ToolItem tool))
		{
			tool = ToolWithIcon(icon);
			toolBySprite[icon] = tool;
		}
		return tool;
	}

	// Its own method: the lambda capturing icon, inline in ToolFor, made ToolFor allocate its closure on every call
	// (every tool slot, every frame), cache hit or not.
	private static ToolItem ToolWithIcon(Sprite icon)
	{
		// A tool with modes shows P2's mode on P2's HUD (ToolModeP2), while HudSpriteBase here gives P1's.
		// The fallback returns null at once unless ToolModeP2 is on and bound, so with it off nothing changes.
		return ToolItemManager.GetAllTools().FirstOrDefault(x => x != null && x.HudSpriteBase == icon) ?? ToolModeP2.ToolWithStateSprite(icon);
	}

	// Same rules as RadialHudIcon/ToolHudIcon. A tool: ring in its type colour, filled by uses left / storage.
	// A skill (silk power): no count, full ring; dimmed (icon and ring) when P2 lacks the silk for it, and the
	// glowing sprite when it can be used.
	// hudTool: index into P2HudTools of the tool shown in slot i, or -1.
	private static void ShowTool(int i, Sprite icon, bool emptyTool, int hudTool)
	{
		if (!colorsRead && p1Tools != null)
		{
			var p1Icon = p1Tools.GetComponentsInChildren<RadialHudIcon>(true).FirstOrDefault();
			if (p1Icon != null)
			{
				colorsRead = true;
				activeColor = (Color)AccessTools.Field(typeof(RadialHudIcon), "activeColor").GetValue(p1Icon);
				inactiveColor = (Color)AccessTools.Field(typeof(RadialHudIcon), "inactiveColor").GetValue(p1Icon);
			}
		}
		ToolItem tool = ToolFor(icon);
		Sprite shown = icon;
		bool empty = emptyTool;
		float fill = 1f;
		Color ring = Color.white;
		if (tool != null)
		{
			ring = GlobalSettings.UI.GetToolTypeColor(tool.Type);
			if (tool.Type == ToolItemType.Skill)
			{
				empty = p2Silk() < PlayerData.instance.SilkSkillCost;
				if (!empty && tool is ToolItemSkill sk && sk.HudGlowSprite != null)
				{
					shown = sk.HudGlowSprite;
				}
				if (empty)
				{
					ring = ring.MultiplyElements(inactiveColor);
				}
			}
			else
			{
				int total = ToolItemManager.GetToolStorageAmount(tool);
				int left = hudTool >= 0 ? toolAmount(hudTool) : 0;
				if (total > 0)
				{
					fill = Mathf.Clamp01((float)left / total);
				}
			}
		}
		toolIcons[i].sprite = shown;
		toolIcons[i].color = empty ? inactiveColor : activeColor;
		if (i < rings.Count && rings[i] != null)
		{
			rings[i].fillAmount = fill;
			rings[i].color = ring;
		}
		if (i < ringsBg.Count && ringsBg[i] != null)
		{
			ringsBg[i].fillAmount = 1f - fill;
		}
	}

	// P2's silk threads show the idle look: the sprite of a P1 thread that is idling, else the first frame of
	// "SilkChunk Idle 1" (copying mid "Up" left them wide, as when they appear).
	private static void IdleSprite(int i, GameObject chunk)
	{
		var tk = chunk.GetComponent<tk2dBaseSprite>();
		if (tk == null || p1ChunkParentT == null)
		{
			return;
		}
		var idle = idleScratch;
		idle.Clear();
		for (int ci = 0; ci < p1ChunkParentT.childCount; ci++)
		{
			Transform c = p1ChunkParentT.GetChild(ci);
			var an = c.GetComponent<tk2dSpriteAnimator>();
			if (an != null && c.gameObject.activeInHierarchy && c.GetComponent<SilkChunk>() != null && an.CurrentClip != null && an.CurrentClip.name.Contains("Idle"))
			{
				idle.Add(an);
			}
		}
		if (idle.Count > 0)
		{
			var src = idle[i % idle.Count].GetComponent<tk2dBaseSprite>();
			idle.Clear();
			tk.SetSprite(src.Collection, src.spriteId);
			return;
		}
		if (idleLib == null)
		{
			FindIdleLib();
		}
		var clip = idleLib != null ? idleLib.GetClipByName("SilkChunk Idle 1") : null;
		if (clip != null && clip.frames.Length > 0)
		{
			tk.SetSprite(clip.frames[0].spriteCollection, clip.frames[0].spriteId);
		}
	}

	private static tk2dSpriteAnimation idleLib;
	private static readonly List<tk2dSpriteAnimator> idleScratch = new List<tk2dSpriteAnimator>();
	private static FieldInfo silkChunkPrefab;

	// The threads' library from one of P1's threads (a for loop: foreach over a Transform boxes an enumerator).
	private static void FindIdleLib()
	{
		for (int ci = 0; ci < p1ChunkParentT.childCount; ci++)
		{
			Transform t = p1ChunkParentT.GetChild(ci);
			var a = t.GetComponent<tk2dSpriteAnimator>();
			if (a != null && a.Library != null && t.GetComponent<SilkChunk>() != null && a.Library.GetClipByName("SilkChunk Idle 1") != null)
			{
				idleLib = a.Library;
				return;
			}
		}
	}

	// Thread clip names by variant (1..3), built once: concatenating them per thread per frame was garbage.
	private static readonly string[] clipUp = { "SilkChunk Up1", "SilkChunk Up2", "SilkChunk Up3" };
	private static readonly string[] clipDown = { "SilkChunk Down1", "SilkChunk Down2", "SilkChunk Down3" };
	private static readonly string[] clipIdle = { "SilkChunk Idle 1", "SilkChunk Idle 2", "SilkChunk Idle 3" };
	private static readonly string[] clipGlow = { "SilkChunk Glow 1", "SilkChunk Glow 2", "SilkChunk Glow 3" };

	// "Up" finished: the clip at rest for the thread's variant. One delegate per variant, made once (the lambda used to
	// capture the variant in AnimateChunk, which allocated its closure on every call, every thread, every frame).
	private static readonly Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>[] restOnComplete = new Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>[3];

	private static Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> RestOnComplete(int v)
	{
		return restOnComplete[v] ??= (a, clip) => { var idle = RestClip(a, v, chunkGlow.TryGetValue(a.gameObject, out bool g) && g); if (idle != null) a.Play(idle); };
	}

	// While P2 has maggots they eat her last thread (the game takes 1 silk every 7 s out of the water, faster in it). The
	// game shows it on that thread with the "acid use" clip and a particle effect (SilkSpool.AddUsing(Maggot) ->
	// SilkChunk.SetUsing), but the mod drops P2's AddUsing so that P1's spool isn't marked, so hers is drawn here.
	private const string ClipEaten = "SilkChunk Acid Use";
	private static readonly string[] clipDownEaten = { "SilkChunk Down Acid1", "SilkChunk Down Acid2", "SilkChunk Down Acid3" };
	private static int eatenChunk = -1;
	private static PlayParticleEffects eatenEffect;
	private static bool eatenEffectBroken, loggedEaten;

	private static void EatenThread(int silk)
	{
		HeroController h2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
		eatenChunk = h2 != null && h2.cState.isMaggoted && silk > 0 && silk <= chunks.Count ? silk - 1 : -1;
		if (eatenEffectBroken)
		{
			return;
		}
		try
		{
			if (eatenChunk < 0)
			{
				if (eatenEffect != null && eatenEffect.IsPlaying()) eatenEffect.StopParticleSystems();
				return;
			}
			if (eatenEffect == null)
			{
				silkChunkPrefab ??= AccessTools.Field(typeof(SilkSpool), "silkChunkPrefab");
				var prefab = (GameObject)silkChunkPrefab.GetValue(p1SilkSpool);
				SilkChunk thread = prefab != null ? prefab.GetComponent<SilkChunk>() : null;
				var source = thread != null ? (PlayParticleEffects)AccessTools.Field(typeof(SilkChunk), "maggotUseEffect").GetValue(thread) : null;
				if (source == null)
				{
					eatenEffectBroken = true;
					return;
				}
				eatenEffect = UnityEngine.Object.Instantiate(source, chunkParent, false);
				eatenEffect.name = "P2 Maggot Use Effect";
			}
			eatenEffect.transform.localPosition = ChunkSpot(eatenChunk) + new Vector3(0f, 0f, -1f);
			if (!eatenEffect.IsPlaying()) eatenEffect.PlayParticleSystems();
			if (!loggedEaten)
			{
				loggedEaten = true;
				Plugin.Log.LogInfo("[HUD spool] maggots eating P2's silk: shown on her last thread (logged once)");
			}
		}
		catch (Exception e)
		{
			eatenEffectBroken = true;
			Plugin.Log.LogWarning("[HUD spool] maggot particles for P2's thread unavailable: " + e.Message);
		}
	}

	private static readonly Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> hideOnComplete = (a, clip) => a.gameObject.SetActive(false);
	private static bool loggedChunk;
	private static readonly Dictionary<GameObject, bool> chunkOn = new Dictionary<GameObject, bool>();

	// Like SilkChunk: "Up" when a thread is added, then "Idle"; "Down" when it is used, then hidden.
	// Each thread picks variant 1, 2 or 3 as the game does.
	private static int compareLogs;
	private static bool clipsChecked;
	private static float nextCompare;

	private static string Describe(Transform t)
	{
		if (t == null) return "none";
		var tk = t.GetComponent<tk2dBaseSprite>();
		var an = t.GetComponent<tk2dSpriteAnimator>();
		var r = t.GetComponent<Renderer>();
		return $"'{t.name}' sprite {(tk != null && tk.CurrentSprite != null ? tk.CurrentSprite.name : "?")} clip {(an != null && an.CurrentClip != null ? an.CurrentClip.name : "none")} "
			+ $"lpos {t.localPosition} ls {t.localScale} lossy {t.lossyScale} bounds {(r != null ? r.bounds.size.ToString() : "?")} "
			+ $"order {(r != null ? r.sortingLayerName + "/" + r.sortingOrder : "?")} mat {(r != null && r.sharedMaterial != null ? r.sharedMaterial.name : "?")} color {(tk != null ? tk.color.ToString() : "?")} active {t.gameObject.activeInHierarchy}";
	}

	// A few side-by-side descriptions of P1's and P2's first silk thread, to compare how they are drawn.
	private static void CompareChunks()
	{
		if (compareLogs >= 4 || Time.unscaledTime < nextCompare || p1ChunkParentT == null || chunks.Count == 0 || !chunks[0].activeInHierarchy)
		{
			return;
		}
		Transform p1c = null;
		foreach (Transform t in p1ChunkParentT)
		{
			if (t.GetComponent<SilkChunk>() != null && t.gameObject.activeInHierarchy) { p1c = t; break; }
		}
		if (p1c == null) return;
		compareLogs++;
		nextCompare = Time.unscaledTime + 8f;
		var cr = chunks[0].GetComponent<Renderer>();
		Plugin.Log.LogInfo($"[HUD spool] thread compare #{compareLogs}: P1 {Describe(p1c)} | parent {Describe(p1c.parent)} || P2 {Describe(chunks[0].transform)} | parent {Describe(chunks[0].transform.parent)}");
	}

	// Look like P1's threads: same tk2d scale, colour, material and draw order as a P1 thread on screen.
	private static AccessTools.FieldRef<SilkChunk, Color> chunkRegularTint, chunkMaggotedColor;
	private static AccessTools.FieldRef<SilkChunk, float> chunkBindableLerp;
	private static SilkChunk tintTemplate;
	private static bool chunkTintBroken;

	// P2's thread colour comes from P2's own state (plain, or the maggot green while SHE has maggots), read from the
	// game's thread prefab. Copying it from one of P1's threads left P2's spool green after her cure whenever P1 had had
	// maggots and then no silk (no P1 thread left on screen to copy the plain colour back from).
	private static bool OwnThreadColour(GameObject c, out Color colour)
	{
		colour = default;
		if (chunkTintBroken || p1SilkSpool == null)
		{
			return false;
		}
		try
		{
			if (chunkRegularTint == null)
			{
				chunkRegularTint = AccessTools.FieldRefAccess<SilkChunk, Color>("regularTint");
				chunkMaggotedColor = AccessTools.FieldRefAccess<SilkChunk, Color>("maggotedColor");
				chunkBindableLerp = AccessTools.FieldRefAccess<SilkChunk, float>("bindableColourLerp");
			}
			if (tintTemplate == null)
			{
				silkChunkPrefab ??= AccessTools.Field(typeof(SilkSpool), "silkChunkPrefab");
				var prefab = (GameObject)silkChunkPrefab.GetValue(p1SilkSpool);
				tintTemplate = prefab != null ? prefab.GetComponent<SilkChunk>() : null;
				if (tintTemplate == null)
				{
					return false;
				}
			}
			HeroController h2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
			if (h2 != null && h2.cState.isMaggoted)
			{
				Color m = chunkMaggotedColor(tintTemplate);
				bool glow = chunkGlow.TryGetValue(c, out bool g) && g && !(eatenChunk >= 0 && eatenChunk < chunks.Count && chunks[eatenChunk] == c);
				colour = glow ? Color.Lerp(m, chunkRegularTint(tintTemplate), chunkBindableLerp(tintTemplate)) : m;
			}
			else
			{
				colour = chunkRegularTint(tintTemplate);
			}
			return true;
		}
		catch (Exception e)
		{
			chunkTintBroken = true;
			Plugin.Log.LogWarning("[HUD spool] thread colours not readable, P2's threads copy P1's colour as before: " + e.Message);
			return false;
		}
	}

	private static void MatchP1Look(GameObject c)
	{
		bool ownColour = OwnThreadColour(c, out Color own);
		if (ownColour)
		{
			var d0 = c.GetComponent<tk2dBaseSprite>();
			if (d0 != null && d0.color != own) d0.color = own;
		}
		if (p1ChunkParentT == null) return;
		Transform p1c = null;
		for (int ci = 0; ci < p1ChunkParentT.childCount; ci++)
		{
			Transform t = p1ChunkParentT.GetChild(ci);
			if (t.GetComponent<SilkChunk>() != null && t.gameObject.activeInHierarchy) { p1c = t; break; }
		}
		if (p1c == null) return;
		var src = p1c.GetComponent<tk2dBaseSprite>();
		var dst = c.GetComponent<tk2dBaseSprite>();
		if (src != null && dst != null)
		{
			if (dst.scale != src.scale) dst.scale = src.scale;
			// Colour only from a P1 thread at rest (not mid fade or tinted by maggots/acid).
			var srcAn = p1c.GetComponent<tk2dSpriteAnimator>();
			if (!ownColour && srcAn != null && srcAn.CurrentClip != null && srcAn.CurrentClip.name.Contains("Idle"))
			{
				dst.color = src.color;
			}
		}
		var rs = p1c.GetComponent<Renderer>();
		var rd = c.GetComponent<Renderer>();
		if (rs != null && rd != null)
		{
			if (rd.sharedMaterial != rs.sharedMaterial) rd.sharedMaterial = rs.sharedMaterial;
			rd.sortingLayerID = rs.sortingLayerID;
			rd.sortingOrder = rs.sortingOrder;
		}
		c.transform.localScale = p1c.localScale;
	}

	private static void AnimateChunk(int i, GameObject c, bool want, bool glow)
	{
		chunkGlow[c] = glow;
		if (i == 0) CompareChunks();
		MatchP1Look(c);
		if (idleLib == null && p1ChunkParentT != null)
		{
			FindIdleLib();
			if (idleLib == null)
			{
				silkChunkPrefab ??= AccessTools.Field(typeof(SilkSpool), "silkChunkPrefab");
				var prefab = (GameObject)silkChunkPrefab.GetValue(p1SilkSpool);
				idleLib = prefab != null ? prefab.GetComponent<tk2dSpriteAnimator>()?.Library : null;
				if (idleLib != null && idleLib.GetClipByName("SilkChunk Idle 1") == null)
				{
					idleLib = null; // not the threads' library: fall back to copying P1's idle thread sprite
				}
			}
		}
		chunkOn.TryGetValue(c, out bool on);
		if (idleLib == null)
		{
			c.SetActive(want);
			if (want) IdleSprite(i, c);
			chunkOn[c] = want;
			return;
		}
		var an = c.GetComponent<tk2dSpriteAnimator>();
		if (an == null)
		{
			an = c.AddComponent<tk2dSpriteAnimator>();
			an.Library = idleLib;
		}
		int v = (i * 7 + 3) % 3; // variant 1 + v (index into the clip name arrays)
		if (!clipsChecked && an.Library != null)
		{
			clipsChecked = true;
			var names = new List<string>();
			foreach (var cl in an.Library.clips) if (cl != null && cl.name != null && names.Count < 40) names.Add(cl.name + "(" + (cl.frames != null ? cl.frames.Length : 0) + "f " + cl.wrapMode + ")");
			Plugin.Log.LogInfo($"[HUD spool] silk thread clips from library '{an.Library.name}': " + string.Join(", ", names));
		}
		if (want && !on)
		{
			c.SetActive(true);
			an.AnimationCompleted = RestOnComplete(v);
			var up = an.Library.GetClipByName(clipUp[v]);
			if (up != null) an.Play(up); else an.Play(clipIdle[v]);
		}
		else if (!want && on)
		{
			bool wasEaten = an.CurrentClip != null && an.CurrentClip.name == ClipEaten;
			var down = (wasEaten ? an.Library.GetClipByName(clipDownEaten[v]) : null) ?? an.Library.GetClipByName(clipDown[v]);
			if (down != null && c.activeInHierarchy)
			{
				an.AnimationCompleted = hideOnComplete;
				an.Play(down);
			}
			else
			{
				c.SetActive(false);
			}
		}
		else if (want && on)
		{
			var rest = RestClip(an, v, glow);
			string cur = an.CurrentClip != null ? an.CurrentClip.name : "";
			// Safety: never left without an animation, nor stuck in "Up" if that clip loops. And at rest, the clip
			// that matches the glow (enough silk to bind or not).
			bool stuck = !an.Playing || (cur.StartsWith("SilkChunk Up") && an.ClipTimeSeconds > 1.5f);
			bool wrongRest = rest != null && cur != rest.name && (cur.StartsWith("SilkChunk Idle") || cur.StartsWith("SilkChunk Glow"));
			var eaten = i == eatenChunk ? an.Library.GetClipByName(ClipEaten) : null;
			if (eaten != null)
			{
				// As in the game, once its "Up" is over; played once per thread, whatever its wrap mode.
				if (cur != ClipEaten && (stuck || !cur.StartsWith("SilkChunk Up")))
				{
					an.AnimationCompleted = null;
					an.Play(eaten);
				}
			}
			else if (rest != null && (stuck || wrongRest || cur == ClipEaten)) an.Play(rest);
		}
		chunkOn[c] = want;
	}

	// A thread's clip at rest: "Glow" while there is enough silk to bind, else "Idle" (as SilkChunk.PlayIdle).
	private static tk2dSpriteAnimationClip RestClip(tk2dSpriteAnimator an, int v, bool glow)
	{
		if (an == null || an.Library == null) return null;
		tk2dSpriteAnimationClip clip = glow ? an.Library.GetClipByName(clipGlow[v]) : null;
		return clip ?? an.Library.GetClipByName(clipIdle[v]);
	}

	private static void LearnChunkSpots()
	{
		if (p1ChunkParentT == null)
		{
			return;
		}
		int i = 0;
		for (int ci = 0; ci < p1ChunkParentT.childCount; ci++)
		{
			Transform c = p1ChunkParentT.GetChild(ci);
			if (c.GetComponent<SilkChunk>() == null || !c.gameObject.activeSelf)
			{
				continue;
			}
			// Remember a spot only once it stops moving (the chunk drops in from above).
			Vector3 lp = c.localPosition;
			if (chunkSpot.TryGetValue(-1000 - i, out Vector3 prev) && (prev - lp).sqrMagnitude < 1e-6f)
			{
				if (!chunkSpot.ContainsKey(i))
				{
					Plugin.Log.LogInfo($"[HUD spool] P1 silk chunk {i} settles at local {lp}");
				}
				chunkSpot[i] = lp;
				chunkScale = c.localScale;
			}
			chunkSpot[-1000 - i] = lp;
			i++;
		}
	}

	private static Vector3 ChunkSpot(int i)
	{
		if (chunkSpot.TryGetValue(i, out Vector3 p))
		{
			return p;
		}
		Vector3 step = new Vector3(p1SilkSpool.chunkDistance_x, 0f, 0f);
		if (chunkSpot.TryGetValue(0, out Vector3 a) && chunkSpot.TryGetValue(1, out Vector3 b))
		{
			step = b - a;
		}
		foreach (var kv in chunkSpot)
		{
			if (kv.Key >= 0)
			{
				return kv.Value + step * (i - kv.Key);
			}
		}
		return new Vector3(p1SilkSpool.firstChunk_x + p1SilkSpool.chunkDistance_x * i, 0f, 0f);
	}

	private static void Reset()
	{
		if (root != null) UnityEngine.Object.Destroy(root);
		if (holder != null) UnityEngine.Object.Destroy(holder);
		root = holder = null;
		spool = tools = null;
		chunkParent = capR = capRAnchored = seg1 = frame = null;
		HudFrameP2.Detach();
		chunkTemplate = null;
		chunks.Clear();
		toolIcons.Clear();
		toolSlots.Clear();
		pairs.Clear();
		p1Orb = null; // looks are keyed by path, they stay valid across rebuilds
		haveP1Ready = false;
		ownPosition.Clear();
		ownSprite.Clear();
		ownAll.Clear();
		chunkGlow.Clear();
		extTool = extSprite = p1ExtTool = p1ExtSprite = p1CapRAnchored = notch = null;
		extSpriteSet = false;
		lastMax = -1;
		lastCrest = null;
		rings.Clear();
		ringsBg.Clear();
		chunkOn.Clear();
		eatenChunk = -1;
		eatenEffect = null; // destroyed with the root
		HudCharmP2.Reset();
		nestAnim = null;
		nestOn = false;
		p1ToolsPlace = null;
		idleLib = null;
		p1ChunkParentT = null;
		maggotKind.Clear();
		orbPathOf.Clear();
		orbPathsFor = null;
		slotParts.Clear();
	}

	public static void Hide()
	{
		HudFrameP2.Snap();
		if (root != null)
		{
			root.SetActive(false);
		}
		Active = false;
		haveP1Ready = false; // count the 1.5 s again when the HUD comes back (its appear animation isn't a settled look)
	}

	private static bool Update(Vector3 delta, string crestId, BindOrbHudFrame p1Frame)
	{
		if (root == null && !Build(p1Frame))
		{
			return false;
		}
		root.SetActive(true);
		spool.position = p1Spool.position + delta;
		spool.localScale = p1Spool.lossyScale;
		tools.position = p1Tools.position + delta;
		tools.localScale = p1Tools.lossyScale;

		int max = Mathf.Max(1, p2SilkMax());
		bool diag = AllocDiag.On;
		AllocDiag.Mark am = diag ? AllocDiag.Begin() : default;
		ReadSpoolState();
		if (diag)
		{
			AllocDiag.End("HudSpool: spool read", am);
			am = AllocDiag.Begin();
		}
		// Extender: P2's own maximum is above its basic one. The bar then ends at the basic maximum and the threads
		// go on over the extender piece, as in the game; without it (or before the first read) the bar is the maximum.
		bool ext = p2Basic > 0 && p2Max > p2Basic && max > p2Basic;
		int basic = ext ? p2Basic : max;
		{
			// Same as SilkSpool.DrawSpool.
			float x = p1SilkSpool.firstChunk_x + p1SilkSpool.chunkDistance_x * (Mathf.Max(basic, 9) - 1) + 0.15f;
			if (capR != null) capR.localPosition = new Vector3(x, capR.localPosition.y, capR.localPosition.z);
			if (capRAnchored != null) capRAnchored.localPosition = new Vector3(x, capRAnchored.localPosition.y, capRAnchored.localPosition.z);
			if (seg1 != null) seg1.localScale = new Vector3(x, seg1.localScale.y, seg1.localScale.z);
		}
		int silk = Mathf.Clamp(p2Silk(), 0, max);
		LearnChunkSpots();
		while (chunks.Count < silk && chunkTemplate != null)
		{
			GameObject c = UnityEngine.Object.Instantiate(chunkTemplate, chunkParent, false);
			c.name = "P2 Silk " + (chunks.Count + 1);
			c.SetActive(true);
			// Only the thread itself: its children are effects (glow, bursts) the animator would switch off.
			foreach (Transform k in c.transform.Cast<Transform>().ToList())
			{
				k.gameObject.SetActive(false);
			}
			foreach (var r in c.GetComponentsInChildren<Renderer>(true))
			{
				if (r.transform != c.transform) r.enabled = false;
			}
			if (!loggedChunk)
			{
				loggedChunk = true;
				var sb = new System.Text.StringBuilder();
				foreach (Transform k in c.GetComponentsInChildren<Transform>(true))
				{
					var tkk = k.GetComponent<tk2dBaseSprite>();
					var srk = k.GetComponent<SpriteRenderer>();
					sb.Append($" | {k.name} lpos={k.localPosition} ls={k.localScale}" + (tkk != null && tkk.CurrentSprite != null ? " tk2d=" + tkk.CurrentSprite.name : "") + (srk != null && srk.sprite != null ? " sprite=" + srk.sprite.name : ""));
				}
				Plugin.Log.LogInfo("[HUD spool] P2 silk thread parts:" + sb);
			}
			foreach (var tk in c.GetComponentsInChildren<tk2dBaseSprite>(true))
			{
				tk.color = Color.white; // the template may have been copied mid fade-in
			}
			chunks.Add(c);
		}
		EatenThread(silk);
		for (int i = 0; i < chunks.Count; i++)
		{
			chunks[i].transform.localPosition = ChunkSpot(i);
			chunks[i].transform.localScale = chunkScale;
			// The first threads glow while there is enough silk to bind (SilkSpool.ChangeSilk).
			AnimateChunk(i, chunks[i], i < silk, silk >= BindCost && i < BindCost);
		}

		if (diag)
		{
			AllocDiag.End("HudSpool: silk", am);
			am = AllocDiag.Begin();
		}
		if (frame != null)
		{
			if (HudFrameP2.Tick(crestId, silk, BindCost))
			{
				lastCrest = null; // animated: the still picture is set again if it ever takes over
			}
			else if (crestId != lastCrest)
			{
				lastCrest = crestId;
				var tk = frame.GetComponent<tk2dBaseSprite>();
				if (tk != null && HudClone.IdleFrameFor(crestId, out tk2dSpriteCollectionData col, out int id))
				{
					tk.SetSprite(col, id);
				}
			}
		}

		if (diag)
		{
			AllocDiag.End("HudSpool: frame", am);
			am = AllocDiag.Begin();
		}

		// P2's tools into the copied icon slots, in order.
		int count = toolCount();
		int n = 0;
		for (int i = 0; i < toolIcons.Count; i++)
		{
			Sprite icon = null;
			bool empty = false;
			while (n < count && icon == null)
			{
				icon = toolIcon(n);
				empty = toolEmpty(n);
				n++;
			}
			toolSlots[i].SetActive(icon != null);
			ShowTool(i, icon, empty, n > 0 && n - 1 < count ? n - 1 : -1);
		}
		if (diag)
		{
			AllocDiag.End("HudSpool: tools", am);
			am = AllocDiag.Begin();
		}
		Sync();
		if (diag)
		{
			AllocDiag.End("HudSpool: sync", am);
			am = AllocDiag.Begin();
		}
		ApplyOwnSpoolParts(ext, basic);
		Transform cap = capRAnchored != null ? capRAnchored : capR;
		HudCharmP2.Tick(root.transform, holder.transform, p1Spool, cap, delta, ext);
		if (cap != null && p1ToolsPlace != null)
		{
			// The icons start after P2's own spool, extender and wreath (PositionRelativeTo on P1's), not where P1's leave room.
			Vector3 at = tools.position;
			at.x = cap.position.x + (p1ToolsPlace.Offset.x + (ext ? 0.45f : 0f) + (HudCharmP2.Visible ? 1.2f : 0f)) * p1Spool.lossyScale.x;
			tools.position = at;
		}
		SyncSlots();
		for (int i = 0; i < toolIcons.Count; i++)
		{
			toolSlots[i].SetActive(toolIcons[i].sprite != null);
		}
		if (diag) AllocDiag.End("HudSpool: slots", am);
		return true;
	}

	private static bool Build(BindOrbHudFrame p1Frame)
	{
		p1SilkSpool = SilkSpool.Instance;
		if (p1SilkSpool == null || p1Frame == null)
		{
			return false;
		}
		Transform canvas = p1SilkSpool.transform;
		while (canvas != null && canvas.name != "Hud Canvas")
		{
			canvas = canvas.parent;
		}
		p1Spool = p1SilkSpool.transform;
		p1Tools = canvas != null ? canvas.Find("Tool Icons") : null;
		if (p1Tools == null)
		{
			return false;
		}
		Type pt = AccessTools.TypeByName("SilksongCoop.CoopSilk");
		p2Silk = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(pt, "P2Silk"));
		Type build = AccessTools.TypeByName("SilksongCoop.CoopBuild");
		p2SilkMax = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(build, "P2SilkMax"));
		hudTools = AccessTools.Property(build, "P2HudTools");
		BindTools(hudTools);

		holder = new GameObject("SilksongCoopFixes clone holder");
		holder.SetActive(false);
		UnityEngine.Object.DontDestroyOnLoad(holder);
		root = new GameObject("SilksongCoopFixes P2 Spool+Tools");
		UnityEngine.Object.DontDestroyOnLoad(root);
		root.layer = p1Spool.gameObject.layer;

		// Paths inside the spool to the pieces SilkSpool moves.
		string chunkPath = PathFrom(p1Spool, (Transform)AccessTools.Field(typeof(SilkSpool), "chunkParent").GetValue(p1SilkSpool));
		string capRPath = PathFrom(p1Spool, (Transform)AccessTools.Field(typeof(SilkSpool), "capR").GetValue(p1SilkSpool));
		string capRAPath = PathFrom(p1Spool, (Transform)AccessTools.Field(typeof(SilkSpool), "capRAnchored").GetValue(p1SilkSpool));
		string seg1Path = PathFrom(p1Spool, (Transform)AccessTools.Field(typeof(SilkSpool), "seg1").GetValue(p1SilkSpool));
		string framePath = PathFrom(p1Spool, p1Frame.transform);

		spool = Clone(p1Spool, "P2 Spool");
		p1ToolsPlace = p1Tools.GetComponent<PositionRelativeTo>();
		tools = Clone(p1Tools, "P2 Tool Icons");
		chunkParent = Find(spool, chunkPath);
		capR = Find(spool, capRPath);
		capRAnchored = Find(spool, capRAPath);
		seg1 = Find(spool, seg1Path);
		frame = Find(spool, framePath);
		foreach (Transform t in new[] { capR, capRAnchored, seg1 })
		{
			if (t != null) ownPosition.Add(t);
		}
		if (frame != null) ownSprite.Add(frame);
		if (frame != null) HudFrameP2.Attach(frame, p1Frame, ownAll);

		// P2's own extender piece and bind notch (see ReadSpoolState).
		Type cb = AccessTools.TypeByName("SilksongCoop.CoopBuild");
		pushScope = AccessTools.Method(cb, "PushScope");
		popScope = AccessTools.Method(cb, "PopScope");
		p1CapRAnchored = (Transform)AccessTools.Field(typeof(SilkSpool), "capRAnchored").GetValue(p1SilkSpool);
		p1ExtTool = p1Spool.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "Extender Tool");
		p1ExtSprite = p1ExtTool != null ? p1ExtTool.Find("Extender Sprite") : null;
		extTool = p1ExtTool != null ? Find(spool, PathFrom(p1Spool, p1ExtTool)) : null;
		extSprite = extTool != null ? extTool.Find("Extender Sprite") : null;
		var p1Notch = AccessTools.Field(typeof(SilkSpool), "bindNotch").GetValue(p1SilkSpool) as GameObject;
		notch = p1Notch != null ? Find(spool, PathFrom(p1Spool, p1Notch.transform)) : null;
		foreach (Transform t in new[] { extTool, extSprite, notch })
		{
			if (t != null) ownAll.Add(t);
		}
		Plugin.Log.LogInfo($"[HUD spool] P2's own spool parts: extender {(extSprite != null ? "found" : "not found")}, bind notch {(notch != null ? "found" : "not found")}, scope read {(pushScope != null && popScope != null ? "ok" : "unavailable")}");

		// Silk chunk template: a copy of one of P1's chunks (children of chunkParent that have a SilkChunk), else
		// the prefab. Only real chunks are removed from the copy; other children (caps, rod...) stay.
		var p1ChunkParent = (Transform)AccessTools.Field(typeof(SilkSpool), "chunkParent").GetValue(p1SilkSpool);
		p1ChunkParentT = p1ChunkParent;
		if (chunkParent != null && p1ChunkParent != null)
		{
			var copyKids = chunkParent.Cast<Transform>().ToList();
			for (int i = 0; i < p1ChunkParent.childCount && i < copyKids.Count; i++)
			{
				Transform orig = p1ChunkParent.GetChild(i);
				if (orig.GetComponent<SilkChunk>() == null)
				{
					continue;
				}
				Transform c = copyKids[i];
				pairs.RemoveAll(p => p.copy == c || p.copy.IsChildOf(c));
				if (chunkTemplate == null && orig.gameObject.activeSelf)
				{
					c.SetParent(holder.transform, false);
					chunkTemplate = c.gameObject;
					// Only the thread itself: its children are effects (glow, bursts) that P1's animator turns on and
					// off; frozen in the copy they show as a tall white streak.
					var sb = new System.Text.StringBuilder();
					foreach (Transform k in c.GetComponentsInChildren<Transform>(true))
					{
						var tkk = k.GetComponent<tk2dBaseSprite>();
						var srk = k.GetComponent<SpriteRenderer>();
						sb.Append($" | {k.name} active={k.gameObject.activeSelf} lpos={k.localPosition} ls={k.localScale}"
							+ (tkk != null && tkk.CurrentSprite != null ? " tk2d=" + tkk.CurrentSprite.name : "") + (srk != null && srk.sprite != null ? " sprite=" + srk.sprite.name : ""));
					}
					Plugin.Log.LogInfo("[HUD spool] silk chunk template:" + sb);
					foreach (Transform k in c.Cast<Transform>().ToList())
					{
						k.gameObject.SetActive(false);
					}
				}
				else
				{
					UnityEngine.Object.Destroy(c.gameObject);
				}
			}
			if (chunkTemplate == null)
			{
				var prefab = (GameObject)AccessTools.Field(typeof(SilkSpool), "silkChunkPrefab").GetValue(p1SilkSpool);
				if (prefab != null)
				{
					chunkTemplate = UnityEngine.Object.Instantiate(prefab, holder.transform, false);
					Strip(chunkTemplate.transform);
					var tk = chunkTemplate.GetComponent<tk2dBaseSprite>();
					var lib = prefab.GetComponent<tk2dSpriteAnimator>()?.Library;
					string up = (string)AccessTools.Field(typeof(SilkChunk), "upAnim").GetValue(prefab.GetComponent<SilkChunk>());
					var clip = (lib != null && !string.IsNullOrEmpty(up)) ? lib.GetClipByName(up) : null;
					if (tk != null && clip != null && clip.frames.Length > 0)
					{
						var f = clip.frames[clip.frames.Length - 1];
						tk.SetSprite(f.spriteCollection, f.spriteId);
					}
				}
			}
		}

		// Tool slots: every copied "Tool Icon" sprite renderer, in the order of P1's slots.
		foreach (Transform slot in tools.Cast<Transform>())
		{
			SpriteRenderer icon = slot.GetComponentsInChildren<SpriteRenderer>(true).FirstOrDefault(r => r.name == "Tool Icon");
			if (icon != null)
			{
				toolSlots.Add(slot.gameObject);
				toolIcons.Add(icon);
				ownSprite.Add(icon.transform);
				rings.Add(slot.GetComponentsInChildren<UnityEngine.UI.Image>(true).FirstOrDefault(im => im.name == "Radial Image"));
				ringsBg.Add(slot.GetComponentsInChildren<UnityEngine.UI.Image>(true).FirstOrDefault(im => im.name == "Background Image"));
			}
		}
		Plugin.Log.LogInfo($"[HUD spool] P2 spool and tools built: chunks under '{chunkPath}' (template {(chunkTemplate != null ? chunkTemplate.name : "none")}), frame '{framePath}', {toolIcons.Count} tool slot(s)");
		return true;
	}

	private static Transform Clone(Transform src, string name)
	{
		GameObject copy = UnityEngine.Object.Instantiate(src.gameObject, holder.transform, false);
		copy.name = name;
		Pair(src, copy.transform);
		Strip(copy.transform);
		copy.transform.SetParent(root.transform, false);
		copy.transform.rotation = src.rotation;
		copy.transform.localScale = src.lossyScale;
		copy.SetActive(src.gameObject.activeSelf);
		return copy.transform;
	}

	private static void Pair(Transform orig, Transform copy)
	{
		pairs.Add((orig, copy));
		int n = Mathf.Min(orig.childCount, copy.childCount);
		for (int i = 0; i < n; i++)
		{
			Pair(orig.GetChild(i), copy.GetChild(i));
		}
	}

	private static bool InSlot(Transform c)
	{
		foreach (var slot in toolSlots)
		{
			if (slot != null && c != slot.transform && c.IsChildOf(slot.transform))
			{
				return true;
			}
		}
		return false;
	}

	// P2's tool slots look like a P1 slot that is on screen (P1's slot of the same index may be empty or hidden,
	// e.g. a crest with fewer slots): copy the layout of the parts from the first visible P1 slot, by path.
	private static void SyncSlots()
	{
		if (p1Tools == null) return;
		Transform refSlot = null;
		for (int ti = 0; ti < p1Tools.childCount; ti++)
		{
			Transform t = p1Tools.GetChild(ti);
			if (t.gameObject.activeInHierarchy && t.localScale.x > 0.01f && t.GetComponentInChildren<SpriteRenderer>(false) != null)
			{
				refSlot = t;
				break;
			}
		}
		if (refSlot == null) return;
		for (int si = 0; si < toolSlots.Count; si++)
		{
			GameObject slot = toolSlots[si];
			if (slot == null) continue;
			slot.transform.localScale = refSlot.localScale;
			List<(Transform c, string path)> parts = SlotParts(si, slot);
			for (int pi = 0; pi < parts.Count; pi++)
			{
				(Transform c, string path) = parts[pi];
				if (c == null) continue;
				Transform o = refSlot.Find(path);
				if (o == null) continue;
				if (c.gameObject.activeSelf != o.gameObject.activeSelf) c.gameObject.SetActive(o.gameObject.activeSelf);
				c.localPosition = o.localPosition;
				c.localScale = o.localScale;
				c.localRotation = o.localRotation;
				var osr = o.GetComponent<SpriteRenderer>();
				var csr = c.GetComponent<SpriteRenderer>();
				if (osr != null && csr != null)
				{
					csr.enabled = osr.enabled;
					if (!ownSprite.Contains(c))
					{
						csr.sprite = osr.sprite;
						csr.color = osr.color;
					}
				}
			}
		}
	}

	// The parts under each of P2's copied slots with their paths, made once (the copies are static: nothing adds or
	// moves their children). GetComponentsInChildren and PathFrom every frame were a new array, a list and strings per part.
	private static readonly List<List<(Transform c, string path)>> slotParts = new List<List<(Transform, string)>>();

	private static List<(Transform c, string path)> SlotParts(int i, GameObject slot)
	{
		while (slotParts.Count <= i) slotParts.Add(null);
		var parts = slotParts[i];
		if (parts == null)
		{
			parts = new List<(Transform, string)>();
			foreach (Transform c in slot.GetComponentsInChildren<Transform>(true))
			{
				if (c != slot.transform) parts.Add((c, PathFrom(slot.transform, c)));
			}
			slotParts[i] = parts;
		}
		return parts;
	}

	private static tk2dSpriteAnimator nestAnim;
	private static bool nestOn;
	private static readonly Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> nestLoop = (a, clip) => PlayNest(a, "Maggot Orb Loop", null);

	// The maggot nest on P2's crest frame: P2's own maggots, with the game's clips (FSM 'Maggot Effect' on P1's: Appear, Loop
	// while she has them, Disappear). Copying P1's picture only worked while P1 had maggots too; before that P2's nest
	// showed whatever the copy was made with.
	private static void SyncNest(Transform o, Transform c)
	{
		HeroController h2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
		bool m = h2 != null && h2.cState.isMaggoted;
		if (nestAnim == null)
		{
			var p1 = o.GetComponent<tk2dSpriteAnimator>();
			if (p1 == null || p1.Library == null)
			{
				c.gameObject.SetActive(false);
				return;
			}
			nestAnim = c.GetComponent<tk2dSpriteAnimator>() ?? c.gameObject.AddComponent<tk2dSpriteAnimator>();
			nestAnim.Library = p1.Library;
			nestOn = false;
			c.gameObject.SetActive(false);
		}
		if (m && !nestOn)
		{
			c.gameObject.SetActive(true);
			var mr = c.GetComponent<MeshRenderer>();
			if (mr != null) mr.enabled = true;
			PlayNest(nestAnim, "Maggot Orb Appear", nestLoop);
		}
		else if (!m && nestOn)
		{
			PlayNest(nestAnim, "Maggot Orb Disappear", hideOnComplete);
		}
		else if (m && !nestAnim.Playing)
		{
			PlayNest(nestAnim, "Maggot Orb Loop", null);
		}
		nestOn = m;
	}

	private static void PlayNest(tk2dSpriteAnimator a, string clip, Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> then)
	{
		a.AnimationCompleted = then;
		a.Play(clip);
	}

	private static bool UnderMaggots(Transform t)
	{
		for (; t != null; t = t.parent)
		{
			if (t.name == "Maggots")
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsSlotRoot(Transform c)
	{
		for (int k = 0; k < toolSlots.Count; k++)
		{
			GameObject sl = toolSlots[k];
			if (sl != null && sl.transform == c)
			{
				return true;
			}
		}
		return false;
	}

	private static void Sync()
	{
		bool diag = AllocDiag.On;
		AllocDiag.Mark am = diag ? AllocDiag.Begin() : default;
		int orbMode = OrbMode();
		if (diag) AllocDiag.End("HudSpool: orb", am);
		for (int i = pairs.Count - 1; i >= 0; i--)
		{
			(Transform o, Transform c) = pairs[i];
			if (o == null || c == null)
			{
				pairs.RemoveAt(i);
				continue;
			}
			if (ownAll.Contains(c))
			{
				continue;
			}
			byte maggots = MaggotKind(o);
			if (maggots == InMaggots)
			{
				if (c.gameObject.activeSelf)
				{
					c.gameObject.SetActive(false);
				}
				continue; // children of the maggot nest (the bursts) belong to P1's maggots, not P2's
			}
			if (maggots == IsMaggots)
			{
				SyncNest(o, c);
				continue;
			}
			string orbPath = orbMode >= 0 ? OrbPiece(o) : null;
			if (orbPath != null && orbLook[orbMode].TryGetValue(orbPath, out Look look))
			{
				if (!Apply(c, look))
				{
					Plugin.Log.LogInfo($"[HUD spool] saved bind orb look '{orbPath}' can't be resolved (sprite '{look.SprName}' in '{look.CollName}'); live mirror until P1 shows it again");
					orbLook[orbMode].Clear();
				}
				continue;
			}
			if (InSlot(c))
			{
				continue;
			}
			if (IsSlotRoot(c))
			{
				// Slot root: only its place in the row.
				c.localPosition = o.localPosition;
				continue;
			}
			if (c == spool || c == tools)
			{
				c.gameObject.SetActive(o.gameObject.activeInHierarchy);
				continue;
			}
			if (c.gameObject.activeSelf != o.gameObject.activeSelf)
			{
				c.gameObject.SetActive(o.gameObject.activeSelf);
			}
			if (!ownPosition.Contains(c))
			{
				c.localPosition = o.localPosition;
				c.localScale = o.localScale;
			}
			c.localRotation = o.localRotation;
			var osr = o.GetComponent<SpriteRenderer>();
			var csr = c.GetComponent<SpriteRenderer>();
			if (osr != null && csr != null)
			{
				csr.enabled = osr.enabled;
				if (!ownSprite.Contains(c))
				{
					csr.sprite = osr.sprite;
					csr.color = osr.color;
					csr.flipX = osr.flipX;
					csr.flipY = osr.flipY;
				}
				else
				{
					csr.color = new Color(csr.color.r, csr.color.g, csr.color.b, Mathf.Min(csr.color.a, osr.color.a));
				}
			}
			var otk = o.GetComponent<tk2dBaseSprite>();
			var ctk = c.GetComponent<tk2dBaseSprite>();
			if (otk != null && ctk != null)
			{
				if (!ownSprite.Contains(c) && (ctk.Collection != otk.Collection || ctk.spriteId != otk.spriteId))
				{
					ctk.SetSprite(otk.Collection, otk.spriteId);
				}
				if (c == frame && HudFrameP2.Ready)
				{
					// P2's own lifeblood tint (HudFrameP2); only P1's alpha, for the HUD fading in and out.
					if (ctk.color.a != otk.color.a)
					{
						ctk.color = new Color(ctk.color.r, ctk.color.g, ctk.color.b, otk.color.a);
					}
				}
				else if (ctk.color != otk.color)
				{
					ctk.color = otk.color;
				}
			}
			var omr = o.GetComponent<MeshRenderer>();
			var cmr = c.GetComponent<MeshRenderer>();
			if (omr != null && cmr != null)
			{
				cmr.enabled = omr.enabled;
			}
		}
	}

	// Removes every component that isn't drawing (several passes for RequireComponent chains).
	private static void Strip(Transform t)
	{
		for (int pass = 0; pass < 4; pass++)
		{
			foreach (Component c in t.GetComponentsInChildren<Component>(true))
			{
				if (c == null || keep.Contains(c.GetType()) || c is tk2dBaseSprite)
				{
					continue;
				}
				try
				{
					UnityEngine.Object.DestroyImmediate(c);
				}
				catch
				{
					// Required by another component: next pass.
				}
			}
		}
	}

	private static string PathFrom(Transform root, Transform t)
	{
		if (t == null)
		{
			return null;
		}
		var parts = new List<string>();
		for (Transform c = t; c != null && c != root; c = c.parent)
		{
			parts.Add(c.name);
		}
		parts.Reverse();
		return string.Join("/", parts);
	}

	private static Transform Find(Transform root, string path) => path == null ? null : path.Length == 0 ? root : root.Find(path);
}

// While the copied spool and tools are shown, the mod's own silk bar, "silk x/y" text and tool row are hidden.
[HarmonyPatch]
internal static class HudSilkTextPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopHud"), "OnGUI");

	public static string SilkFormat() => HudSpool.Active ? "" : "silk {0}/{1}";

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		foreach (CodeInstruction ins in code)
		{
			if (ins.opcode == System.Reflection.Emit.OpCodes.Ldstr && (string)ins.operand == "silk {0}/{1}")
			{
				yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(HudSilkTextPatch), nameof(SilkFormat)));
				continue;
			}
			yield return ins;
		}
	}

	private static Texture2D clear, savedWhite;
	private static FieldInfo white = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopHud"), "white");

	[HarmonyPriority(Priority.First)]
	private static void Prefix()
	{
		if (HudSpool.Active)
		{
			if (clear == null)
			{
				clear = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
				clear.SetPixel(0, 0, Color.clear);
				clear.Apply();
			}
			var w = (Texture2D)white.GetValue(null);
			if (w != clear)
			{
				savedWhite = w;
				white.SetValue(null, clear);
			}
		}
		else if (clear != null && (Texture2D)white.GetValue(null) == clear)
		{
			white.SetValue(null, savedWhite);
		}
	}
}
