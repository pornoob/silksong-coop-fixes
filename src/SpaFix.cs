// Balneario de la caravana de pulgas (Room_Caravan_Spa): su FSM de curación suma vida y seda solo al héroe de P1
// (la región "Spa Region" ignora el cuerpo de P2). La vida de P2 se llenaba de rebote (el mod la llena cuando P1
// llega al máximo), la seda no. Aquí: mientras P2 está dentro de un agua de balneario (SurfaceWaterRegion con
// UseSpaAnims), cada 0.5 s recibe +1 de vida y +1 de seda hasta el máximo, como P1.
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

	private static bool InSpa(HeroController h)
	{
		var water = h.GetComponent<HeroWaterController>();
		if (water == null || !water.IsInWater)
		{
			return false;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		if (body == null)
		{
			return false;
		}
		Bounds b = body.bounds;
		foreach (Collider2D c in Physics2D.OverlapBoxAll(b.center, b.size + new Vector3(0.4f, 0.6f, 0f), 0f))
		{
			var r = c != null ? c.GetComponentInParent<SurfaceWaterRegion>() : null;
			if (r != null && r.UseSpaAnims)
			{
				return true;
			}
		}
		return false;
	}

	public static void Tick()
	{
		var gm = GameManager.instance;
		var pd = PlayerData.instance;
		if (gm == null || pd == null || gm.GameState != GlobalEnums.GameState.PLAYING || Time.timeScale <= Mathf.Epsilon || Time.unscaledTime < next)
		{
			return;
		}
		HeroController p2 = FloatFix.P2Hero != null ? FloatFix.P2Hero() : null;
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.cState.dead || !Init() || !InSpa(p2))
		{
			return;
		}
		next = Time.unscaledTime + 0.5f;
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
				p2.AddSilk(1, false);
			}
			finally
			{
				FloatFix.ExitP2();
			}
		}
		if (!logged && (hp < maxHp || silk < maxSilk))
		{
			logged = true;
			Plugin.Log.LogInfo($"[Spa fix] P2 in the spa: health {hp}->{p2Health()}/{maxHp}, silk {silk}->{p2Silk()}/{maxSilk} (logged once)");
		}
	}
}
