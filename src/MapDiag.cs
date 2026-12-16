// Solo diagnóstico: una jugadora (probablemente P2) no podía abrir ni el mapa rápido ni el inventario estando quieta,
// hasta cambiar de sala. El juego lo decide en HeroController.CanOpenInventory() y CanQuickMap(bool). Aquí se miran
// sus resultados: si dan false por una causa "pegajosa" (RespawningHero, bloqueo de entrada, disablePause,
// disableInventory; en el inventario también BlockingInteractable y GenericMessageCanvas) durante 1 s seguido, se
// registra "[Map diag]" con el estado (como mucho cada 5 s por heroína y método), y cuando vuelve a poder, cuánto duró.
// Los false normales (en el aire, atacando...) no se registran. No cambia ningún resultado.
// Solo con [Debug] MapLog encendido al arrancar el juego: si no, los parches ni se aplican (Prepare).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class MapDiag
{
	internal static ConfigEntry<bool> On; // [Debug] MapLog

	// Prepare of both patches: runs when Plugin.Awake patches, after On is bound.
	internal static bool Wanted() => On != null && On.Value;

	private sealed class State
	{
		public float since;     // first frame with a sticky cause, in this streak
		public float nextLog;
		public bool logged;
	}

	// [0] quick map, [1] inventory
	private static readonly Dictionary<HeroController, State>[] states =
	{
		new Dictionary<HeroController, State>(),
		new Dictionary<HeroController, State>(),
	};

	private static readonly AccessTools.FieldRef<HeroController, HashSet<object>> Blockers = MakeBlockers();
	private static bool warned;

	private static AccessTools.FieldRef<HeroController, HashSet<object>> MakeBlockers()
	{
		try
		{
			return AccessTools.FieldRefAccess<HeroController, HashSet<object>>("inputBlockers");
		}
		catch
		{
			return null;
		}
	}

	internal static void After(HeroController h, bool result, bool inventory)
	{
		try
		{
			Check(h, result, inventory);
		}
		catch (Exception e)
		{
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Map diag] diagnostic failed, it stays quiet from now on: " + e);
			}
		}
	}

	private static void Check(HeroController h, bool result, bool inventory)
	{
		if (warned || (object)h == null || !On.Value)
		{
			return;
		}
		Dictionary<HeroController, State> dict = states[inventory ? 1 : 0];
		string what = inventory ? "inventory" : "quick map";
		if (result)
		{
			if (dict.Count > 0 && dict.TryGetValue(h, out State done))
			{
				dict.Remove(h);
				if (done.logged)
				{
					Plugin.Log.LogInfo($"[Map diag] P{Who(h)} can open the {what} again (blocked for {Time.unscaledTime - done.since:0.0} s)");
				}
			}
			return;
		}
		GameManager gm = GameManager.UnsafeInstance;
		PlayerData pd = PlayerData.instance;
		bool respawning = gm != null && gm.RespawningHero;
		bool blocked = h.IsInputBlocked();
		bool disablePause = pd != null && pd.disablePause;
		bool disableInventory = pd != null && pd.disableInventory;
		bool interactable = inventory && InteractManager.BlockingInteractable != null;
		bool message = inventory && GenericMessageCanvas.IsActive;
		if (!respawning && !blocked && !disablePause && !disableInventory && !interactable && !message)
		{
			if (dict.Count > 0)
			{
				dict.Remove(h);
			}
			return;
		}
		float now = Time.unscaledTime;
		if (!dict.TryGetValue(h, out State s))
		{
			PurgeDestroyed(dict);
			dict[h] = new State { since = now };
			return;
		}
		if (now - s.since < 1f || now < s.nextLog)
		{
			return;
		}
		s.nextLog = now + 5f;
		s.logged = true;

		var causes = new List<string>();
		if (respawning) causes.Add("RespawningHero");
		if (blocked) causes.Add("input blocked");
		if (disablePause) causes.Add("disablePause");
		if (disableInventory) causes.Add("disableInventory");
		if (interactable) causes.Add("BlockingInteractable");
		if (message) causes.Add("GenericMessageCanvas");

		var sb = new StringBuilder();
		sb.Append($"[Map diag] P{Who(h)} can't open the {what} for {now - s.since:0.0}s: {string.Join(", ", causes)}");
		sb.Append($"; focus {CameraFocus.Focus}, disablePause {disablePause}, disableInventory {disableInventory}, atBench {(pd != null ? pd.atBench.ToString() : "?")}");
		sb.Append($", RespawningHero {respawning}, paused {(gm != null ? gm.isPaused.ToString() : "?")}, game {(gm != null ? gm.GameState.ToString() : "?")}");
		sb.Append(", blockers [").Append(DescribeBlockers(h)).Append(']');
		if (blocked && CheatManager.IsOpen)
		{
			sb.Append(" (CheatManager open)");
		}
		InteractableBase bi = InteractManager.BlockingInteractable;
		sb.Append(", BlockingInteractable ").Append(bi != null ? $"'{bi.name}' ({bi.GetType().Name})" : "none");
		sb.Append($", GenericMessageCanvas {GenericMessageCanvas.IsActive}, hero_state {h.hero_state}, controlReqlinquished {h.controlReqlinquished}");
		var cs = new List<string>();
		HeroControllerStates c = h.cState;
		if (c != null)
		{
			if (c.recoiling) cs.Add("recoiling");
			if (c.transitioning) cs.Add("transitioning");
			if (c.hazardDeath) cs.Add("hazardDeath");
			if (c.hazardRespawning) cs.Add("hazardRespawning");
			if (c.isInCutsceneMovement) cs.Add("isInCutsceneMovement");
			if (c.onGround) cs.Add("onGround");
		}
		sb.Append(", cState [").Append(string.Join(", ", cs)).Append(']');
		Plugin.Log.LogInfo(sb.ToString());
	}

	private static int Who(HeroController h)
	{
		try
		{
			if (Coop.Bind() && Coop.P2Exists != null && Coop.P2Exists())
			{
				HeroController p2 = Coop.P2Hero();
				if (p2 != null && p2 == h)
				{
					return 2;
				}
			}
		}
		catch
		{
		}
		return 1;
	}

	private static string DescribeBlockers(HeroController h)
	{
		HashSet<object> set = Blockers != null ? Blockers(h) : null;
		if (set == null)
		{
			return "?";
		}
		var parts = new List<string>();
		foreach (object b in set)
		{
			if (b is UnityEngine.Object o)
			{
				parts.Add(o != null ? $"'{o.name}' ({o.GetType().Name})" : $"destroyed {b.GetType().Name}");
			}
			else
			{
				parts.Add(b == null ? "null" : $"{b.GetType().FullName} '{b}'");
			}
		}
		return string.Join(", ", parts);
	}

	// Heroes destroyed with a scene change leave dead keys; drop them when a new entry is added (rare).
	private static void PurgeDestroyed(Dictionary<HeroController, State> dict)
	{
		if (dict.Count == 0)
		{
			return;
		}
		List<HeroController> dead = null;
		foreach (HeroController k in dict.Keys)
		{
			if (k == null)
			{
				(dead ??= new List<HeroController>()).Add(k);
			}
		}
		if (dead != null)
		{
			foreach (HeroController k in dead)
			{
				dict.Remove(k);
			}
		}
	}
}

[HarmonyPatch(typeof(HeroController), nameof(HeroController.CanOpenInventory))]
internal static class MapDiagInventoryPatch
{
	private static bool Prepare() => MapDiag.Wanted();

	private static void Postfix(HeroController __instance, bool __result) => MapDiag.After(__instance, __result, true);
}

[HarmonyPatch]
internal static class MapDiagQuickMapPatch
{
	private static bool Prepare() => MapDiag.Wanted();

	private static MethodBase TargetMethod() => AccessTools.Method(typeof(HeroController), "CanQuickMap", new[] { typeof(bool) });

	private static void Postfix(HeroController __instance, bool __result) => MapDiag.After(__instance, __result, false);
}
