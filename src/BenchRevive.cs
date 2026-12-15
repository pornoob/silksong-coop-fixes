// Con P1 caída, P2 revive a P1 en un banco apretando Arriba dentro de la zona del banco.
//
// El mod ya lo permite (CoopP1Down.TickBench), pero solo si P2 está a ±2.5 en x del centro (pivote) del objeto
// RestBench, que casi nunca coincide con donde uno se para; el log mostró a P2 dentro del interactuable
// 'RestBench' sin que reviviera. Aquí se usa la zona real: los interactuables en los que P2 está dentro
// (CoopInteract.inside) que tengan un RestBench. Hace lo mismo que el mod: quita el capullo, cura a P2 y
// revive a P1 al lado de P2 con toda la vida.
using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class BenchRevivePatch
{
	private static Type p1DownType;
	private static Func<bool> down;
	private static FieldInfo inside;
	private static Func<HeroActions> p2Actions;
	private static Func<HeroController> p2Hero;
	private static Action<string> cocoonRemove;
	private static MethodInfo findSpot;
	private static Action<int, string> setP2Health;
	private static MethodInfo revive;
	private static Func<float> invuln;
	private static MethodInfo isBench;
	private static MethodInfo whyCantSit, sit;
	private static FieldInfo separateBenches;

	private static MethodBase TargetMethod()
	{
		p1DownType = AccessTools.TypeByName("SilksongCoop.CoopP1Down");
		down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(p1DownType, "Down"));
		inside = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopInteract"), "inside");
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Actions = AccessTools.MethodDelegate<Func<HeroActions>>(AccessTools.PropertyGetter(pt, "Actions"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		cocoonRemove = AccessTools.MethodDelegate<Action<string>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopCocoon"), "Remove"));
		findSpot = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopPlacement"), "FindSpotNear");
		setP2Health = AccessTools.MethodDelegate<Action<int, string>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "SetP2HealthWhileUp"));
		revive = AccessTools.Method(p1DownType, "Revive");
		invuln = AccessTools.MethodDelegate<Func<float>>(AccessTools.PropertyGetter(p1DownType, "BenchInvulnSeconds"));
		// The mod's own bench test ("Bench Control" FSM up to 4 parents, or RestBenchHelper): Belltown's bench has
		// no RestBench component near its interactable, so the RestBench lookup missed it.
		isBench = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "IsBench");
		whyCantSit = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "WhyCantSit");
		sit = AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "Sit");
		separateBenches = AccessTools.Field(AccessTools.TypeByName("SilksongCoop.CoopConfig"), "SeparateBenches");
		return AccessTools.Method(p1DownType, "Tick");
	}

	private static void Prefix(out bool __state)
	{
		__state = false;
		try { __state = down(); } catch (Exception) { }
	}

	// Sits P2 at the bench with the press that revived P1, as at any bench: the mod refused the sit earlier in the
	// frame because P1 was still down. Same checks as the mod's own path (CoopInteract.Tick -> CoopBench.Sit).
	private static void SitAfterRevive(Component bench)
	{
		try
		{
			if (whyCantSit == null || sit == null || !(bench is InteractableBase ib))
			{
				return;
			}
			string why = null;
			if (separateBenches?.GetValue(null) is BepInEx.Configuration.ConfigEntry<bool> sep && !sep.Value)
			{
				why = "SeparateBenches is off (shared sit)";
			}
			else if (isBench == null || !(bool)isBench.Invoke(null, new object[] { ib }))
			{
				why = "the mod doesn't see it as a bench";
			}
			else if (!ib.isActiveAndEnabled || ib.IsDisabled || ib.IsBlocked)
			{
				why = "the bench can't be used now";
			}
			else
			{
				why = (string)whyCantSit.Invoke(null, null);
			}
			if (why == null)
			{
				sit.Invoke(null, new object[] { ib });
			}
			else
			{
				Plugin.Log.LogInfo("[Bench revive] P2 doesn't sit after the revive: " + why);
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Bench revive] sitting P2 after the revive failed: " + e);
		}
	}

	private static void Postfix(bool __state)
	{
		try
		{
			if (!down())
			{
				// The mod's own bench revive (P2 near the bench's pivot) ran inside this Tick: same press, P2 sits too.
				HeroActions pa = __state ? p2Actions() : null;
				if (pa != null && pa.Up.WasPressed)
				{
					foreach (object o in (IEnumerable)inside.GetValue(null))
					{
						if (o is InteractableBase ib && isBench != null && (bool)isBench.Invoke(null, new object[] { ib }))
						{
							SitAfterRevive(ib);
							break;
						}
					}
				}
				return;
			}
			HeroActions a = p2Actions();
			HeroController p1 = HeroController.UnsafeInstance;
			HeroController p2 = p2Hero();
			if (a == null || p1 == null || p2 == null || !(a.Up.WasPressed || a.Down.WasPressed))
			{
				return;
			}
			if (!(down()))
			{
				return;
			}
			Component bench = null;
			var seen = new System.Collections.Generic.List<string>();
			foreach (object o in (IEnumerable)inside.GetValue(null))
			{
				var c = o as Component;
				if (c == null)
				{
					continue;
				}
				seen.Add(c.name);
				bool yes = isBench != null && (bool)isBench.Invoke(null, new object[] { c });
				if (!yes)
				{
					var rb = c.GetComponentInParent<RestBench>(true) ?? c.GetComponentInChildren<RestBench>(true);
					yes = rb != null && rb.GetComponentInParent<HeroController>(true) == null;
				}
				if (yes)
				{
					bench = c;
					break;
				}
			}
			if (bench == null)
			{
				if (seen.Count > 0)
				{
					Plugin.Log.LogDebug($"[Bench revive] P2 pressed Up/Down with P1 down, inside [{string.Join(", ", seen)}]: none is a bench");
				}
				return;
			}
			cocoonRemove("P2 rested at a bench");
			object[] args = { p2, p2.cState.facingRight ? 1 : -1, true, null };
			var at = (Vector3)findSpot.Invoke(null, args);
			setP2Health(int.MaxValue, "P2 rested at a bench");
			revive.Invoke(null, new object[] { p1, at, int.MaxValue, invuln(), "P2 rested at a bench" });
			Plugin.Log.LogInfo($"[Bench revive] P2 pressed Up inside bench '{bench.name}' while P1 was down: P1 back next to P2 at {at} ({args[3]})");
			SitAfterRevive(bench);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Bench revive] failed: " + e);
		}
	}
}
