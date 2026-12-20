// Cuando P2 muere por una trampa (pinchos, ácido, lava...), el juego oculta su cuerpo y saca un efecto aparte
// ('Knight Spike Death', 'Knight Acid Death'...) que dibuja su propia Hornet, sin el tinte de P2: por un instante P2
// se ve roja, como P1. Aquí: al salir ese efecto para P2 se le aplica el mismo cambio de tono que el mod co-op aplica
// al cuerpo de P2 (CoopSkirt: _HueShift + palabra clave CAN_HUESHIFT en el tk2dSprite). Los efectos vienen de un
// pool y se reciclan: cuando el mismo objeto sale para P1, se le devuelven los colores de P1.
// Si los dos mueren casi a la vez, el pool crea una segunda copia del efecto: sus hijos inactivos nunca se han
// despertado y el tk2dSprite reventaba al recolorearlos (NullReferenceException); ahora se les dejan los valores
// guardados y los aplica su propio Awake. Cada héroe se queda con la copia que salió en su paso (foto del pool antes).
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class P2DeathTint
{
	internal static ConfigEntry<bool> Enabled;

	private const string Keyword = "CAN_HUESHIFT";
	private static readonly int HueShiftId = Shader.PropertyToID("_HueShift");

	private static Func<HeroController> p2Hero;
	private static Func<bool> swapped;
	private static ConfigEntry<bool> skirtOn;
	private static ConfigEntry<float> skirtShift;
	private static AccessTools.FieldRef<object, HeroController> self;
	private static AccessTools.FieldRef<object, GlobalEnums.HazardType> hazard;
	private static AccessTools.FieldRef<object, int> state;

	// tk2d internals: collectionInst is set by Awake; the material values the sprite applies when it builds.
	private static readonly AccessTools.FieldRef<tk2dBaseSprite, tk2dSpriteCollectionData> collectionInst =
		AccessTools.FieldRefAccess<tk2dBaseSprite, tk2dSpriteCollectionData>("collectionInst");
	private static readonly AccessTools.FieldRef<tk2dSprite, List<string>> materialKeywords =
		AccessTools.FieldRefAccess<tk2dSprite, List<string>>("materialKeywords");
	private static readonly AccessTools.FieldRef<tk2dSprite, Dictionary<int, float>> materialFloats =
		AccessTools.FieldRefAccess<tk2dSprite, Dictionary<int, float>>("materialFloats");

	private static readonly List<GameObject> spawned = new List<GameObject>();
	// The pooled copies already out before each hero's spawning step: the new one is the one not in here.
	private static readonly List<GameObject> beforeP1 = new List<GameObject>();
	private static readonly List<GameObject> beforeP2 = new List<GameObject>();
	private static bool snapP1;
	private static bool snapP2;
	private static readonly List<tk2dSprite> sprites = new List<tk2dSprite>();
	private static readonly List<SpriteRenderer> plain = new List<SpriteRenderer>();
	private static readonly HashSet<string> logged = new HashSet<string>();

	// HeroController.DieFromHazard is a coroutine: its first step spawns the death effect at the hero's spot and
	// yields one frame. Hooking that step (and not the mod's DeathEffects.Find, one frame later) tints the effect
	// before it is ever drawn.
	private static MethodBase TargetMethod()
	{
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		swapped = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopSkirt"), "Swapped"));
		Type cfg = AccessTools.TypeByName("SilksongCoop.CoopConfig");
		skirtOn = (ConfigEntry<bool>)AccessTools.Field(cfg, "SkirtEnabled").GetValue(null);
		skirtShift = (ConfigEntry<float>)AccessTools.Field(cfg, "SkirtHueShift").GetValue(null);
		MethodInfo moveNext = AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(HeroController), "DieFromHazard"));
		Type it = moveNext.DeclaringType;
		self = AccessTools.FieldRefAccess<HeroController>(it, "<>4__this");
		hazard = AccessTools.FieldRefAccess<GlobalEnums.HazardType>(it, "hazardType");
		state = AccessTools.FieldRefAccess<int>(it, "<>1__state");
		return moveNext;
	}

	private static GameObject Prefab(HeroController h, GlobalEnums.HazardType t)
	{
		switch (t)
		{
			case GlobalEnums.HazardType.SPIKES: return h.spikeDeathPrefab;
			case GlobalEnums.HazardType.COAL_SPIKES: return h.coalSpikeDeathPrefab;
			case GlobalEnums.HazardType.ACID: return h.acidDeathPrefab;
			case GlobalEnums.HazardType.LAVA: return h.lavaDeathPrefab;
			case GlobalEnums.HazardType.COAL: return h.coalDeathPrefab;
			case GlobalEnums.HazardType.ZAP: return h.zapDeathPrefab;
			case GlobalEnums.HazardType.SINK: return h.sinkDeathPrefab;
			case GlobalEnums.HazardType.STEAM: return h.steamDeathPrefab;
			default: return null;
		}
	}

	// The colours the mod gives each body: P2 shifted unless the colours are swapped (P2 interacting in P1's place),
	// P1 shifted only then. False (and no shift) before the patch has bound the mod's settings.
	internal static bool HeroColours(bool isP2, out float shift)
	{
		shift = 0f;
		if (skirtOn == null || skirtShift == null || swapped == null)
		{
			return false;
		}
		bool on = skirtOn.Value && (isP2 ? !swapped() : swapped());
		shift = on ? skirtShift.Value : 0f;
		return on;
	}

	internal static HeroController P2()
	{
		return p2Hero?.Invoke();
	}

	// Before the spawning step: note which copies of this hero's effect are already out (the other hero's, still
	// playing), so the postfix picks only the copy spawned now.
	private static void Prefix(object __instance)
	{
		try
		{
			if (state(__instance) != 0 || !Enabled.Value)
			{
				return;
			}
			HeroController h = self(__instance);
			if (h == null)
			{
				return;
			}
			HeroController p2 = p2Hero();
			bool isP2 = p2 != null && h == p2;
			GameObject prefab = Prefab(h, hazard(__instance));
			List<GameObject> before = isP2 ? beforeP2 : beforeP1;
			before.Clear();
			bool ok = prefab != null && ObjectPool.instance != null;
			if (ok)
			{
				ObjectPool.GetSpawned(prefab, before, false);
			}
			if (isP2)
			{
				snapP2 = ok;
			}
			else
			{
				snapP1 = ok;
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tint] death effect (before spawn): " + e.Message);
		}
	}

	private static void Postfix(object __instance, bool __result)
	{
		try
		{
			// Only right after the spawning step (it yields once with state 1; a repeat hazard death spawns nothing).
			if (!__result || state(__instance) != 1 || !Enabled.Value)
			{
				return;
			}
			HeroController h = self(__instance);
			HeroController p2 = p2Hero();
			if (h == null)
			{
				return;
			}
			bool isP2 = p2 != null && h == p2;
			GameObject prefab = Prefab(h, hazard(__instance));
			if (prefab == null || ObjectPool.instance == null)
			{
				return;
			}
			bool on = HeroColours(isP2, out float shift);
			List<GameObject> before = isP2 ? beforeP2 : beforeP1;
			bool snap = isP2 ? snapP2 : snapP1;
			if (isP2)
			{
				snapP2 = false;
			}
			else
			{
				snapP1 = false;
			}
			ObjectPool.GetSpawned(prefab, spawned, false);
			Vector2 at = h.transform.position;
			foreach (GameObject go in spawned)
			{
				// The one just spawned sits exactly on the hero's spot and wasn't out before this step (with both heroes
				// dying together the other hero's copy is out too, possibly nearby).
				if (go == null || !go.activeInHierarchy || Vector2.Distance(go.transform.position, at) > 0.05f
					|| (snap && before.Contains(go)))
				{
					continue;
				}
				int n = Apply(go, on, shift);
				if (logged.Add((isP2 ? "P2 " : "P1 ") + prefab.name))
				{
					Plugin.Log.LogInfo(isP2
						? $"[Tint] P2's '{prefab.name}' tinted ({n} renderer(s){(on ? "" : ", P2 not recoloured: skirt off or colours swapped")})"
						: $"[Tint] P1's '{prefab.name}' in P1's colours ({n} renderer(s)), clean after any P2 use of the pooled effect");
				}
			}
			spawned.Clear();
			before.Clear();
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tint] death effect: " + e);
		}
	}

	// True if the sprite already has these colours (no material work needed).
	internal static bool HasColours(tk2dSprite s, bool on, float shift)
	{
		if (s.HasKeyword(Keyword) != on)
		{
			return false;
		}
		if (!on)
		{
			return true;
		}
		Dictionary<int, float> f = materialFloats(s);
		return f != null && f.TryGetValue(HueShiftId, out float v) && v == shift;
	}

	// Gives one tk2d sprite the hue shift (on) or takes it away, the way the mod does it on P2's body.
	internal static void Paint(tk2dSprite s, bool on, float shift)
	{
		bool has = s.HasKeyword(Keyword);
		if (collectionInst(s) == null)
		{
			// Never woken (its object has never been active, e.g. an inactive child of a freshly made pool copy): the
			// public setters rebuild the material through the collection instance that Awake sets, and throw. Store
			// the values instead; Awake builds the sprite and applies them.
			List<string> k = materialKeywords(s);
			Dictionary<int, float> f = materialFloats(s);
			if (on)
			{
				if (k == null)
				{
					materialKeywords(s) = k = new List<string>();
				}
				if (!has)
				{
					k.Add(Keyword);
				}
				if (f == null)
				{
					materialFloats(s) = f = new Dictionary<int, float>();
				}
				f[HueShiftId] = shift;
			}
			else
			{
				k?.Remove(Keyword);
				f?.Remove(HueShiftId);
			}
			return;
		}
		if (on)
		{
			s.SetFloat(HueShiftId, shift);
			if (!has)
			{
				s.EnableKeyword(Keyword);
			}
		}
		else if (has)
		{
			s.DisableKeyword(Keyword);
			s.SetFloat(HueShiftId, 0f);
		}
	}

	// Gives every sprite of the effect the hue shift (on) or takes it away. Returns how many renderers it set.
	private static int Apply(GameObject go, bool on, float shift)
	{
		int n = 0;
		go.GetComponentsInChildren(true, sprites);
		foreach (tk2dSprite s in sprites)
		{
			if (s == null)
			{
				continue;
			}
			try
			{
				Paint(s, on, shift);
				n++;
			}
			catch (Exception e)
			{
				// One odd sprite doesn't stop the others.
				if (logged.Add("fail " + s.name))
				{
					Plugin.Log.LogWarning($"[Tint] sprite '{s.name}' of '{go.name}' not recoloured: {e.Message}");
				}
			}
		}
		sprites.Clear();
		// Plain Unity sprites (if the effect has any): only through a material whose shader knows the keyword.
		go.GetComponentsInChildren(true, plain);
		foreach (SpriteRenderer r in plain)
		{
			Material shared = r.sharedMaterial;
			if (shared == null || shared.shader == null || !shared.shader.keywordSpace.FindKeyword(Keyword).isValid)
			{
				continue;
			}
			if (!on && !shared.IsKeywordEnabled(Keyword))
			{
				n++;
				continue;
			}
			Material m = r.material; // its own instance (made once per renderer, then reused)
			m.SetFloat(HueShiftId, shift);
			if (on)
			{
				m.EnableKeyword(Keyword);
			}
			else
			{
				m.DisableKeyword(Keyword);
			}
			n++;
		}
		plain.Clear();
		return n;
	}
}
