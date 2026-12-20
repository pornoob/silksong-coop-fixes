// The cocoon appears without a hitch.
//
// Every time a player goes down, the co-op mod's CoopCocoon.BuildVisual instantiates the game's heroCorpsePrefab (a big
// prefab: FSMs, audio, particles), strips every component with DestroyImmediate, then finds that it has no
// 'Core' / 'Appearances/Normal' and falls back to its own drawn cocoon. All that work is thrown away on every death and
// is felt as a jolt at the moment the cocoon shows up. With Fixes.CocoonWithoutPrefabCopy the copy is not attempted: the
// drawn cocoon (what was shown anyway) is built directly. Build is timed in the log either way.
using System;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class CocoonBuildFix
{
	internal static ConfigEntry<bool> Enabled;
	internal static readonly Type CocoonType = AccessTools.TypeByName("SilksongCoop.CoopCocoon");
	internal static MethodInfo Drawn;
	internal static bool Broken;
}

[HarmonyPatch]
internal static class CocoonVisualPatch
{
	private static MethodBase TargetMethod() => CocoonBuildFix.CocoonType != null ? AccessTools.Method(CocoonBuildFix.CocoonType, "BuildVisual") : null;

	private static bool Prepare()
	{
		if (TargetMethod() == null)
		{
			return false;
		}
		CocoonBuildFix.Drawn = AccessTools.Method(CocoonBuildFix.CocoonType, "DrawnCocoon", new[] { typeof(Transform) });
		return CocoonBuildFix.Drawn != null;
	}

	private static bool Prefix(Transform parent, ref GameObject visual, ref string __result)
	{
		if (CocoonBuildFix.Broken || CocoonBuildFix.Enabled == null || !CocoonBuildFix.Enabled.Value)
		{
			return true;
		}
		try
		{
			GameObject drawn = (GameObject)CocoonBuildFix.Drawn.Invoke(null, new object[] { parent });
			if (drawn == null)
			{
				return true;
			}
			visual = drawn;
			__result = "drawn (prefab copy skipped)";
			return false;
		}
		catch (Exception e)
		{
			CocoonBuildFix.Broken = true;
			Plugin.Log.LogWarning("[Cocoon] drawing the cocoon directly failed, back to the mod's way: " + (e.InnerException ?? e).Message);
			return true;
		}
	}
}

[HarmonyPatch]
internal static class CocoonBuildTimePatch
{
	private static MethodBase TargetMethod() => CocoonBuildFix.CocoonType != null ? AccessTools.Method(CocoonBuildFix.CocoonType, "Build") : null;

	private static bool Prepare() => P2HitStopFix.Logging && TargetMethod() != null;

	private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

	private static void Postfix(long __state)
	{
		double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
		Plugin.Log.LogInfo($"[Cocoon] build took {ms:F1} ms");
	}
}
