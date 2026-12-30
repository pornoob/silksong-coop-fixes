// La Bestia Campana (y el gusano de viajes de los Bellway): P2 no podía pedir el viaje.
//
// La FSM 'Interaction' de 'Bone Beast NPC' solo atiende INTERACT en el estado 'Idle'. Con nadie dentro de su hija
// 'Look Detector Exit' (un TrackTriggerObjects, 28 u de ancho alrededor de la bestia) pasa a 'Outside Range', que no
// tiene transición INTERACT, y vuelve a 'Idle' cuando el rastreador cuenta a alguien (lo mira en FixedUpdate).
// El mod hace que los TrackTriggerObjects corrientes ignoren a P2. Entonces, con P1 lejos y P2 junto a la bestia, la
// FSM está en 'Outside Range'; al interactuar P2, el mod trae a P1 al sitio de P2 y lanza la interacción en el mismo
// cuadro: si P1 no tiene que caminar hasta el punto de charla (P2 ya está justo ahí, donde la dejó la interacción
// anterior), INTERACT llega antes de que la física cuente a P1, la FSM lo descarta y PlayMakerNPC devuelve el control
// ("ended after 0.1s (P1 has control back)"). Al deshacer el intercambio P1 vuelve a quedar fuera: falla siempre.
//
// Aquí: ese rastreador cuenta también a P2, así que la bestia está en 'Idle' con cualquiera de las dos cerca.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(TrackTriggerObjects), "IsIgnored")]
internal static class BellBeastRangeP2Patch
{
	internal static ConfigEntry<bool> Enabled;

	private static readonly AccessTools.FieldRef<TrackTriggerObjects, LayerMask> ignoreLayers = AccessTools.FieldRefAccess<TrackTriggerObjects, LayerMask>("ignoreLayers");
	private static Func<Component, bool> p2Owns;
	private static Func<bool> p2Exists;
	private static readonly Dictionary<int, bool> isBeastRange = new Dictionary<int, bool>();
	private static string scene;

	private static void Bind()
	{
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Owns = AccessTools.MethodDelegate<Func<Component, bool>>(AccessTools.Method(pt, "Owns", new[] { typeof(Component) }));
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
	}

	// A tracker under a fast travel NPC: an FSM above it has both the 'Outside Range' and the 'Open map' states.
	private static bool IsBeastRange(TrackTriggerObjects t)
	{
		// Plain trackers only: the beast also has a FrostRegion underneath, which must keep ignoring P2.
		if (t.GetType() != typeof(TrackTriggerObjects))
		{
			return false;
		}
		string now = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
		if (now != scene)
		{
			scene = now;
			isBeastRange.Clear();
		}
		int id = t.GetInstanceID();
		if (isBeastRange.TryGetValue(id, out bool yes))
		{
			return yes;
		}
		foreach (PlayMakerFSM fsm in t.GetComponentsInParent<PlayMakerFSM>(true))
		{
			bool outside = false, map = false;
			FsmState[] states = fsm != null ? fsm.FsmStates : null;
			if (states == null)
			{
				continue;
			}
			foreach (FsmState s in states)
			{
				outside |= s.Name == "Outside Range";
				map |= s.Name == "Open map";
			}
			if (outside && map)
			{
				yes = true;
				Plugin.Log.LogInfo($"[Bell beast] range '{t.name}' of '{fsm.name}' in '{now}' counts P2 too (P2 alone next to it can ask for a ride)");
				break;
			}
		}
		isBeastRange[id] = yes;
		return yes;
	}

	[HarmonyPriority(Priority.Last)]
	private static void Postfix(TrackTriggerObjects __instance, GameObject obj, ref bool __result)
	{
		try
		{
			if (!__result || obj == null || (Enabled != null && !Enabled.Value))
			{
				return;
			}
			if (p2Owns == null)
			{
				Bind();
			}
			if (!p2Exists() || !p2Owns(obj.transform) || !IsBeastRange(__instance))
			{
				return;
			}
			int bit = 1 << obj.layer;
			if ((ignoreLayers(__instance).value & bit) == bit)
			{
				return; // ignored by the game's own layer filter, as P1 would be
			}
			__result = false;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Bell beast] range: " + e.Message);
		}
	}
}
