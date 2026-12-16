// Camera in narrow tall rooms (Memorium tower 'Arborium_01', 29 wide) and in rooms with a fixed camera zone.
//
// 1. Focus on P2 (L3+R3) inside a CameraLockArea: the mod turns the shared view off, and with it off it enforces the
//    room's lock zone, which belongs to P1 (in 'Arborium_01' it pins the camera to one point). The camera then cannot
//    reach P2. Now, with the focus on P2, the lock zone is relaxed while P2 is outside it.
// 2. The mod caps the zoom by the room's narrower side, so a tower 29 wide never zooms out and the players get lost
//    one above the other. In a narrow room (TowerZoom) the cap is the room's height; the view is kept centred on the
//    room's width, so a little of what lies beside the tower shows (TowerMaxZoom, 1.8 by default).
// 3. The 2026-12-12 game update turned CameraController.xLimit/yLimit into MinMaxFloat and moved the 14.6/8.3 constants
//    into GetTilemapInfo, so the mod's transpiler no longer makes the scene edges zoom-aware (log: "KeepWithinSceneBounds:
//    14.6->0, fields->0"), and its XLimit/YLimit read the old float field. Both are redone here for the new layout.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class TowerZoom
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<float> MaxTower;
	internal static readonly Type Cam = AccessTools.TypeByName("SilksongCoop.CoopCamera");
	private static readonly Func<float> zoom = Cam == null ? null : AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(Cam, "Zoom"));
	private static readonly Func<float> maxZoom = Cam == null ? null : AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(Cam, "MaxZoom"));
	private const float HalfW = 14.6f, HalfH = 8.3f;
	// a room at most this many screens wide (at zoom 1) counts as narrow
	private const float NarrowRatio = 1.25f;

	internal static float Zoom => zoom != null ? zoom() : 1f;

	internal static float Extra(float half) => half * (Zoom - 1f);

	// Replacement bodies for the mod's CoopCamera.XLimit/YLimit (largest camera centre allowed by the scene, at this zoom).
	public static float XLimit(CameraController cc) => cc.xLimit.End - Extra(HalfW);

	public static float YLimit(CameraController cc) => cc.yLimit.End - Extra(HalfH);

	private static string lastLog;

	internal static void ZoomCap(CameraController cc, ref float limit)
	{
		if (!Enabled.Value || cc == null || cc.sceneWidth <= 0f || cc.sceneHeight <= 0f || maxZoom == null)
		{
			return;
		}
		float wr = cc.sceneWidth / (2f * HalfW);
		float hr = cc.sceneHeight / (2f * HalfH);
		if (wr > NarrowRatio || hr <= wr)
		{
			return;
		}
		float cap = Mathf.Clamp(Mathf.Min(hr, MaxTower.Value), 1f, maxZoom());
		if (cap > limit)
		{
			string key = $"{cc.sceneWidth}x{cc.sceneHeight}";
			if (key != lastLog)
			{
				lastLog = key;
				Plugin.Log.LogInfo($"[Tower zoom] narrow room {cc.sceneWidth:0.#}x{cc.sceneHeight:0.#}: max zoom {limit:0.00} -> {cap:0.00} (by height)");
			}
			limit = cap;
		}
	}

	// One axis of the scene edges, at the current zoom. start/end are the zoom-1 limits of the camera centre
	// (float.MinValue/MaxValue when that edge is open). If the room is narrower than the view, the view is centred.
	internal static float ClampAxis(float v, float start, float end, float extra)
	{
		bool lo = start > float.MinValue * 0.5f, hi = end < float.MaxValue * 0.5f;
		float min = start + extra, max = end - extra;
		if (lo && hi && min > max)
		{
			return (start + end) * 0.5f;
		}
		if (lo && v < min)
		{
			v = min;
		}
		if (hi && v > max)
		{
			v = max;
		}
		return v;
	}
}

[HarmonyPatch]
internal static class TowerZoomCapPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(TowerZoom.Cam, "SceneZoomLimit");

	private static void Postfix(CameraController cc, ref float __result) => TowerZoom.ZoomCap(cc, ref __result);
}

// The mod's XLimit/YLimit still read xLimit/yLimit as a float (broken since the game update). They are only reached
// from CcLockXMax/CcLockYMax while the lock is relaxed: answer those here, so the broken bodies never run.
[HarmonyPatch]
internal static class SceneLimitBodiesPatch
{
	private static readonly AccessTools.FieldRef<bool> relaxed = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(TowerZoom.Cam, "lockRelaxed"));

	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(TowerZoom.Cam, "CcLockXMax");
		yield return AccessTools.Method(TowerZoom.Cam, "CcLockYMax");
	}

	private static bool Prefix(CameraController c, MethodBase __originalMethod, ref float __result)
	{
		if (!relaxed())
		{
			return true;
		}
		__result = __originalMethod.Name == "CcLockXMax" ? TowerZoom.XLimit(c) : TowerZoom.YLimit(c);
		return false;
	}
}

// Zoom-aware scene edges for the camera's destination (what the mod's transpiler did before the game update).
[HarmonyPatch(typeof(CameraController), nameof(CameraController.KeepWithinSceneBounds), new[] { typeof(Vector3) })]
internal static class SceneEdgesPatch
{
	private static bool logged;

	private static void Postfix(CameraController __instance, ref Vector3 __result)
	{
		float z = TowerZoom.Zoom;
		if (z <= 1.001f || __instance.AllowExitingSceneBounds)
		{
			return;
		}
		Vector3 before = __result;
		__result.x = TowerZoom.ClampAxis(__result.x, __instance.xLimit.Start, __instance.xLimit.End, 14.6f * (z - 1f));
		__result.y = TowerZoom.ClampAxis(__result.y, __instance.yLimit.Start, __instance.yLimit.End, 8.3f * (z - 1f));
		if (!logged && before != __result)
		{
			logged = true;
			Plugin.Log.LogInfo($"[Tower zoom] scene edges at zoom {z:0.00}: camera {before.x:0.0},{before.y:0.0} -> {__result.x:0.0},{__result.y:0.0} (logged once)");
		}
	}
}

// Focus on P2: relax P1's lock zone while P2 is outside it, so the camera can follow her.
[HarmonyPatch]
internal static class FocusLockRelaxPatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(TowerZoom.Cam, "ShouldRelaxLock");

	private static bool wasOutside;
	private static CameraLockArea cachedArea;
	private static Collider2D cachedCol;

	private static void Postfix(CameraTarget target, CameraController cc, ref bool __result)
	{
		if (CameraFocus.Focus != 2 || target == null || cc == null || target.mode != CameraTarget.TargetMode.LOCK_ZONE || cc.CurrentLockArea == null)
		{
			wasOutside = false;
			return;
		}
		HeroController h2 = Coop.P2Hero();
		if (cc.CurrentLockArea != cachedArea)
		{
			cachedArea = cc.CurrentLockArea;
			cachedCol = cachedArea.GetComponent<Collider2D>();
		}
		Collider2D col = cachedCol;
		if (h2 == null || col == null)
		{
			return;
		}
		Bounds b = col.bounds;
		Vector2 p = h2.transform.position;
		float m = wasOutside ? 0f : 1f; // same hysteresis as the mod: leave by 1 unit, come back when inside
		bool outside = p.x < b.min.x - m || p.x > b.max.x + m || p.y < b.min.y - m || p.y > b.max.y + m;
		wasOutside = outside;
		__result = outside;
	}
}
