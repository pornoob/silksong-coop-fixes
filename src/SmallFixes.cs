// A small watcher.
//
// P2Smooth: the game moves a hero by physics steps and interpolates the drawing between them. Standing on a platform
// or a lift sets the body's interpolation to None (HeroPlatformStick.DoParent), and only DoDeparent puts it back, and
// only if the platform is still the parent. Grabs, parking, the mod's own returns or HeroController can take P2 off the
// platform another way, and P2 (with her light) then moves in steps while P1 moves smoothly. With no parent, put it back.
using UnityEngine;

namespace SilksongCoopCamera;

internal static class P2Smooth
{
	private static int fixes;
	private static float nextLog;

	public static void Tick()
	{
		if (!Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || !p2.gameObject.activeInHierarchy || p2.transform.parent != null || p2.Body == null
			|| p2.Body.interpolation == RigidbodyInterpolation2D.Interpolate)
		{
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		if (p1 != null && p1.Body != null && p1.Body.interpolation != RigidbodyInterpolation2D.Interpolate && p1.transform.parent == null)
		{
			return; // the game has both without interpolation on purpose (P1 too): leave it
		}
		fixes++;
		if (fixes <= 20 || Time.unscaledTime >= nextLog)
		{
			Plugin.Log.LogInfo($"[P2 smooth] P2's body interpolation was {p2.Body.interpolation} with no parent (in '{UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}'); back to Interpolate (#{fixes})");
			nextLog = Time.unscaledTime + 5f;
		}
		p2.Body.interpolation = RigidbodyInterpolation2D.Interpolate;
	}
}
