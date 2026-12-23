// "Entintada" (Inked, DLC Sea of Sorrow) que no se quitaba nunca en una de las dos.
//
// Un golpe de tinta (HeroController.AddInkHit) pinta a la heroína de negro (spriteFlash.ExtraMixAmount = 1), le prende
// las gotas ('inkedEffectPrefab') y arranca UN temporizador compartido en StatusVignette.AddTempStatus(Inked, onEnd,
// onUpdate). Ese temporizador guarda solo los avisos de la ÚLTIMA heroína entintada: si P2 recibe tinta mientras P1
// sigue entintada (o al revés), el temporizador de la primera se corta y sus OnInkUpdate/OnInkEnded no llegan nunca:
// queda negra y goteando para siempre (ni la banca ni cambiar de sala lo quitan; solo volver al menú).
//
// Aquí: (1) los avisos del temporizador de tinta van a TODAS las heroínas entintadas, no solo a la última;
// (2) un vigilante limpia a la heroína que siga negra sin que el temporizador de tinta esté corriendo (también cubre
// el temporizador muerto porque el StatusVignette se apagó o cambió de instancia). Log: [Ink].
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch(typeof(StatusVignette), nameof(StatusVignette.AddTempStatus))]
internal static class InkFix
{
	internal static ConfigEntry<bool> Enabled;

	private const int Inked = (int)StatusVignette.TempStatusTypes.Inked;
	private const float StaleSeconds = 3f; // the timer ticks every frame, paused or not
	private const float ClearAfter = 1f;

	private static readonly List<HeroController> inked = new List<HeroController>();
	private static readonly Action endAll = EndAll;
	private static readonly Action<float> updateAll = UpdateAll;
	private static Action<HeroController> end;
	private static Action<HeroController, float> update;
	private static Func<StatusVignette> instance;
	private static AccessTools.FieldRef<StatusVignette, bool[]> current;
	private static bool bound, failed, loggedShare;
	private static float lastUpdate = -1f;
	private static float nextCheck;
	private static float p1Since = -1f, p2Since = -1f;

	private static bool Bind()
	{
		if (bound) return true;
		if (failed) return false;
		try
		{
			end = AccessTools.MethodDelegate<Action<HeroController>>(AccessTools.DeclaredMethod(typeof(HeroController), "OnInkEnded"));
			update = AccessTools.MethodDelegate<Action<HeroController, float>>(AccessTools.DeclaredMethod(typeof(HeroController), "OnInkUpdate"));
			instance = AccessTools.MethodDelegate<Func<StatusVignette>>(AccessTools.DeclaredMethod(typeof(StatusVignette), "GetInstance"));
			current = AccessTools.FieldRefAccess<StatusVignette, bool[]>("currentTempStatuses");
			bound = true;
			return true;
		}
		catch (Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Ink] game internals not found, fix off: " + e.Message);
			return false;
		}
	}

	private static string Who(HeroController h) =>
		Coop.Bind() && Coop.P2Exists() && h == Coop.P2Hero() ? "P2" : "P1";

	// The ink timer is being (re)started for one hero: keep every inked hero on it.
	private static void Prefix(StatusVignette.TempStatusTypes status, ref Action onEnd, ref Action<float> onUpdate)
	{
		try
		{
			if ((int)status != Inked || Enabled == null || !Enabled.Value || !Bind())
			{
				return;
			}
			inked.RemoveAll(x => x == null);
			HeroController h = onEnd != null ? onEnd.Target as HeroController : null;
			if (h == null)
			{
				// Ink restarted with no hero behind it (an FSM's AddTempStatusVignette): the inked heroes stay on the timer.
				if (onEnd == null && onUpdate == null && inked.Count > 0)
				{
					lastUpdate = Time.unscaledTime;
					onEnd = endAll;
					onUpdate = updateAll;
				}
				return;
			}
			if (!inked.Contains(h))
			{
				inked.Add(h);
			}
			if (inked.Count > 1 && !loggedShare)
			{
				loggedShare = true;
				Plugin.Log.LogInfo($"[Ink] {Who(h)} inked while the other hero still is: the ink timer now ends for both (logged once)");
			}
			lastUpdate = Time.unscaledTime;
			onEnd = endAll;
			onUpdate = updateAll;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Ink] " + e.Message);
		}
	}

	private static void UpdateAll(float t)
	{
		lastUpdate = Time.unscaledTime;
		for (int i = inked.Count - 1; i >= 0; i--)
		{
			HeroController h = inked[i];
			if (h == null)
			{
				inked.RemoveAt(i);
				continue;
			}
			update(h, t);
		}
	}

	private static void EndAll()
	{
		for (int i = inked.Count - 1; i >= 0; i--)
		{
			HeroController h = inked[i];
			if (h != null)
			{
				end(h);
			}
		}
		inked.Clear();
	}

	private static bool TimerRunning()
	{
		// Heroes on the timer: it runs while its callbacks keep arriving (whichever vignette instance holds it);
		// they stop when the timer is killed with its object.
		if (inked.Count > 0)
		{
			return Time.unscaledTime - lastUpdate <= StaleSeconds;
		}
		StatusVignette sv = instance();
		if (sv == null)
		{
			return false;
		}
		bool[] flags = current(sv);
		return flags != null && flags.Length > Inked && flags[Inked];
	}

	// A hero still black from ink with no ink timer running (or not on it): clear her like the timer's end would.
	internal static void Tick()
	{
		if (Enabled == null || !Enabled.Value || Time.unscaledTime < nextCheck)
		{
			return;
		}
		nextCheck = Time.unscaledTime + 0.5f;
		if (!Bind() || !Coop.Bind())
		{
			return;
		}
		bool running = TimerRunning();
		Check(Coop.P1Hero(), "P1", running, ref p1Since);
		Check(Coop.P2Exists() ? Coop.P2Hero() : null, "P2", running, ref p2Since);
	}

	private static void Check(HeroController h, string who, bool running, ref float since)
	{
		SpriteFlash flash = h != null ? h.SpriteFlash : null;
		Color c = flash != null ? flash.ExtraMixColor : Color.clear;
		bool black = flash != null && flash.ExtraMixAmount > 0.01f && c.a > 0.01f && c.r < 0.01f && c.g < 0.01f && c.b < 0.01f;
		if (!black || (running && (inked.Count == 0 || inked.Contains(h))))
		{
			since = -1f;
			return;
		}
		if (since < 0f)
		{
			since = Time.unscaledTime;
			return;
		}
		if (Time.unscaledTime - since < ClearAfter)
		{
			return;
		}
		since = -1f;
		float amount = flash.ExtraMixAmount;
		inked.Remove(h);
		end(h);
		Plugin.Log.LogInfo($"[Ink] {who} was still inked (black {amount:0.00}) with {(running ? "the ink timer running for the other hero only" : "no ink timer running")}: cleared");
	}
}
