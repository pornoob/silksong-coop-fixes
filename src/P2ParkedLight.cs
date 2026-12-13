// Al cambiar de sala el mod aparca a P2 (oculta) 1-2 s. Mientras tanto no refleja la luz de P1 en la HeroLight de P2
// (CoopLights.MirrorHeroLight sale si PlayerTwo.Parked), así que la HeroLight de P2 hace su propio fundido de entrada y
// se ve como un "aura" que crece en la posición de P2; al desaparcar, el reflejo la atenúa por cercanía y se apaga.
// Aquí la HeroLight de P2 se mantiene apagada mientras P2 está aparcada.
using System;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class P2ParkedLight
{
	private static Func<bool> parked;
	private static bool failed, logged;

	public static void LateTick()
	{
		if (failed || !Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		if (parked == null)
		{
			try
			{
				parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			}
			catch (Exception e)
			{
				failed = true;
				Plugin.Log.LogWarning("[Parked light] PlayerTwo.Parked not found: " + e.Message);
				return;
			}
		}
		if (!parked())
		{
			return;
		}
		HeroController h2 = Coop.P2Hero();
		Transform light = h2 != null ? h2.transform.Find("HeroLight") : null;
		SpriteRenderer sr = light != null ? light.GetComponent<SpriteRenderer>() : null;
		if (sr != null && sr.enabled)
		{
			sr.enabled = false;
			if (!logged)
			{
				logged = true;
				Plugin.Log.LogInfo("[Parked light] P2's HeroLight kept off while P2 is parked (logged once)");
			}
		}
	}
}
