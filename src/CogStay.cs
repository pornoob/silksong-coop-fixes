// Engranajes/aspas (CogMultiHitter, 'Cog Damager'): el juego solo mira el momento en que la heroína ENTRA al
// trigger. Si ese instante se pierde para P2 (entra durante el segundo de espera tras otro golpe de engranaje, con
// la caja apagada, recién devuelta junto a P1...), puede quedarse dentro del aspa sin recibir daño nunca. Aquí, si
// la caja de P2 lleva un rato solapada con un engranaje y el juego no la tocó, se repite el toque del propio juego.
// Log: [Cog stay], con el motivo cuando el juego lo rechaza.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class CogStay
{
	internal static ConfigEntry<bool> Enabled;

	private const float StayBeforeTouch = 0.25f;   // inside this long with no touch from the game
	private const float AfterAnyTouch = 0.8f;      // the game's own hit takes 0.55 s
	private const float RetryEvery = 1.2f;
	private const float AfterHit = 1.5f;           // extra wait after a touch the game took

	private sealed class Entry
	{
		public CogMultiHitter Cog;
		public Collider2D[] Cols;
		public float Stay, LastTouch = -10f, LastForced = -10f;
		public bool RefusedLogged;
	}

	private static readonly List<Entry> cogs = new List<Entry>();
	private static AccessTools.FieldRef<CogMultiHitter, double> canDamageTime;
	private static AccessTools.FieldRef<CogMultiHitter, HeroController> damagingHc;
	private static MethodInfo trigger;
	private static Func<bool> p2Down, p2Parked;
	private static bool looked, broken, warned;
	private static HeroController boxOwner;
	private static Collider2D box;
	private static int logs;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.DeclaredMethod(typeof(CogMultiHitter), "Awake");
		yield return AccessTools.DeclaredMethod(typeof(CogMultiHitter), "OnTriggerEnter2D");
	}

	private static void Postfix(CogMultiHitter __instance, MethodBase __originalMethod, object[] __args)
	{
		try
		{
			if (__originalMethod.Name == "Awake")
			{
				cogs.Add(new Entry { Cog = __instance });
				return;
			}
			if (__args.Length > 0 && __args[0] is Collider2D c && c != null && c.gameObject.layer == 20)
			{
				for (int i = 0; i < cogs.Count; i++)
				{
					if (cogs[i].Cog == __instance)
					{
						cogs[i].LastTouch = Time.time;
						break;
					}
				}
			}
		}
		catch (Exception e)
		{
			Warn(e);
		}
	}

	private static bool Look()
	{
		if (looked)
		{
			return !broken;
		}
		looked = true;
		try
		{
			canDamageTime = AccessTools.FieldRefAccess<CogMultiHitter, double>("canDamageTime");
			damagingHc = AccessTools.FieldRefAccess<CogMultiHitter, HeroController>("damagingHc");
			trigger = AccessTools.DeclaredMethod(typeof(CogMultiHitter), "OnTriggerEnter2D");
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			broken = trigger == null;
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Cog stay] internals not found, off: " + e.Message);
		}
		return !broken;
	}

	private static Collider2D BoxOf(HeroController p2)
	{
		if ((object)boxOwner != p2 || box == null)
		{
			boxOwner = p2;
			HeroBox hb = p2.GetComponentInChildren<HeroBox>(true);
			box = hb != null ? hb.GetComponent<Collider2D>() : null;
		}
		return box;
	}

	internal static void Tick()
	{
		if (cogs.Count == 0)
		{
			return;
		}
		try
		{
			for (int i = cogs.Count - 1; i >= 0; i--)
			{
				if (cogs[i].Cog == null)
				{
					cogs.RemoveAt(i);
				}
			}
			if (cogs.Count == 0 || Enabled == null || !Enabled.Value || !Coop.Bind() || !Coop.P2Exists() || !Look())
			{
				return;
			}
			HeroController p2 = Coop.P2Hero();
			bool can = p2 != null && p2.gameObject.activeInHierarchy && !p2Parked() && !p2Down() && !p2.cState.dead
				&& !p2.cState.hazardDeath && !p2.cState.hazardRespawning && !p2.cState.transitioning;
			Collider2D b = can ? BoxOf(p2) : null;
			can = b != null && b.enabled && b.gameObject.activeInHierarchy && b.gameObject.layer == 20;
			float now = Time.time;
			for (int i = 0; i < cogs.Count; i++)
			{
				Entry e = cogs[i];
				if (!can || !e.Cog.isActiveAndEnabled || !Overlaps(e, b))
				{
					e.Stay = 0f;
					e.RefusedLogged = false;
					continue;
				}
				e.Stay += Time.deltaTime;
				if (e.Stay < StayBeforeTouch || now - e.LastTouch < AfterAnyTouch || now - e.LastForced < RetryEvery
					|| Time.timeAsDouble < canDamageTime(e.Cog))
				{
					continue;
				}
				e.LastForced = now;
				bool log = logs < 60;
				if (log)
				{
					logs++;
					Plugin.Log.LogInfo($"[Cog stay] P2's box has been inside '{e.Cog.name}' for {e.Stay:0.00}s and the game never touched her (last touch of this cog {now - e.LastTouch:0.0}s ago; P2 at ({p2.transform.position.x:0.0}, {p2.transform.position.y:0.0}), in position {p2.isHeroInPosition}, invulnerable {p2.cState.invulnerable}): touching it now");
				}
				trigger.Invoke(e.Cog, new object[] { b });
				if ((object)damagingHc(e.Cog) == p2)
				{
					// Taken: leave the mod time to take P2 away before looking at this cog again.
					e.LastForced = now + AfterHit;
				}
				else if (!e.RefusedLogged)
				{
					e.RefusedLogged = true;
					LogRefused(e.Cog, p2);
				}
			}
		}
		catch (Exception e)
		{
			Warn(e);
		}
	}

	// Own method: the lambda's closure must not be allocated on every Tick.
	private static void LogRefused(CogMultiHitter cog, HeroController p2)
	{
		bool inv = false;
		Coop.RunAs(p2, () => inv = p2.playerData.isInvincible);
		Plugin.Log.LogInfo($"[Cog stay] '{cog.name}' refused the touch: P2 in position {p2.isHeroInPosition}, playerData.isInvincible {inv}, can damage in {canDamageTime(cog) - Time.timeAsDouble:0.00}s");
	}

	private static bool Overlaps(Entry e, Collider2D b)
	{
		if (e.Cols == null)
		{
			e.Cols = e.Cog.GetComponents<Collider2D>();
			int triggers = 0;
			for (int i = 0; i < e.Cols.Length; i++)
			{
				if (e.Cols[i] != null && e.Cols[i].isTrigger) triggers++;
			}
			if (triggers == 0)
			{
				// OnTriggerEnter2D also reaches the component from child colliders under its Rigidbody2D.
				e.Cols = e.Cog.GetComponentsInChildren<Collider2D>(true);
				if (logs < 60)
				{
					logs++;
					Plugin.Log.LogInfo($"[Cog stay] '{e.Cog.name}' has no trigger collider of its own: using its {e.Cols.Length} child collider(s)");
				}
			}
		}
		for (int i = 0; i < e.Cols.Length; i++)
		{
			Collider2D c = e.Cols[i];
			if (c == null || !c.enabled || !c.isTrigger || !c.gameObject.activeInHierarchy)
			{
				continue;
			}
			ColliderDistance2D d = c.Distance(b);
			if (d.isValid && d.isOverlapped)
			{
				return true;
			}
		}
		return false;
	}

	private static void Warn(Exception e)
	{
		if (warned) return;
		warned = true;
		Plugin.Log.LogWarning("[Cog stay] failed (warned once): " + e);
	}
}
