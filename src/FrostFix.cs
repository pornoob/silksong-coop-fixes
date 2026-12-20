// Frío de las Cumbres (escenas Peak_*): cada jugadora se congela salvo dentro de una 'Warmth Region' (lámpara de calor).
// HeroController.GetTotalFrostSpeed suma cada FrostRegion con IsInside, pero IsInside es uno por región, no por héroe, y el
// mod hace que esas regiones ignoren a P2 (salvo con P1 caída): P2 se congelaba bajo una lámpara si P1 estaba lejos, y
// quedaba abrigada en cualquier parte mientras P1 estaba bajo una. Aquí, para P2, ese IsInside se cambia por una prueba
// geométrica (sus colliders contra el centro del cuerpo de P2); P1 sigue leyendo IsInside tal cual. Log: [Frost].
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class FrostFix
{
	internal static ConfigEntry<bool> Enabled;

	// FrostRegion's private addOnEnter, looked up once (on P2's first entry).
	private static bool addLooked;
	private static AccessTools.FieldRef<FrostRegion, float> addOnEnter;

	// Region instance id -> its colliders, and P2's last inside state; both cleared when the active scene changes.
	private static readonly Dictionary<int, Collider2D[]> colliders = new Dictionary<int, Collider2D[]>();
	private static readonly Dictionary<int, bool> p2Inside = new Dictionary<int, bool>();
	private static int sceneHandle;
	private static int sceneCheckedFrame = -1;

	// P2's main collider, re-fetched only when P2's HeroController changes.
	private static HeroController bodyHero;
	private static Collider2D body;

	// The base mod's "P1 down"; same source as WoundStartFix.
	private static bool downLooked;
	private static Func<bool> p1Down;

	private static MethodBase TargetMethod() => AccessTools.Method(typeof(HeroController), "GetTotalFrostSpeed");

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo getInside = AccessTools.PropertyGetter(typeof(TrackTriggerObjects), nameof(TrackTriggerObjects.IsInside));
		MethodInfo mine = AccessTools.Method(typeof(FrostFix), nameof(Inside));
		List<CodeInstruction> list = new List<CodeInstruction>(code);
		int n = 0;
		for (int i = 0; i < list.Count; i++)
		{
			if (!list[i].Calls(getInside))
			{
				continue;
			}
			CodeInstruction hero = new CodeInstruction(OpCodes.Ldarg_0);
			hero.MoveLabelsFrom(list[i]);
			hero.MoveBlocksFrom(list[i]);
			list[i].opcode = OpCodes.Call;
			list[i].operand = mine;
			list.Insert(i, hero);
			i++;
			n++;
		}
		if (n == 0)
		{
			Plugin.Log.LogWarning("[Frost] HeroController.GetTotalFrostSpeed: no TrackTriggerObjects.IsInside call found, left unchanged (the game may have changed). P2 shares P1's warmth.");
		}
		return list;
	}

	private static bool P1Down()
	{
		if (!downLooked)
		{
			downLooked = true;
			try
			{
				p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			}
			catch (Exception e)
			{
				Plugin.Log.LogWarning("[Frost] P1 down flag not found, treated as not down: " + e.Message);
			}
		}
		return p1Down != null && p1Down();
	}

	// Called from GetTotalFrostSpeed for every active FrostRegion, every frame, for each hero: no allocations here.
	internal static bool Inside(TrackTriggerObjects region, HeroController hero)
	{
		if (Enabled == null || !Enabled.Value || hero == null || region == null || !Coop.Bind() || !Coop.P2Exists())
		{
			return region.IsInside;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || !ReferenceEquals(hero, p2) || P1Down())
		{
			return region.IsInside;
		}

		CheckScene();
		int id = region.GetInstanceID();
		Collider2D[] cols = Colliders(region, id);
		Vector2 point = P2Point(hero);
		bool inside = false;
		for (int i = 0; i < cols.Length; i++)
		{
			Collider2D c = cols[i];
			if (c.enabled && c.OverlapPoint(point))
			{
				inside = true;
				break;
			}
		}

		bool had = p2Inside.TryGetValue(id, out bool was);
		if (!had || was != inside)
		{
			p2Inside[id] = inside;
			// First sight of a region with P2 outside is not a change worth a line.
			if (had || inside)
			{
				FrostRegion frost = region as FrostRegion;
				string speed = frost != null ? frost.FrostSpeed.ToString("0.###") : "?";
				Plugin.Log.LogInfo($"[Frost] P2 {(inside ? "entered" : "left")} '{region.name}' (frost speed {speed}); P1 inside {region.IsInside}");
				if (inside && frost != null)
				{
					// As FrostRegion.OnInsideStateChanged does for P1. AddFrost only writes the hero's own frostAmount.
					if (!addLooked)
					{
						addLooked = true;
						try
						{
							addOnEnter = AccessTools.FieldRefAccess<FrostRegion, float>("addOnEnter");
						}
						catch (Exception e)
						{
							Plugin.Log.LogWarning("[Frost] FrostRegion.addOnEnter not found, P2 gets no frost on entering a region: " + e.Message);
						}
					}
					float add = addOnEnter != null ? addOnEnter(frost) : 0f;
					if (Mathf.Abs(add) > Mathf.Epsilon)
					{
						hero.AddFrost(add);
					}
				}
			}
		}
		return inside;
	}

	private static void CheckScene()
	{
		int frame = Time.frameCount;
		if (frame == sceneCheckedFrame)
		{
			return;
		}
		sceneCheckedFrame = frame;
		int handle = SceneManager.GetActiveScene().handle;
		if (handle != sceneHandle)
		{
			sceneHandle = handle;
			colliders.Clear();
			p2Inside.Clear();
		}
	}

	private static Collider2D[] Colliders(TrackTriggerObjects region, int id)
	{
		if (colliders.TryGetValue(id, out Collider2D[] cols))
		{
			bool stale = false;
			for (int i = 0; i < cols.Length; i++)
			{
				if (cols[i] == null)
				{
					stale = true;
					break;
				}
			}
			if (!stale)
			{
				return cols;
			}
		}
		cols = region.GetComponents<Collider2D>();
		colliders[id] = cols;
		return cols;
	}

	private static Vector2 P2Point(HeroController hero)
	{
		if (!ReferenceEquals(hero, bodyHero))
		{
			bodyHero = hero;
			body = hero.GetComponent<Collider2D>();
		}
		return body != null ? (Vector2)body.bounds.center : (Vector2)hero.transform.position;
	}
}
