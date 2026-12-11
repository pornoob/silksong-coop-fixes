// Doble LB de P2 = mapa grande. La FSM "Map Control" de P2 manda "OPEN INVENTORY MAP" y la FSM del inventario corre
// entera en contexto P2, donde el mod cambia GameManager.hero_ctrl a P2. GameManager.SetIsInventoryOpen(true) le pone
// a P2 el input blocker del inventario; al cerrar (ya en contexto P1) se quita de P1, y P2 queda bloqueada para
// siempre (IsInputBlocked). Además ese inventario lo maneja el pad de P1, no el de P2. (Causa encontrada por Fable.)
// A: el "OPEN INVENTORY MAP" de P2 se traga y se reenvía en el Update del plugin (contexto P1), marcado como petición
//    del mod (CoopBench.menuRequestedAt), así el mod lo abre en el pad de P2 como cuando P2 abre el inventario.
// B: el blocker del inventario va siempre a P1 y nunca se queda en P2.
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(SendEventToRegister), "OnEnter")]
internal static class P2MapShortcutPatch
{
	internal static bool pending;

	private static bool Prefix(SendEventToRegister __instance)
	{
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		if (p2 == null || __instance.eventName == null || __instance.eventName.Value != "OPEN INVENTORY MAP" || __instance.Fsm == null || __instance.Fsm.GameObject != p2.gameObject)
		{
			return true;
		}
		pending = true;
		__instance.Finish();
		return false;
	}

	private static readonly FieldInfo reqAt = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopBench"), "menuRequestedAt");
	private static readonly FieldInfo reqFrame = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopBench"), "menuRequestFrame");

	// From Plugin.Update, outside P2 context.
	public static void Tick()
	{
		if (!pending)
		{
			return;
		}
		pending = false;
		var pd = PlayerData.instance;
		var gm = GameManager.instance;
		if (pd == null || gm == null || pd.isInventoryOpen || pd.disableInventory || gm.isPaused || gm.GameState != GlobalEnums.GameState.PLAYING)
		{
			Plugin.Log.LogInfo("[Inventory fix] P2's big-map shortcut dropped (inventory already open, disabled or game not playing)");
			return;
		}
		reqAt?.SetValue(null, Time.unscaledTime);
		reqFrame?.SetValue(null, Time.frameCount);
		Plugin.Log.LogInfo("[Inventory fix] P2's big-map shortcut re-sent from P1 context, as a mod menu request on P2's pad");
		EventRegister.SendEvent("OPEN INVENTORY MAP");
	}
}

[HarmonyPatch(typeof(GameManager), nameof(GameManager.SetIsInventoryOpen))]
internal static class InventoryBlockerOwnerPatch
{
	private static readonly FieldInfo blockerF = AccessTools.Field(typeof(GameManager), "_inventoryInputBlocker");

	internal static object Blocker => blockerF.GetValue(null);

	private static void Postfix(bool value)
	{
		object b = Blocker;
		if (b == null)
		{
			return;
		}
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		HeroController p1 = HeroController.UnsafeInstance;
		if (MapFix.P1 != null)
		{
			p1 = MapFix.P1();
		}
		if (p2 != null && p2 != p1)
		{
			p2.RemoveInputBlocker(b);
		}
		if (p1 != null && p1 != p2)
		{
			if (value) p1.AddInputBlocker(b);
			else p1.RemoveInputBlocker(b);
		}
	}
}
