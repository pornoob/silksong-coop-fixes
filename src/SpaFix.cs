// Balneario de la caravana de pulgas (Room_Caravan_Spa): su FSM de curación suma vida y seda solo al héroe de P1
// (la región "Spa Region" ignora el cuerpo de P2). La vida de P2 se llenaba de rebote (el mod la llena cuando P1
// llega al máximo), la seda no. Aquí: mientras P2 está dentro de un agua de balneario (SurfaceWaterRegion con
// UseSpaAnims), cada 0.6 s recibe +1 de vida y +1 de seda hasta el máximo, como P1.
using System;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class SpaFix
{
	private static Func<int> p2Health;
	private static Func<int> p2Silk;
	private static Action<int, string> setP2Health;
	private static bool ready, failed;
	private static float next;
	private static bool logged;
	private static bool stopFailed;
	private static float lastInSpa = -10f;

	private static bool Init()
	{
		if (ready || failed)
		{
			return ready;
		}
		try
		{
			Type health = AccessTools.TypeByName("SilksongCoop.CoopHealth");
			p2Health = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(health, "P2Health"));
			setP2Health = AccessTools.MethodDelegate<Action<int, string>>(AccessTools.Method(health, "SetP2HealthWhileUp"));
			p2Silk = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopSilk"), "P2Silk"));
			ready = true;
		}
		catch (Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Spa fix] setup failed, stays off: " + e.Message);
		}
		return ready;
	}

	private static string spaScene;
	private static SurfaceWaterRegion[] spas = new SurfaceWaterRegion[0];
	private static bool loggedMiss;

	// Test 1 never logged: the OverlapBoxAll check missed the spa (trigger colliders aren't always hit by queries).
	// Now: P2's water controller says she is in water, and her position is inside the bounds of a spa water region
	// of this scene (cached per scene).
	private static bool InSpa(HeroController h)
	{
		var water = h.GetComponent<HeroWaterController>();
		if (water == null || !water.IsInWater)
		{
			return false;
		}
		string scene = GameManager.instance.GetSceneNameString();
		// Rescan on a scene change and also when a cached region was destroyed: going back to the menu and loading
		// the save reloads the same scene name with new objects, and the old cache held only "null" (test 3).
		if (scene != spaScene || Array.Exists(spas, r => r == null))
		{
			spaScene = scene;
			// Test 2 logged nothing: no region had UseSpaAnims (or it isn't set the way we thought). A scene with a
			// "Spa Region" object (the heal FSM's trigger) or "Spa" in its name counts all its water as spa water.
			var all = UnityEngine.Object.FindObjectsByType<SurfaceWaterRegion>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
			bool isSpaScene = GameObject.Find("Spa Region") != null || scene.IndexOf("Spa", StringComparison.OrdinalIgnoreCase) >= 0;
			spas = Array.FindAll(all, r => r != null && (r.UseSpaAnims || isSpaScene));
			loggedMiss = false;
			Plugin.Log.LogInfo($"[Spa fix] '{scene}': {all.Length} water region(s), spa scene {isSpaScene}, {spas.Length} counted as spa ({string.Join(", ", Array.ConvertAll(all, r => r != null ? r.name + (r.UseSpaAnims ? " [spa anims]" : "") : "null"))})");
		}
		Vector3 p = h.transform.position;
		foreach (var r in spas)
		{
			if (r == null)
			{
				continue;
			}
			Bounds b = r.Bounds;
			b.Expand(new Vector3(1f, 3f, 0f));
			if (p.x >= b.min.x && p.x <= b.max.x && p.y >= b.min.y && p.y <= b.max.y)
			{
				return true;
			}
		}
		if (spas.Length > 0 && !loggedMiss)
		{
			loggedMiss = true;
			Plugin.Log.LogInfo($"[Spa fix] P2 in water at {p} but outside the spa bounds ({string.Join(", ", Array.ConvertAll(spas, r => r != null ? r.Bounds.ToString() : "null"))})");
		}
		return false;
	}

	private static PlayMakerFSM healFsm;
	private static string healScene;
	private static float nextStopLog;

	// With only P2 in the water (P1 on the wooden platform), the game's "Heal HP" FSM on "Spa Region" still healed
	// P1 and played its burst on P1: the mod counted P1 as inside. If P1 isn't really in the water, stop it.
	// The spa heal FSM acts on P1 ("Hero") while P1 is out of the water: true when it must be blocked.
	internal static bool BlockForP1(HutongGames.PlayMaker.Fsm fsm)
	{
		if (fsm == null || fsm.Name != "Heal HP" || fsm.GameObject == null || fsm.GameObject.name != "Spa Region")
		{
			return false;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		var water = p1 != null ? p1.GetComponent<HeroWaterController>() : null;
		return water == null || !water.IsInWater;
	}

	private static void StopP1Heal()
	{
		string scene = GameManager.instance.GetSceneNameString();
		// Same scene reloaded (menu -> load): the cached FSM was destroyed; "is null" is the plain reference test.
		if (scene != healScene || (!(healFsm is null) && healFsm == null))
		{
			healScene = scene;
			var region = GameObject.Find("Spa Region");
			healFsm = region != null ? PlayMakerFSM.FindFsmOnGameObject(region, "Heal HP") : null;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		if (healFsm == null || p1 == null)
		{
			return;
		}
		string st = healFsm.ActiveStateName;
		if (string.IsNullOrEmpty(st) || st == "Idle")
		{
			return;
		}
		var water = p1.GetComponent<HeroWaterController>();
		if (water != null && water.IsInWater)
		{
			return;
		}
		healFsm.SendEvent("STOP HEAL");
		if (Time.unscaledTime >= nextStopLog)
		{
			nextStopLog = Time.unscaledTime + 5f;
			Plugin.Log.LogInfo($"[Spa fix] spa heal running for P1 (state '{st}') but P1 is not in the water: STOP HEAL (now '{healFsm.ActiveStateName}')");
		}
	}

	public static void Tick()
	{
		var gm = GameManager.instance;
		var pd = PlayerData.instance;
		if (gm == null || pd == null || gm.GameState != GlobalEnums.GameState.PLAYING || Time.timeScale <= Mathf.Epsilon)
		{
			return;
		}
		// every frame, not every 0.6 s: test 1 let P1 get a silk before it ran. A failure here must not stop P2's part.
		try
		{
			StopP1Heal();
		}
		catch (Exception e)
		{
			if (!stopFailed)
			{
				stopFailed = true;
				Plugin.Log.LogWarning("[Spa fix] StopP1Heal: " + e);
			}
		}
		if (Time.unscaledTime < next)
		{
			return;
		}
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.cState.dead || !Init() || !InSpa(p2))
		{
			return;
		}
		// First silk of each soak plays the hero silk effect on P2 (the spa's own burst goes to P1's hero).
		bool effect = Time.unscaledTime - lastInSpa > 2f;
		lastInSpa = Time.unscaledTime;
		next = Time.unscaledTime + 0.6f;
		int hp = p2Health(), silk = p2Silk();
		int maxHp = Mathf.Max(1, pd.CurrentMaxHealth), maxSilk = pd.CurrentSilkMax;
		if (hp < maxHp)
		{
			setP2Health(hp + 1, "P2 in the spa");
		}
		if (silk < maxSilk && FloatFix.EnterP2 != null)
		{
			FloatFix.EnterP2();
			try
			{
				p2.AddSilk(1, effect);
			}
			finally
			{
				FloatFix.ExitP2();
			}
		}
		// The spa's flash (flashSoulGet) on P2 whenever she gets something, like the game does for P1.
		if (hp < maxHp || silk < maxSilk)
		{
			p2.GetComponent<SpriteFlash>()?.flashSoulGet();
		}
		if (!logged && (hp < maxHp || silk < maxSilk))
		{
			logged = true;
			Plugin.Log.LogInfo($"[Spa fix] P2 in the spa: health {hp}->{p2Health()}/{maxHp}, silk {silk}->{p2Silk()}/{maxSilk} (logged once)");
		}
	}
}

