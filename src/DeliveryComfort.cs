// Entregas de los mensajeros (Belltown): opción para que el paquete no se dañe.
//
// En el juego, todo desgaste de un objeto de entrega pasa por DeliveryQuestItem.TakeHitForItem: los golpes al héroe
// (HeroController.TakeDamage -> DeliveryQuestItem.TakeHit) y el temporizador de las entregas con tiempo
// (HeroController.TickDeliveryItems). En co-op los golpes llegan el doble de fácil y no todos pueden correr la ruta.
// Con Comfort.DeliveriesDontBreak el paquete no pierde unidades ni por golpes ni por tiempo; lo demás (romperlo al
// viajar rápido, BreakAll) queda como en el juego. Apagada por defecto.
using BepInEx.Configuration;
using HarmonyLib;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(DeliveryQuestItem), nameof(DeliveryQuestItem.TakeHitForItem), typeof(DeliveryQuestItem.ActiveItem), typeof(bool), typeof(int))]
internal static class DeliveryComfort
{
	internal static ConfigEntry<bool> Enabled;
	private static bool logged;

	private static bool Prefix()
	{
		if (Enabled == null || !Enabled.Value)
		{
			return true;
		}
		if (!logged)
		{
			logged = true;
			Plugin.Log.LogInfo("[Delivery] Comfort.DeliveriesDontBreak is on: courier deliveries take no damage from hits or time (logged once)");
		}
		return false;
	}
}
