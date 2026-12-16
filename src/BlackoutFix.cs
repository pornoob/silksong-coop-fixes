// La cortina negra de los túneles (MaskerBlackout) en co-op.
//
// Dentro de un Remasker con blackoutMask (túneles, pozos) el juego pone un quad negro hijo de la cámara que tapa
// todo lo de fuera. El mod lo mantiene mientras una jugadora siga dentro (RemaskerExitPatch), así que tapaba a la
// que salió; y el quad tiene tamaño fijo (53x37 u), que con el zoom co-op ya no cubre la vista: quedaba un
// rectángulo negro de bordes duros en medio de la pantalla.
// - Una dentro y otra fuera: cortina en 0 y los sprites del Remasker apagados (se ven las dos). La cortina funde
//   entre "se ve dentro" y "se ve fuera": con el Remasker en azul y la cortina en 0 el interior queda negro, igual
//   que en verde; solo sin sprite del Remasker se ve el interior con la cortina apagada.
// - Las dos dentro: cortina normal, con el quad agrandado para cubrir toda la vista.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class BlackoutFix
{
	internal static bool Mixed;
	private static bool ready, failed;
	private static FieldInfo insideField, activeField, spritesField;
	private static readonly List<SpriteRenderer> hidden = new List<SpriteRenderer>();
	private static MethodInfo startFade;
	private static readonly Dictionary<MaskerBlackout, Vector3> baseScale = new Dictionary<MaskerBlackout, Vector3>();
	internal static string DiagCounts() => $"hidden {hidden.Count}, baseScale {baseScale.Count}";

	private static IEnumerable<MethodBase> TargetMethods()
	{
		yield return AccessTools.DeclaredMethod(typeof(MaskerBlackout), "StartMaskFade");
		yield return AccessTools.DeclaredMethod(typeof(MaskerBlackout), "SetMaskFade");
	}

	// While one player is inside a tunnel and the other outside, the game can't switch the curtain back on.
	private static void Prefix(ref float value)
	{
		if (Mixed)
		{
			value = 0f;
		}
	}

	private static bool Bind()
	{
		if (ready) return true;
		if (failed) return false;
		insideField = AccessTools.Field(typeof(MaskerBlackout), "_insideMasks");
		activeField = AccessTools.Field(typeof(MaskerBlackout), "_activeBlackouts");
		startFade = AccessTools.DeclaredMethod(typeof(MaskerBlackout), "StartMaskFade");
		spritesField = AccessTools.Field(AccessTools.TypeByName("Remasker"), "childSprites");
		if (spritesField == null) Plugin.Log.LogWarning("[Blackout] Remasker.childSprites not found; the tunnel's own mask stays");
		ready = insideField != null && activeField != null && startFade != null;
		failed = !ready;
		if (failed) Plugin.Log.LogWarning("[Blackout] MaskerBlackout internals not found; fix off");
		return ready;
	}

	// True if the hero's body overlaps a trigger collider of the mask (the mod's own test in RemaskerExitPatch).
	private static bool InMask(HeroController h, Component mask)
	{
		Collider2D body = h.GetComponent<Collider2D>();
		if (body == null || !body.enabled) return false;
		foreach (Collider2D c in mask.GetComponents<Collider2D>())
		{
			if (c != null && c.enabled && c.isTrigger && Physics2D.Distance(c, body).isOverlapped) return true;
		}
		return false;
	}

	private static bool Counts(HeroController h)
	{
		if (h == null || !h.gameObject.activeInHierarchy || h.cState.dead || h.cState.hazardDeath || h.cState.hazardRespawning)
		{
			return false;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		return body != null && body.enabled;
	}

	internal static void Tick()
	{
		if (!Bind()) return;
		var active = (HashSet<MaskerBlackout>)activeField.GetValue(null);
		bool coop = Coop.Bind() && Coop.P2Exists();
		if (!coop)
		{
			// P2 gone while P1 is alone inside a mask: the curtain goes back on.
			if (Mixed) SetMixed(false, ((HashSet<UnityEngine.Object>)insideField.GetValue(null)).Count > 0);
			Restore();
			ShowSprites();
			return;
		}
		var inside = (HashSet<UnityEngine.Object>)insideField.GetValue(null);
		bool mixed = false;
		if (inside.Count > 0)
		{
			foreach (HeroController h in new[] { HeroController.UnsafeInstance, Coop.P2Hero() })
			{
				if (!Counts(h)) continue;
				bool inAny = false;
				foreach (UnityEngine.Object o in inside)
				{
					if (o is Component m && m != null && InMask(h, m))
					{
						inAny = true;
						break;
					}
				}
				if (!inAny)
				{
					mixed = true;
					break;
				}
			}
		}
		if (mixed != Mixed) SetMixed(mixed, inside.Count > 0);
		if (Mixed) HideSprites(inside);
		else ShowSprites();
		Cover(active);
	}

	private static void SetMixed(bool mixed, bool anyInside)
	{
		Mixed = mixed;
		float want = !mixed && anyInside ? 1f : 0f;
		Plugin.Log.LogInfo(mixed
			? "[Blackout] one player inside a tunnel mask and the other outside: curtain off so both are seen"
			: $"[Blackout] players together again: curtain {(want > 0f ? "back on (both inside)" : "off")}");
		try { startFade.Invoke(null, new object[] { want, 0.5f }); }
		catch (Exception e) { Plugin.Log.LogWarning("[Blackout] fade failed: " + (e.InnerException ?? e).Message); }
	}

	// Turns off the mask sprites of the tunnels someone is in: in the cutout texture they mark the inside, which the
	// game paints black whenever the curtain is off.
	private static void HideSprites(HashSet<UnityEngine.Object> inside)
	{
		if (spritesField == null) return;
		foreach (UnityEngine.Object o in inside)
		{
			if (!(o is Component r) || r == null || !spritesField.DeclaringType.IsInstanceOfType(r) || !(spritesField.GetValue(r) is SpriteRenderer[] arr)) continue;
			foreach (SpriteRenderer sr in arr)
			{
				if (sr == null || !sr.enabled) continue;
				sr.enabled = false;
				hidden.Add(sr);
				if (hidden.Count == 1) Plugin.Log.LogInfo($"[Blackout] mask sprites of '{r.name}' off while the players are apart");
			}
		}
	}

	// Back on once the curtain has finished fading (to 1 with both inside), so the inside doesn't flash black.
	private static void ShowSprites()
	{
		if (hidden.Count == 0 || MaskerBlackout.IsAnyFading) return;
		foreach (SpriteRenderer sr in hidden)
		{
			if (sr != null) sr.enabled = true;
		}
		hidden.Clear();
	}

	// Scales each curtain so it covers the whole (zoomed-out) view, with 10% to spare.
	private static void Cover(HashSet<MaskerBlackout> active)
	{
		Camera cam = GameCameras.instance != null ? GameCameras.instance.mainCamera : null;
		if (cam == null) return;
		foreach (MaskerBlackout b in active)
		{
			if (b == null) continue;
			if (!baseScale.TryGetValue(b, out Vector3 s0))
			{
				s0 = b.transform.localScale;
				baseScale[b] = s0;
			}
			SpriteRenderer sr = b.GetComponentInChildren<SpriteRenderer>(true);
			if (sr == null || sr.sprite == null) continue;
			Vector3 parent = b.transform.parent != null ? b.transform.parent.lossyScale : Vector3.one;
			float qx = sr.sprite.bounds.extents.x * Mathf.Abs(s0.x * parent.x);
			float qy = sr.sprite.bounds.extents.y * Mathf.Abs(s0.y * parent.y);
			if (qx <= 0f || qy <= 0f) continue;
			float hy, hx;
			if (cam.orthographic)
			{
				hy = cam.orthographicSize;
			}
			else
			{
				float dist = Mathf.Abs(b.transform.position.z - cam.transform.position.z);
				hy = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * dist;
			}
			hx = hy * cam.aspect;
			float k = Mathf.Max(1f, 1.1f * Mathf.Max(hx / qx, hy / qy));
			Vector3 want = new Vector3(s0.x * k, s0.y * k, s0.z);
			if ((b.transform.localScale - want).sqrMagnitude > 1e-4f) b.transform.localScale = want;
		}
	}

	// Goes over every curtain we scaled, not only the enabled ones: one left scaled would be taken as its base size later.
	private static void Restore()
	{
		if (baseScale.Count == 0) return;
		foreach (KeyValuePair<MaskerBlackout, Vector3> kv in baseScale)
		{
			if (kv.Key != null && kv.Key.transform.localScale != kv.Value) kv.Key.transform.localScale = kv.Value;
		}
		baseScale.Clear();
	}
}
