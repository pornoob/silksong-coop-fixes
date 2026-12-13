// Al entrar o salir del agua, HeroWaterController manda HeroSurfaceEnter / HeroSurfaceExit por EventRegister a TODAS las FSM.
// El mod solo aísla FsmCancel, así que cuando P2 entra o sale del agua la FSM "Umbrella Float" de P1 recibe el evento,
// le quita el control y la deja congelada en el aire (se deshace al usar un poder o curarse, que cancelan la FSM).
// Aquí esos eventos, cuando los manda el agua de una jugadora, no llegan a los receptores que cuelgan de la otra.
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(HeroWaterController))]
internal static class WaterEventSender
{
	// The hero whose water controller is running EnteredWater/ExitedWater right now (null otherwise).
	internal static HeroController Sender;

	[HarmonyPrefix]
	[HarmonyPatch("EnteredWater")]
	private static void EnterPrefix(HeroWaterController __instance, out HeroController __state)
	{
		__state = Sender;
		Sender = __instance.GetComponent<HeroController>();
	}

	[HarmonyFinalizer]
	[HarmonyPatch("EnteredWater")]
	private static Exception EnterFinalizer(HeroController __state, Exception __exception)
	{
		Sender = __state;
		return __exception;
	}

	[HarmonyPrefix]
	[HarmonyPatch("ExitedWater")]
	private static void ExitPrefix(HeroWaterController __instance, out HeroController __state)
	{
		__state = Sender;
		Sender = __instance.GetComponent<HeroController>();
	}

	[HarmonyFinalizer]
	[HarmonyPatch("ExitedWater")]
	private static Exception ExitFinalizer(HeroController __state, Exception __exception)
	{
		Sender = __state;
		return __exception;
	}
}

[HarmonyPatch(typeof(EventRegister), "SendEvent", new Type[] { typeof(int), typeof(GameObject) })]
internal static class WaterEventFilter
{
	private static readonly Dictionary<int, List<EventRegister>> Registers =
		(Dictionary<int, List<EventRegister>>)AccessTools.Field(typeof(EventRegister), "_eventRegister")?.GetValue(null);

	private static Func<bool> p2Exists;
	private static Func<HeroController> p2Hero;
	private static Func<HeroController> p1Hero;
	private static bool setupFailed;
	private static readonly HashSet<string> logged = new HashSet<string>();

	private static bool Setup()
	{
		if (p2Exists != null)
		{
			return true;
		}
		if (setupFailed)
		{
			return false;
		}
		try
		{
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
			p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
			p1Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
			p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
			return true;
		}
		catch (Exception e)
		{
			setupFailed = true;
			Plugin.Log.LogWarning("[Water events] SilksongCoop internals not found; filter off: " + e.Message);
			return false;
		}
	}

	[HarmonyPriority(Priority.First)]
	private static bool Prefix(int eventNameHash, GameObject excludeGameObject)
	{
		HeroController sender = WaterEventSender.Sender;
		if (sender == null || Registers == null
			|| (eventNameHash != EventRegisterEvents.HeroSurfaceEnter && eventNameHash != EventRegisterEvents.HeroSurfaceExit)
			|| !Setup() || !p2Exists())
		{
			return true;
		}
		HeroController h2 = p2Hero();
		HeroController h1 = p1Hero();
		if (h1 == null || h2 == null)
		{
			return true;
		}
		HeroController other = sender == h2 ? h1 : (sender == h1 ? h2 : null);
		if (other == null)
		{
			return true;
		}
		if (!Registers.TryGetValue(eventNameHash, out List<EventRegister> list))
		{
			return false;
		}
		Transform otherT = other.transform;
		int kept = 0;
		foreach (EventRegister r in list.ToArray())
		{
			if (r == null || (excludeGameObject && r.gameObject == excludeGameObject))
			{
				continue;
			}
			if (r.transform.IsChildOf(otherT))
			{
				kept++;
				continue;
			}
			r.ReceiveEvent();
		}
		string name = eventNameHash == EventRegisterEvents.HeroSurfaceEnter ? "HERO SURFACE ENTER" : "HERO SURFACE EXIT";
		string key = name + (sender == h2 ? " P2" : " P1");
		if (logged.Add(key + (kept > 0 ? "" : " none")))
		{
			Plugin.Log.LogInfo($"[Water events] {name} from {(sender == h2 ? "P2" : "P1")} kept away from the other player's {kept} receiver(s) (logged once)");
		}
		return false;
	}
}
