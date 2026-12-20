// Seda de objetos del mundo para quien los golpea.
//
// Carretes de hilo (ThreadSpinner), plantas atrapaseda (SilkcatcherPlant) y algunos rompibles dan seda a
// HeroController.instance o a un héroe guardado en Start: fuera del contexto de P2 eso es P1, aunque golpeara P2.
// Aquí se anota quién golpeó (el dueño del Source del golpe) y, si fue P2, la seda que llega a P1 se le da a P2
// (en su contexto). La seda con retraso del carrete de hilo se empareja con el golpe por una ficha con caducidad.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class SilkToHitter
{
	internal static ConfigEntry<bool> Enabled;

	// Hero whose attack is inside one of the patched Hit methods right now (null outside them).
	internal static HeroController current;
	internal static UnityEngine.Object currentObject;
	internal static bool redirecting;

	// One token per ThreadSpinner hit that started its delayed AddSilk, in hit order (both heroes, so P1's own
	// delayed silk can't eat P2's token). Only grows on a hit; no per-frame work.
	internal struct Token
	{
		public bool P2;
		public int Amount;
		public float NotBefore;
		public float Expires;
		public string Source;
	}
	internal static readonly List<Token> tokens = new List<Token>();

	private static bool looked;
	private static Func<GameObject, HeroController> ownerOf;
	private static Func<bool> p2Parked, p2Down;

	private static void Look()
	{
		if (looked)
		{
			return;
		}
		looked = true;
		try
		{
			// Knows P2's spawned attacks (tools, projectiles) too; returns P2 or null.
			ownerOf = AccessTools.MethodDelegate<Func<GameObject, HeroController>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopCombat"), "OwnerOf", new Type[] { typeof(GameObject) }));
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Silk] SilksongCoop.CoopCombat.OwnerOf not found, using the attack's parent hero only: " + e.Message);
		}
		try
		{
			p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Parked"));
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Silk] P2 parked/down flags not found, treated as usable: " + e.Message);
		}
	}

	internal static bool Active()
	{
		return Enabled != null && Enabled.Value && Coop.Bind() && Coop.P2Exists();
	}

	internal static HeroController HitterOf(GameObject source)
	{
		if (source == null)
		{
			return null;
		}
		Look();
		HeroController h = null;
		try
		{
			h = ownerOf?.Invoke(source);
		}
		catch
		{
		}
		return h != null ? h : source.GetComponentInParent<HeroController>();
	}

	internal static bool P2Usable(HeroController p2)
	{
		Look();
		return p2 != null && p2.gameObject.activeInHierarchy && !p2.cState.dead && !p2.cState.hazardDeath
			&& (p2Parked == null || !p2Parked()) && (p2Down == null || !p2Down());
	}

	internal static void PushToken(bool p2, int amount, float delay, string source)
	{
		float now = Time.time;
		tokens.Add(new Token
		{
			P2 = p2,
			Amount = amount,
			NotBefore = now + Mathf.Max(0f, delay) - 0.05f,
			Expires = now + Mathf.Max(0f, delay) + 0.5f,
			Source = source,
		});
	}

	// Drops expired tokens; takes the oldest due token for this amount. True if one was taken.
	internal static bool TakeToken(int amount, out Token token)
	{
		token = default;
		if (tokens.Count == 0)
		{
			return false;
		}
		float now = Time.time;
		for (int i = tokens.Count - 1; i >= 0; i--)
		{
			if (tokens[i].Expires < now)
			{
				tokens.RemoveAt(i);
			}
		}
		for (int i = 0; i < tokens.Count; i++)
		{
			if (tokens[i].Amount == amount && tokens[i].NotBefore <= now)
			{
				token = tokens[i];
				tokens.RemoveAt(i);
				return true;
			}
		}
		return false;
	}
}

// Hitter attribution around the Hit of the world objects that give silk.
[HarmonyPatch]
internal static class SilkHitterPatch
{
	internal struct State
	{
		public bool Set;
		public HeroController Prev;
		public UnityEngine.Object PrevObject;
		public int HitsBefore;
	}

	private static AccessTools.FieldRef<ThreadSpinner, int> spinnerHits, spinnerSilk;
	private static AccessTools.FieldRef<ThreadSpinner, float> spinnerDelay;
	private static FieldInfo spinnerStages;

