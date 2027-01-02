// The Maggot Charm's wreath next to P2's silk spool. In the game it is 'Hud Canvas/Extras/Maggot Charm': an FSM shows it
// while the charm is worn and not spent, loses leaves at each hit (3 = spent) and shakes it while the hero is in maggot
// water. There is one, and it reads P1. Here P2 gets a copy without the FSM, driven by P2's own build, wear and water.
using System;
using System.Linq;
using HarmonyLib;
using HutongGames.PlayMaker;
using GlobalSettings;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class HudCharmP2
{
	private const string CharmName = "Maggot Charm";
	private const float EquipEvery = 0.25f;

	private static Transform p1Charm, copy;
	private static PositionRelativeTo p1Place;
	private static tk2dSpriteAnimator anim;
	private static JitterSelf jitter;
	private static ParticleSystem[] fray, loop;
	private static bool failed, shown, shaking, worn, logged;
	private static int shownHits, lastFrame;
	private static float nextEquip;
	private static readonly Action readWorn = () => worn = Gameplay.MaggotCharm != null && Gameplay.MaggotCharm.IsEquipped;
	private static readonly Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> restOnComplete = (a, c) => PlayRest();
	private static readonly Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip> hideOnComplete = (a, c) => a.gameObject.SetActive(false);

	// On screen (also while it goes away): the tool icons make room for it.
	internal static bool Visible => !failed && anim != null && anim.gameObject.activeSelf;

	// With the root of P2's spool (which destroys the copy).
	internal static void Reset()
	{
		p1Charm = copy = null;
		p1Place = null;
		anim = null;
		jitter = null;
		fray = loop = null;
		failed = shown = shaking = worn = false;
		nextEquip = 0f;
	}

	// 'cap': right end of P2's spool; 'extender': P2's extender piece is on it (the wreath moves over, as in the game).
	internal static void Tick(Transform root, Transform holder, Transform p1Spool, Transform cap, Vector3 delta, bool extender)
	{
		if (failed || cap == null)
		{
			return;
		}
		try
		{
			if (copy == null && !Make(root, holder, p1Spool))
			{
				return;
			}
			if (Time.frameCount - lastFrame > 1)
			{
				shaking = false; // the HUD was hidden: disabling it stopped the shake
			}
			lastFrame = Time.frameCount;
			float scale = p1Spool.lossyScale.x;
			Vector3 at = p1Charm.position + delta;
			at.x = cap.position.x + ((p1Place != null ? p1Place.Offset.x : 1.35f) + (extender ? 0.45f : 0f)) * scale;
			copy.position = at;
			copy.localScale = p1Charm.lossyScale;

			HeroController h2 = Coop.Bind() && Coop.P2Exists() ? Coop.P2Hero() : null;
			if (h2 == null)
			{
				return;
			}
			if (Time.unscaledTime >= nextEquip)
			{
				nextEquip = Time.unscaledTime + EquipEvery;
				Coop.RunAs(h2, readWorn);
			}
			int hits = MaggotCharmPerPlayer.P2Hits;
			bool show = worn && hits < MaggotCharmPerPlayer.Spent;
			if (show && !shown)
			{
				shownHits = hits;
				anim.gameObject.SetActive(true);
				anim.AnimationCompleted = restOnComplete;
				anim.Play("Maggot Charm Appear");
				if (!logged)
				{
					logged = true;
					Plugin.Log.LogInfo($"[HUD charm] P2's Maggot Charm shown next to her spool (wear {hits}/{MaggotCharmPerPlayer.Spent}; logged once)");
				}
			}
			else if (!show && shown)
			{
				if (worn)
				{
					Burst(); // the last leaves
					Shake(false); // while the sprite is on, or it keeps the shaken position
					anim.gameObject.SetActive(false);
				}
				else
				{
					anim.AnimationCompleted = hideOnComplete;
					anim.Play("Maggot Charm Disappear");
				}
			}
			else if (show && hits != shownHits)
			{
				if (hits > shownHits) Burst();
				shownHits = hits;
				PlayRest();
			}
			shown = show;
			Shake(show && MaggotRegionSpool.InWater(h2));
		}
		catch (Exception e)
		{
			failed = true;
			if (copy != null) copy.gameObject.SetActive(false);
			Plugin.Log.LogWarning("[HUD charm] P2's Maggot Charm can't be shown: " + e);
		}
	}

	private static void PlayRest()
	{
		anim.AnimationCompleted = null;
		anim.Play(shownHits <= 0 ? "Maggot Charm Full" : shownHits == 1 ? "Maggot Charm Hit 1" : "Maggot Charm Hit 2");
	}

	private static void Burst()
	{
		for (int i = 0; i < fray.Length; i++) fray[i].Play(false);
	}

	private static void Shake(bool on)
	{
		for (int i = 0; i < loop.Length; i++)
		{
			if (on && !loop[i].isEmitting) loop[i].Play(false);
			else if (!on && loop[i].isEmitting) loop[i].Stop(false, ParticleSystemStopBehavior.StopEmitting);
		}
		if (on != shaking)
		{
			shaking = on;
			if (jitter != null)
			{
				if (on) jitter.StartJitter(); else jitter.StopJitter();
			}
		}
	}

	private static bool Make(Transform root, Transform holder, Transform p1Spool)
	{
		Transform canvas = p1Spool;
		while (canvas != null && canvas.name != "Hud Canvas") canvas = canvas.parent;
		p1Charm = canvas != null ? canvas.Find("Extras/" + CharmName) : null;
		if (p1Charm == null)
		{
			throw new InvalidOperationException("'Extras/" + CharmName + "' not found in the HUD");
		}
		p1Place = p1Charm.GetComponent<PositionRelativeTo>();
		// Cloned under an inactive parent: nothing of the game's runs before its FSM and events are taken off.
		GameObject go = UnityEngine.Object.Instantiate(p1Charm.gameObject, holder, false);
		go.name = "P2 " + CharmName;
		foreach (EventRegister r in go.GetComponentsInChildren<EventRegister>(true)) UnityEngine.Object.DestroyImmediate(r);
		foreach (PlayMakerFSM f in go.GetComponentsInChildren<PlayMakerFSM>(true)) UnityEngine.Object.DestroyImmediate(f);
		foreach (PositionRelativeTo p in go.GetComponentsInChildren<PositionRelativeTo>(true)) UnityEngine.Object.DestroyImmediate(p);
		anim = go.GetComponentsInChildren<tk2dSpriteAnimator>(true).FirstOrDefault();
		if (anim == null)
		{
			UnityEngine.Object.Destroy(go);
			throw new InvalidOperationException("no animated sprite in '" + CharmName + "'");
		}
		jitter = anim.GetComponent<JitterSelf>();
		anim.transform.localPosition = Vector3.zero; // P1's may have been copied mid shake
		anim.GetComponent<MeshRenderer>().enabled = true; // off for a moment when P1's is spent
		anim.gameObject.SetActive(false);
		fray = Particles(go.transform, "HUD_maggot_charm_fray_effect");
		loop = Particles(go.transform, "HUD_maggot_charm_loop_effect");
		go.transform.SetParent(root, false);
		go.SetActive(true);
		copy = go.transform;
		shown = shaking = false;
		return true;
	}

	private static ParticleSystem[] Particles(Transform t, string child)
	{
		Transform c = t.Find(child);
		return c != null ? c.GetComponentsInChildren<ParticleSystem>(true) : Array.Empty<ParticleSystem>();
	}
}

// P1's wreath shook whenever anyone was in maggot water (the FSM asks MaggotRegion.IsInsideAny). Only for P1 now.
[HarmonyPatch(typeof(HutongGames.PlayMaker.Actions.CallStaticMethod), "OnEnter")]
internal static class HudCharmP1Shake
{
	private static void Postfix(FsmStateAction __instance, FsmString ___methodName)
	{
		if (___methodName == null || ___methodName.Value != "get_IsInsideAny")
		{
			return;
		}
		GameObject owner = __instance.Owner;
		if (owner == null || owner.name != "Maggot Charm" || !Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		FsmBool inside = __instance.Fsm.Variables.FindFsmBool("Inside Any");
		if (inside != null)
		{
			inside.Value = MaggotRegionSpool.InWater(Coop.P1Hero());
		}
	}
}
