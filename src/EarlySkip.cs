// Carga antes que SilksongCoop (BepInEx ordena por GUID: "silksong.coopfixes.early" < "silksongcoop").
// Si el juego es la versión nueva, hace que el mod se salte sus dos clases de parches que ya no encajan
// (HeroGuardPatches y SurfaceWaterRegionPatches), en vez de fallar y llenar la consola de errores rojos.
// ModPatchRescue (en el plugin principal, que carga después del mod) aplica esos parches de forma compatible.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using HarmonyLib;

namespace SilksongCoopCamera;

[BepInPlugin("silksong.coopfixes.early", "Silksong Coop Fixes (early)", "0.2.9")]
public class EarlySkip : BaseUnityPlugin
{
	private static readonly HashSet<string> Skip = new HashSet<string>();
	private static AccessTools.FieldRef<PatchClassProcessor, Type> containerType;
	private static BepInEx.Logging.ManualLogSource log;

	private void Awake()
	{
		log = Logger;
		bool allocLog = StartupWatch.ConfigSaysOn();
		if (allocLog)
		{
			AllocDiag.Startup("EarlySkip.Awake start", log);
			StartupWatch.Begin(log);
		}
		try
		{
			AwakeCore();
		}
		finally
		{
			if (allocLog)
			{
				AllocDiag.Startup("EarlySkip.Awake end", log);
			}
		}
	}

	private void AwakeCore()
	{
		try
		{
			ParameterInfo[] die = AccessTools.Method(typeof(HeroController), "Die")?.GetParameters();
			if (die != null && die.Length == 2 && die[1].ParameterType.IsEnum)
			{
				Skip.Add("SilksongCoop.Patches.HeroGuardPatches");
			}
			if (typeof(SurfaceWaterRegion).GetMethod("DoTriggerEnter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) == null)
			{
				Skip.Add("SilksongCoop.Patches.SurfaceWaterRegionPatches");
			}
			if (Skip.Count == 0)
			{
				return;
			}
			containerType = AccessTools.FieldRefAccess<PatchClassProcessor, Type>("containerType");
			new Harmony("silksong.coopfixes.early").Patch(AccessTools.Method(typeof(PatchClassProcessor), nameof(PatchClassProcessor.Patch)),
				prefix: new HarmonyMethod(AccessTools.Method(typeof(EarlySkip), nameof(PatchPrefix))));
			log.LogInfo("Newer game version: the co-op mod will skip " + string.Join(", ", Skip) + "; Silksong Coop Fixes applies them instead");
		}
		catch (Exception e)
		{
			log.LogWarning("Could not set up the skip (the mod may print patch errors; the fixes still apply later): " + e.Message);
		}
	}

	private static readonly Dictionary<Type, bool> oldCache = new Dictionary<Type, bool>();

	// Only skip the mod's class if it is still the one written for the old game (an updated mod is left alone).
	private static bool ModClassIsOld(Type t)
	{
		if (!oldCache.TryGetValue(t, out bool old))
		{
			if (t.Name == "HeroGuardPatches")
			{
				ParameterInfo[] ps = AccessTools.Method(t, "DiePrefix")?.GetParameters();
				old = ps != null && ps.Length >= 3 && ps[2].ParameterType == typeof(bool);
			}
			else
			{
				old = AccessTools.Method(t, "DoEnterPrefix") != null;
			}
			oldCache[t] = old;
		}
		return old;
	}

	private static bool PatchPrefix(PatchClassProcessor __instance, ref List<MethodInfo> __result)
	{
		Type t = containerType(__instance);
		if (t != null && Skip.Contains(t.FullName) && ModClassIsOld(t))
		{
			__result = new List<MethodInfo>();
			return false;
		}
		return true;
	}
}
