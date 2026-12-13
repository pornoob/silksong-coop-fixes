// Diagnóstico del modo Bestia (Warrior crest rage): la usuaria ve que la rabia se apaga al recibir un golpe.
// En el juego normal cada golpe resta GlobalSettings.Gameplay.WarriorRageDamagedRemoveTime a la rabia (OnHeroTookDamage).
// Aquí se registra quién entra en rabia, cuánto le queda al recibir un golpe y quién/qué la termina,
// para distinguir lo normal de algo del co-op (p. ej. un ResetAllCrestState o un golpe a la otra jugadora).
using System;
using System.Collections.Generic;
using HarmonyLib;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(HeroController))]
internal static class RageLog
{
	private static readonly AccessTools.FieldRef<HeroController, HeroController.WarriorCrestStateInfo> warrior =
		AccessTools.FieldRefAccess<HeroController, HeroController.WarriorCrestStateInfo>("warriorState");

	// ResetWarriorRageEffect runs every frame during the grace window (IsInRageMode stays true): log the end once per rage.
	private static readonly HashSet<HeroController> endLogged = new HashSet<HeroController>();

	private static string Who(HeroController h)
	{
		if (!Coop.Bind() || !Coop.P2Exists()) return "P1";
		return h == Coop.P2Hero() ? "P2" : "P1";
	}

	private static string Caller()
	{
		var st = new System.Diagnostics.StackTrace(2, false);
		var frames = new List<string>();
		for (int i = 0; i < st.FrameCount && frames.Count < 8; i++)
		{
			var m = st.GetFrame(i)?.GetMethod();
			if (m != null) frames.Add(m.DeclaringType?.Name + "." + m.Name);
		}
		return string.Join(" < ", frames);
	}

	[HarmonyPrefix]
	[HarmonyPatch("OnHeroTookDamage")]
	private static void TookDamagePrefix(HeroController __instance, out float __state)
	{
		var w = warrior(__instance);
		__state = w.IsInRageMode ? w.RageEffectTimeLeft : -1f;
	}

	[HarmonyPostfix]
	[HarmonyPatch("OnHeroTookDamage")]
	private static void TookDamagePostfix(HeroController __instance, int damageAmount, float __state)
	{
		if (__state < 0f) return;
		var w = warrior(__instance);
		Plugin.Log.LogInfo($"[Rage] {Who(__instance)} hit ({damageAmount}) while raging: effect time {__state:F2}s -> {w.RageEffectTimeLeft:F2}s, heal time left {w.RageHealTimeLeft:F2}s (game removes {GlobalSettings.Gameplay.WarriorRageDamagedRemoveTime:F2}s per hit)");
	}

	[HarmonyPostfix]
	[HarmonyPatch(nameof(HeroController.BindCompleted))]
	private static void BindPostfix(HeroController __instance)
	{
		var w = warrior(__instance);
		if (w.IsInRageMode && w.RageModeHealCount == 0)
		{
			endLogged.Remove(__instance);
			Plugin.Log.LogInfo($"[Rage] {Who(__instance)} rage started: {w.RageEffectTimeLeft:F2}s (heal window {w.RageHealTimeLeft:F2}s)");
		}
	}

	[HarmonyPrefix]
	[HarmonyPatch("ResetWarriorRageEffect")]
	private static void EndPrefix(HeroController __instance)
	{
		var w = warrior(__instance);
		if (!w.IsInRageMode) return;
		// Early cuts (time still left) are always logged; the normal end only once.
		if (w.RageEffectTimeLeft <= 0f && !endLogged.Add(__instance)) return;
		Plugin.Log.LogInfo($"[Rage] {Who(__instance)} rage ending (effect time left {w.RageEffectTimeLeft:F2}s, heal time left {w.RageHealTimeLeft:F2}s); via {Caller()}");
	}
}
