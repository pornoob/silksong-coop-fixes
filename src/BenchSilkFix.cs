// Silfonía (Sylphsong: Eva unida a Hornet, HasBoundCrestUpgrader): en P1 la banca tiene una FSM propia, "Eva Heal", que
// al sentarse hace aparecer un aura sobre Hornet (Silk_Recharge_glow) y, pasado 1,26 s, le da 1 de seda cada 0,26 s con un
// sonido hasta llenarla; al levantarse se corta. La P2 del mod se sienta sin pasar por las FSM de la banca, así que no
// tenía nada de eso. Aquí se repite lo mismo para ella, con el efecto y el sonido de esa misma FSM.
// Sin Eva no se hace nada: queda solo lo que ya hace la banca (salud y la regeneración de los corazones de seda).
using System;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class BenchSilkFix
{
	internal static ConfigEntry<bool> Enabled;

	// The timings of the game's "Eva Heal" FSM.
	private const float FirstDelay = 1f;
	private const float StepDelay = 0.26f;

	private static bool bound, failed;
	private static Func<bool> sitting;
	private static AccessTools.FieldRef<Transform> anchorRef;
	private static AccessTools.FieldRef<Vector3> seatRef, fromRef;

	private static bool wasSitting, filling;
	private static float wait;
	private static int given;
	private static GameObject glow;
	private static Vector3 glowFromSeat;
	private static PlayAudioEvent stepSound;

	private static bool Bind()
	{
		if (bound || failed)
		{
			return bound;
		}
		try
		{
			Type t = AccessTools.TypeByName("SilksongCoop.CoopBench");
			sitting = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, "P2Sitting"));
			anchorRef = AccessTools.StaticFieldRefAccess<Transform>(AccessTools.Field(t, "benchAnchor"));
			seatRef = AccessTools.StaticFieldRefAccess<Vector3>(AccessTools.Field(t, "seat"));
			fromRef = AccessTools.StaticFieldRefAccess<Vector3>(AccessTools.Field(t, "tweenFrom"));
			bound = true;
		}
		catch (Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Bench silk] SilksongCoop internals not found, fix off: " + e.Message);
		}
		return bound;
	}

	internal static void Tick()
	{
		if (!Coop.Bind() || !Bind())
		{
			return;
		}
		HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		bool now = p2 != null && sitting();
		if (now && !wasSitting)
		{
			wasSitting = true;
			Begin(p2);
			return;
		}
		wasSitting = now;
		if (!filling)
		{
			return;
		}
		if (!now || !Enabled.Value)
		{
			End("STOP", "P2 got up");
			return;
		}
		if (glow != null && !glow.activeInHierarchy)
		{
			glow = null;
		}
		if (glow != null)
		{
			glow.transform.position = seatRef() + glowFromSeat; // the seat can move (the raft)
		}
		wait -= Time.deltaTime;
		if (wait > 0f)
		{
			return;
		}
		wait = StepDelay;
		if (Missing(p2) > 0)
		{
			Coop.RunAs(p2, () => p2.AddSilk(1, heroEffect: false));
			given++;
			PlayStep();
		}
		if (Missing(p2) <= 0)
		{
			End("MAX", "full");
		}
	}

	private static int Missing(HeroController p2)
	{
		int missing = 0;
		Coop.RunAs(p2, () => missing = PlayerData.instance.CurrentSilkMax - PlayerData.instance.silk);
		return missing;
	}

	private static void Begin(HeroController p2)
	{
		if (filling)
		{
			End("STOP", "P2 sat down again");
		}
		PlayerData pd = PlayerData.instance;
		if (!Enabled.Value || pd == null || !pd.HasBoundCrestUpgrader || Missing(p2) <= 0)
		{
			return;
		}
		filling = true;
		wait = FirstDelay + StepDelay;
		given = 0;
		glow = null;
		stepSound = null;
		Transform bench = anchorRef();
		PlayMakerFSM eva = bench != null ? FSMUtility.LocateFSM(bench.gameObject, "Eva Heal") : null;
		if (eva != null)
		{
			stepSound = Find<PlayAudioEvent>(eva, "Give Silk");
			SpawnObjectFromGlobalPool spawn = Find<SpawnObjectFromGlobalPool>(eva, "Start");
			GameObject prefab = spawn?.gameObject.Value;
			if (prefab != null)
			{
				// The game places it from the standing hero's feet height; P2's seat is a little above that.
				Vector3 seat = seatRef();
				Vector3 offset = spawn.position.IsNone ? Vector3.zero : spawn.position.Value;
				glowFromSeat = new Vector3(0f, fromRef().y - seat.y, 0f) + offset;
				// Her own copy, not the pooled one: P1's bench FSM keeps sending STOP to the last one it used. Its own FSM
				// recycles it at the end, which destroys an object the pool doesn't know.
				glow = UnityEngine.Object.Instantiate(prefab, seat + glowFromSeat, Quaternion.identity);
			}
		}
		Plugin.Log.LogInfo($"[Bench silk] P2 sat down with Eva bound: filling her silk (effect {(glow != null ? glow.name : "none")}, sound {(stepSound != null ? "yes" : "none")})");
	}

	private static void End(string fsmEvent, string why)
	{
		filling = false;
		if (glow != null && glow.activeInHierarchy)
		{
			// Its own FSM fades it out and then removes it.
			FSMUtility.SendEventToGameObject(glow, fsmEvent);
		}
		glow = null;
		stepSound = null;
		Plugin.Log.LogInfo($"[Bench silk] P2 got {given} silk from Eva ({why})");
	}

	private static void PlayStep()
	{
		if (stepSound == null || !(stepSound.audioClip.Value is AudioClip clip))
		{
			return;
		}
		AudioEvent sound = AudioEvent.Default;
		sound.Clip = clip;
		sound.PitchMin = stepSound.pitchMin.Value;
		sound.PitchMax = stepSound.pitchMax.Value;
		sound.Volume = stepSound.volume.Value;
		sound.SpawnAndPlayOneShot(seatRef());
	}

	private static T Find<T>(PlayMakerFSM fsm, string state) where T : FsmStateAction
	{
		foreach (FsmState s in fsm.FsmStates)
		{
			if (s.Name != state)
			{
				continue;
			}
			foreach (FsmStateAction a in s.Actions)
			{
				if (a is T found && a.Enabled)
				{
					return found;
				}
			}
		}
		return null;
	}
}
