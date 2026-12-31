// P1 muere justo cuando P2 está en su "muerte de trampa" (vapor, pinchos): el mod co-op ve hero.cState.hazardDeath en P2
// y decide "P2 is down too", así que corre la muerte normal del juego y se pierden las dos, aunque a P2 le queden vidas.
// (Organ_01, 2026-12-14: el chorro de vapor golpeó a las dos en el mismo instante, dos veces.)
// La muerte de trampa de P2 dura 0.6 s y termina con P2 junto a P1; no es una caída. Aquí: si el único motivo es esa
// muerte de trampa (P2 sin caer, no muerta y con vida), P1 cae al capullo como siempre. P2 vuelve luego junto a P1
// (pegada al último suelo de P2) y la puede liberar: el mismo camino que cuando P2 pisa una trampa con P1 ya caída.
using System;
using System.Reflection;
using HarmonyLib;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class P1DownHazardFix
{
	private static Func<bool> p2Down;
	private static Func<int> p2Health;
	private static Func<HeroController> p2Hero;
	private static Func<bool> inP2, cutscene;
	private static AccessTools.FieldRef<float> lastP2Hit;

	private static MethodBase TargetMethod()
	{
		Type health = AccessTools.TypeByName("SilksongCoop.CoopHealth");
		p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(health, "P2Down"));
		p2Health = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(health, "P2Health"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Hero"));
		inP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerContext"), "InP2"));
		cutscene = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"));
		lastP2Hit = AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopHazard"), "LastP2TakeDamage"));
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "WhyVanilla");
	}

	internal static BepInEx.Configuration.ConfigEntry<bool> MemoryCocoon;

	private static bool MemoryOn => MemoryCocoon != null && MemoryCocoon.Value;

	// Boss rooms set in a memory (the First Weaver's Slab_10b, 2026-12-31): the mod gives P2 a cocoon there but ran the
	// vanilla death for P1, ending the fight for both with P2 up. The mod already checked that P2 is out and up. If P2
	// falls too, the vanilla death still runs and the game treats it as a memory death (nothing lost).
	private static void MemoryRoom(ref string result)
	{
		GameManager gm = GameManager.instance;
		if (!MemoryOn || gm == null || !gm.IsMemoryScene() || !gm.IsGameplayScene() || gm.IsInSceneTransition
			|| gm.GameState != GlobalEnums.GameState.PLAYING || cutscene() || p2Health() <= 0)
		{
			return;
		}
		result = null;
		Plugin.Log.LogInfo($"[P1 down fix] P1 died in a memory room with P2 up (P2 health {p2Health()}): P1 goes into the cocoon instead of the vanilla death");
	}

	private static void Postfix(ref string __result, bool nonLethal)
	{
		try
		{
			if (nonLethal)
			{
				return;
			}
			if (__result == "not a normal gameplay room")
			{
				MemoryRoom(ref __result);
				return;
			}
			if (__result != "P2 is down too")
			{
				return;
			}
			HeroController p2 = p2Hero();
			if (p2 == null || p2Down() || p2.cState.dead || !p2.cState.hazardDeath || p2Health() <= 0
				// Only a fresh hit: a hazardDeath left stuck would put P1 in the cocoon with P2 invisible and frozen.
				|| UnityEngine.Time.unscaledTime - lastP2Hit() > 2f)
			{
				return;
			}
			// The rest of the mod's checks, which "P2 is down too" skipped.
			GameManager gm = GameManager.instance;
			if (gm == null || !gm.IsGameplayScene() || gm.IsInSceneTransition || (gm.IsMemoryScene() && !MemoryOn) || gm.GameState != GlobalEnums.GameState.PLAYING
				|| inP2() || cutscene())
			{
				return;
			}
			__result = null;
			Plugin.Log.LogInfo($"[P1 down fix] P1 died while P2 was only in a hazard respawn (P2 health {p2Health()}): P1 goes into the cocoon instead of the vanilla death");
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[P1 down fix] check failed, the mod's choice stays: " + e.Message);
		}
	}
}
