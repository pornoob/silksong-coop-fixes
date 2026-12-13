// Cuando un enemigo que agarra (p. ej. Dustroach) tiene a P2 y deja de soltarla (murió, o su FSM volvió a 'Idle'
// porque P1 cayó a mitad del agarre), el mod libera a P2 al cumplirse 12 s o al desaparecer el enemigo, pero su
// Unstick solo devuelve el control: P2 sigue invisible (MeshRenderer apagado), invencible (PlayerData.isInvincible),
// sin gravedad y con 'Roar and Wound States' en 'Hero Grab'. Para jugar parece que P2 "desapareció".
// Aquí, en esos dos casos, se usa el reinicio completo del propio mod (ResetForEntry, el mismo de cuando P2 vuelve
// de estar aparcada) y además se quita la invencibilidad y se devuelve la gravedad.
using System;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class GrabUnstickPatch
{
	private static Action<HeroController, HeroController> resetForEntry;
	private static Func<HeroController> p1;
	private static Func<HeroController> p2;
	private static Func<bool> p2Exists;
	private static Func<bool> p2Parked;
	private static Action enterP2;
	private static Action exitP2;

	private static System.Reflection.MethodBase TargetMethod()
	{
		Type spawner = AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner");
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		Type ctx = AccessTools.TypeByName("SilksongCoop.PlayerContext");
		resetForEntry = AccessTools.MethodDelegate<Action<HeroController, HeroController>>(AccessTools.Method(spawner, "ResetForEntry"));
		p1 = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(ctx, "P1"));
		p2 = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
		enterP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "EnterP2"));
		exitP2 = AccessTools.MethodDelegate<Action>(AccessTools.Method(ctx, "Exit"));
		return AccessTools.Method(spawner, "Unstick") ?? throw new MissingMethodException("PlayerTwoSpawner.Unstick");
	}

	private static bool Prefix(string reason)
	{
		if (reason == null || !reason.StartsWith("grab by"))
		{
			return true;
		}
		HeroController hero = p2();
		if (!p2Exists() || hero == null || p2Parked() || !hero.gameObject.activeInHierarchy || hero.cState.dead)
		{
			return true;
		}
		MeshRenderer mr = hero.GetComponent<MeshRenderer>();
		if (!hero.controlReqlinquished && hero.acceptingInput && (mr == null || mr.enabled))
		{
			return true; // P2 is free (e.g. the enemy died before ever holding her): nothing to undo
		}
		HeroController h1 = p1() ?? hero;
		string before = $"visible {(mr != null && mr.enabled)}, acceptingInput {hero.acceptingInput}, relinquished {hero.controlReqlinquished}";
		resetForEntry(hero, h1);
		bool invincible = false;
		InteractableBase blocking = InteractManager.BlockingInteractable;
		enterP2();
		try
		{
			if (PlayerData.instance != null)
			{
				invincible = PlayerData.instance.isInvincible;
				PlayerData.instance.isInvincible = false;
			}
			hero.AffectedByGravity(gravityApplies: true);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Grab fix] restoring P2 threw: " + e.Message);
		}
		finally
		{
			exitP2();
			InteractManager.BlockingInteractable = blocking;
		}
		string grabState = "?";
		foreach (PlayMakerFSM f in hero.GetComponents<PlayMakerFSM>())
		{
			if (f.FsmName == "Roar and Wound States")
			{
				grabState = f.ActiveStateName;
			}
		}
		Plugin.Log.LogInfo($"[Grab fix] P2 fully restored after a grab that never let go ({reason}): before {before}, invincible was {invincible}; " +
			$"now visible {(mr != null && mr.enabled)}, acceptingInput {hero.acceptingInput}, relinquished {hero.controlReqlinquished}, 'Roar and Wound States' in '{grabState}'");
		return false;
	}
}