	private static IEnumerable<MethodBase> TargetMethods()
	{
		try
		{
			spinnerHits = AccessTools.FieldRefAccess<ThreadSpinner, int>("hits");
			spinnerSilk = AccessTools.FieldRefAccess<ThreadSpinner, int>("addSilkPerHit");
			spinnerDelay = AccessTools.FieldRefAccess<ThreadSpinner, float>("addSilkDelay");
			spinnerStages = AccessTools.Field(typeof(ThreadSpinner), "hitStageScales");
		}
		catch (Exception e)
		{
			spinnerHits = null;
			Plugin.Log.LogWarning("[Silk] ThreadSpinner fields not found; its delayed silk stays with P1: " + e.Message);
		}
		Type[] args = { typeof(HitInstance) };
		foreach (Type t in new Type[] { typeof(ThreadSpinner), typeof(Breakable), typeof(SilkcatcherPlant), typeof(BreakableHolder) })
		{
			MethodInfo m = AccessTools.Method(t, "Hit", args);
			if (m == null || m.DeclaringType != t)
			{
				Plugin.Log.LogWarning("[Silk] " + t.Name + ".Hit(HitInstance) not found; silk from it is not redirected");
				continue;
			}
			yield return m;
		}
	}

	private static void Prefix(object __instance, HitInstance damageInstance, out SilkHitterPatch.State __state)
	{
		__state = default;
		if (!SilkToHitter.Active())
		{
			return;
		}
		__state.Set = true;
		__state.Prev = SilkToHitter.current;
		__state.PrevObject = SilkToHitter.currentObject;
		SilkToHitter.current = SilkToHitter.HitterOf(damageInstance.Source);
		SilkToHitter.currentObject = __instance as UnityEngine.Object;
		if (spinnerHits != null && __instance is ThreadSpinner ts)
		{
			__state.HitsBefore = spinnerHits(ts);
		}
	}

	private static void Postfix(object __instance, SilkHitterPatch.State __state)
	{
		if (!__state.Set || spinnerHits == null || !(__instance is ThreadSpinner ts) || SilkToHitter.current == null)
		{
			return;
		}
		// ThreadSpinner.Hit starts AddSilkDelayed exactly when it advances 'hits' from a value <= hitStageScales.Length.
		int stages = (spinnerStages?.GetValue(ts) as Array)?.Length ?? -1;
		if (spinnerHits(ts) == __state.HitsBefore + 1 && __state.HitsBefore <= stages)
		{
			bool byP2 = SilkToHitter.current == Coop.P2Hero();
			SilkToHitter.PushToken(byP2, spinnerSilk(ts), spinnerDelay(ts), byP2 ? ts.name : null);
		}
	}

	private static Exception Finalizer(SilkHitterPatch.State __state, Exception __exception)
	{
		if (__state.Set)
		{
			SilkToHitter.current = __state.Prev;
			SilkToHitter.currentObject = __state.PrevObject;
		}
		return __exception;
	}
}

// The full overload: the 2- and 3-argument ones only forward here (and are small enough to be inlined).
// The base mod's HeroSilkContextPatches also patches it; its prefix only acts on P2's instance outside P2 context,
// and our redirected call already runs in P2 context, so the two don't interfere.
[HarmonyPatch(typeof(HeroController), "AddSilk", new Type[] { typeof(int), typeof(bool), typeof(SilkSpool.SilkAddSource), typeof(bool) })]
internal static class SilkToHitterAddPatch
{
	private static bool Prefix(HeroController __instance, int amount, bool heroEffect, SilkSpool.SilkAddSource source, bool forceCanBindEffect)
	{
		if (SilkToHitter.redirecting || !SilkToHitter.Active())
		{
			return true;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || ReferenceEquals(__instance, p2))
		{
			return true;
		}
		HeroController p1 = Coop.P1Hero();
		if (p1 != null && !ReferenceEquals(__instance, p1))
		{
			return true;
		}
		string from;
		if (SilkToHitter.current == p2)
		{
			// Inside a hit by P2. Also in P2 context (SilkcatcherPlant keeps P1 from its Start): P1's instance would
			// put the silk in P2's swapped data but flash P1 and reset P1's regen.
			UnityEngine.Object o = SilkToHitter.currentObject;
			from = o != null ? o.name : "hit object";
		}
		else if (heroEffect && SilkToHitter.current == null && !Coop.InP2() && SilkToHitter.TakeToken(amount, out SilkToHitter.Token token))
		{
			if (!token.P2)
			{
				return true;
			}
			from = token.Source ?? "delayed source";
		}
		else
		{
			return true;
		}
		if (!SilkToHitter.P2Usable(p2))
		{
			return true;
		}
		Plugin.Log.LogInfo($"[Silk] {amount} silk from '{from}' goes to P2 (her attack hit it)");
		GiveToP2(p2, amount, heroEffect, source, forceCanBindEffect);
		return false;
	}

	// Separate method so the lambda's closure is only allocated on a redirect, not on every AddSilk.
	private static void GiveToP2(HeroController p2, int amount, bool heroEffect, SilkSpool.SilkAddSource source, bool forceCanBindEffect)
	{
		SilkToHitter.redirecting = true;
		try
		{
			Coop.RunAs(p2, () => p2.AddSilk(amount, heroEffect, source, forceCanBindEffect));
		}
		finally
		{
			SilkToHitter.redirecting = false;
		}
	}
}