// The heal can run several states in one frame (Heal Start -> Heal HP? -> Heal Silk?), before any watchdog sees it:
// block its health/silk/flash/particle actions at the source while P1 is out of the water.
[HarmonyPatch]
internal static class SpaHealBlockPatch
{
	private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
	{
		yield return AccessTools.Method(typeof(HutongGames.PlayMaker.Actions.AddSilk), "OnEnter");
		yield return AccessTools.Method(typeof(HutongGames.PlayMaker.Actions.CallMethodProper), "OnEnter");
		yield return AccessTools.Method(typeof(HutongGames.PlayMaker.Actions.DoSpriteFlash), "OnEnter");
		yield return AccessTools.Method(typeof(HutongGames.PlayMaker.Actions.PlayParticleEmitter), "OnEnter");
	}

	private static float nextLog;

	private static bool Prefix(HutongGames.PlayMaker.FsmStateAction __instance)
	{
		if (!SpaFix.BlockForP1(__instance.Fsm))
		{
			return true;
		}
		if (Time.unscaledTime >= nextLog)
		{
			nextLog = Time.unscaledTime + 5f;
			Plugin.Log.LogInfo($"[Spa fix] blocked '{__instance.GetType().Name}' of the spa heal (state '{__instance.State?.Name}'): P1 is not in the water");
		}
		__instance.Finish();
		return false;
	}
}

// P2's body never drives the spa's FSMs: they act on "Hero" (= P1); P2 is healed by SpaFix.Tick. Without this,
// P2 leaving the water sent LEAVE -> STOP HEAL while P1 was still soaking, and P2 entering alone started the heal,
// splash and glows on P1. (Found by Fable's review.) Covers enter, exit and stay: the mod routes all through ShouldIgnore.
[HarmonyPatch]
internal static class SpaTriggerP2Patch
{
	private static System.Reflection.MethodBase TargetMethod()
	{
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.Patches.SceneTriggerGuard"), "ShouldIgnore");
	}

	private static bool loggedOnce;

	private static bool Prefix(Component receiver, Collider2D other, ref bool __result)
	{
		if (receiver == null || other == null || receiver.gameObject.name != "Spa Region")
		{
			return true;
		}
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		if (p2 == null || !other.transform.IsChildOf(p2.transform)) // works for inactive objects too (P2 parked in the water)
		{
			return true;
		}
		if (!loggedOnce)
		{
			loggedOnce = true;
			Plugin.Log.LogInfo("[Spa fix] P2's body kept out of the 'Spa Region' trigger (logged once)");
		}
		__result = true;
		return false;
	}
}
