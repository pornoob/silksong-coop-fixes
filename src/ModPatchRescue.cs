// Rescate de dos clases de parches de SilksongCoop que la actualización del juego del 2026-12-12 rompió.
//
// - HeroGuardPatches: el juego cambió Die(bool nonLethal, bool frostDeath) por Die(bool nonLethal, DeathTypes deathTypes).
//   Harmony rechaza la clase entera, y con ella el daño, la muerte y los peligros de P2. Aquí se aplican los métodos
//   del propio mod uno por uno, y Die con un prefijo propio que traduce DeathTypes y llama al DiePrefix del mod.
// - SurfaceWaterRegionPatches: DoTriggerEnter se dividió en DoTriggerEnterHeroInPosition y DoTriggerEnterFinishedEnterScene,
//   y el campo INSIDE_REGIONS pasó a llamarse _insideRegions. El inicializador estático de esa clase del mod falla, así que
//   no se puede reutilizar: se reimplementa aquí (estado de agua propio de P2 en cada región).
//
// Cada parche se aplica solo si el mod no lo tiene ya (si el mod se actualiza y vuelve a funcionar, esto no hace nada).
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class ModPatchRescue
{
	private const string ModHarmonyId = "silksongcoop";

	public static void Apply(Harmony harmony)
	{
		try
		{
			HeroGuard(harmony);
		}
		catch (Exception e)
		{
			Plugin.Log.LogError("[Patch rescue] HeroGuardPatches: " + e);
		}
		try
		{
			Water.Apply(harmony);
		}
		catch (Exception e)
		{
			Plugin.Log.LogError("[Patch rescue] SurfaceWaterRegionPatches: " + e);
		}
	}

	internal static bool ModPatched(MethodBase original, MethodInfo patch = null)
	{
		Patches info = Harmony.GetPatchInfo(original);
		if (info == null)
		{
			return false;
		}
		return info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Concat(info.Transpilers)
			.Any(p => p.owner == ModHarmonyId && (patch == null || p.PatchMethod == patch));
	}

	// ---------- HeroGuardPatches ----------

	private static MethodInfo modDiePrefix;

	private static void HeroGuard(Harmony harmony)
	{
		Type guard = AccessTools.TypeByName("SilksongCoop.Patches.HeroGuardPatches");
		if (guard == null)
		{
			Plugin.Log.LogInfo("[Patch rescue] HeroGuardPatches not in this mod version; nothing to do");
			return;
		}
		Type hc = typeof(HeroController);
		(string target, string patch, string kind)[] jobs =
		{
			("TakeDamage", "TakeDamagePrefix", "prefix"),
			("TakeDamage", "TakeDamageFinalizer", "finalizer"),
			("TakeGeo", "TakeGeoPrefix", "prefix"),
			("DoBindReminder", "DoBindReminderPrefix", "prefix"),
			("DieFromHazard", "DieFromHazardPrefix", "prefix"),
			("SetHazardRespawn", "SetHazardRespawnPrefix", "prefix"),
			("FinishedEnteringScene", "FinishedEnteringScenePrefix", "prefix"),
			("Start", "StartPostfix", "postfix"),
			("OnDestroy", "OnDestroyPrefix", "prefix"),
		};
		int applied = 0;
		foreach (var job in jobs)
		{
			try
			{
				MethodInfo original = AccessTools.Method(hc, job.target);
				MethodInfo patch = AccessTools.Method(guard, job.patch);
				if (original == null || patch == null)
				{
					Plugin.Log.LogWarning($"[Patch rescue] skipped {job.target}/{job.patch}: method not found");
					continue;
				}
				if (ModPatched(original, patch))
				{
					continue;
				}
				var hm = new HarmonyMethod(patch);
				switch (job.kind)
				{
					case "prefix": harmony.Patch(original, prefix: hm); break;
					case "postfix": harmony.Patch(original, postfix: hm); break;
					default: harmony.Patch(original, finalizer: hm); break;
				}
				applied++;
			}
			catch (Exception e)
			{
				Plugin.Log.LogError($"[Patch rescue] {job.target}/{job.patch} failed: {e.Message}");
				try
				{
					harmony.Unpatch(AccessTools.Method(hc, job.target), AccessTools.Method(guard, job.patch));
				}
				catch
				{
				}
			}
		}

		MethodInfo die = AccessTools.Method(hc, "Die");
		modDiePrefix = AccessTools.Method(guard, "DiePrefix");
		if (die != null && modDiePrefix != null)
		{
			ParameterInfo[] ps = die.GetParameters();
			ParameterInfo[] mp = modDiePrefix.GetParameters();
			bool gameNew = ps.Length == 2 && ps[1].ParameterType.IsEnum;
			bool modOld = mp.Length >= 3 && mp[2].ParameterType == typeof(bool);
			if (gameNew && modOld)
			{
				// The mod's failed DiePrefix stays registered in Die's PatchInfo (HarmonyX leaves it there); remove it first
				// or every rebuild of Die throws again.
				try
				{
					if (ModPatched(die, modDiePrefix))
					{
						harmony.Unpatch(die, modDiePrefix);
					}
				}
				catch (Exception e)
				{
					Plugin.Log.LogWarning("[Patch rescue] unpatching the mod's broken DiePrefix: " + e.Message);
				}
				harmony.Patch(die, prefix: new HarmonyMethod(AccessTools.Method(typeof(ModPatchRescue), nameof(DiePrefix))));
				applied++;
				VanillaDeath(harmony, die);
			}
			else if (!gameNew)
			{
				Plugin.Log.LogInfo("[Patch rescue] HeroController.Die still takes a bool; the mod handles it");
			}
		}
		Plugin.Log.LogInfo($"[Patch rescue] HeroGuardPatches: {applied} patch(es) applied for the mod");
	}

	// Die(bool nonLethal, DeathTypes deathTypes): DeathTypes is Normal, Frost, Salt. The mod expects frostDeath.
	private static bool DiePrefix(HeroController __instance, object[] __args, ref IEnumerator __result)
	{
		bool nonLethal = (bool)__args[0];
		bool frost = Convert.ToInt32(__args[1]) == 1;
		object[] args = { __instance, nonLethal, frost, __result };
		bool runOriginal = (bool)modDiePrefix.Invoke(null, args);
		__result = (IEnumerator)args[3];
		return runOriginal;
	}

	// ---------- CoopP1Down.RunVanillaDeath ----------
	// The mod looks up Die(bool, bool), which no longer exists: its DieMethod is null and, when P2 dies or leaves while P1 is
	// down, P1 is freed from the cocoon but never dies. Same body as the mod, calling the new Die(bool, DeathTypes).

	private static MethodInfo gameDie;
	private static Action<string> cocoonRemove;
	private static MethodInfo setDown;
	private static MethodInfo setInTransit;
	private static FieldInfo allowVanillaDie;

	private static void VanillaDeath(Harmony harmony, MethodInfo die)
	{
		Type down = AccessTools.TypeByName("SilksongCoop.CoopP1Down");
		FieldInfo dieField = AccessTools.Field(down, "DieMethod");
		MethodInfo run = AccessTools.Method(down, "RunVanillaDeath");
		if (down == null || dieField == null || run == null || dieField.GetValue(null) != null)
		{
			return;
		}
		gameDie = die;
		cocoonRemove = AccessTools.MethodDelegate<Action<string>>(AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopCocoon"), "Remove", new[] { typeof(string) }));
		setDown = AccessTools.PropertySetter(down, "Down");
		setInTransit = AccessTools.PropertySetter(down, "InTransit");
		allowVanillaDie = AccessTools.Field(down, "allowVanillaDie");
		if (cocoonRemove == null || setDown == null || setInTransit == null || allowVanillaDie == null)
		{
			Plugin.Log.LogWarning("[Patch rescue] CoopP1Down internals not found; P1's death after P2 falls stays broken");
			return;
		}
		harmony.Patch(run, prefix: new HarmonyMethod(AccessTools.Method(typeof(ModPatchRescue), nameof(RunVanillaDeathPrefix))));
		Plugin.Log.LogInfo("[Patch rescue] P1's vanilla death (P2 died while P1 was down) uses the new Die");
	}

	private static bool RunVanillaDeathPrefix(HeroController p1, Vector3 at, string why)
	{
		cocoonRemove(why);
		setDown.Invoke(null, new object[] { false });
		setInTransit.Invoke(null, new object[] { false });
		at.z = p1.transform.position.z;
		Rigidbody2D rb = p1.GetComponent<Rigidbody2D>();
		if (rb != null)
		{
			rb.position = at;
			rb.linearVelocity = Vector2.zero;
		}
		p1.transform.position = at;
		Plugin.Log.LogInfo($"[Patch rescue] [P1 down] {why}: running P1's vanilla death at {at} (P1 health {PlayerData.instance?.health})");
		allowVanillaDie.SetValue(null, true);
		try
		{
			object normal = Enum.ToObject(gameDie.GetParameters()[1].ParameterType, 0);
			if (gameDie.Invoke(p1, new object[] { false, normal }) is IEnumerator e)
			{
				p1.StartCoroutine(e);
			}
		}
		catch (Exception ex)
		{
			Plugin.Log.LogWarning($"[Patch rescue] [P1 down] starting P1's vanilla death threw: {ex}");
		}
		finally
		{
			allowVanillaDie.SetValue(null, false);
		}
		return false;
	}

	// ---------- SurfaceWaterRegionPatches (reimplemented) ----------

	private static class Water
	{
		private sealed class P2State
		{
			public bool Inside;
			public Collider2D Collider;
		}

		private struct Saved
		{
			public bool Swapped;
			public bool Inside;
			public Collider2D Collider;
		}

		private static AccessTools.FieldRef<SurfaceWaterRegion, bool> insideRef;
		private static AccessTools.FieldRef<SurfaceWaterRegion, Collider2D> colliderRef;
		private static UniqueList<SurfaceWaterRegion> insideRegions;
		private static Func<bool> p2Exists;
		private static Func<HeroController> p2Hero;
		private static readonly ConditionalWeakTable<SurfaceWaterRegion, P2State> p2States = new ConditionalWeakTable<SurfaceWaterRegion, P2State>();
		private static bool swapping;

		public static void Apply(Harmony harmony)
		{
			Type swr = typeof(SurfaceWaterRegion);
			MethodInfo enter = AccessTools.Method(swr, "OnTriggerEnter2D");
			if (enter == null || ModPatched(enter))
			{
				Plugin.Log.LogInfo("[Patch rescue] the mod's water patches are active; nothing to do");
				return;
			}
			insideRef = AccessTools.FieldRefAccess<SurfaceWaterRegion, bool>("isHeroInside");
			colliderRef = AccessTools.FieldRefAccess<SurfaceWaterRegion, Collider2D>("heroColliderInside");
			FieldInfo list = AccessTools.Field(swr, "_insideRegions") ?? AccessTools.Field(swr, "INSIDE_REGIONS");
			insideRegions = list?.GetValue(null) as UniqueList<SurfaceWaterRegion>;
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
			p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
			p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(pt, "Hero"));

			var colPrefix = new HarmonyMethod(AccessTools.Method(typeof(Water), nameof(ColliderPrefix)));
			var heroPrefix = new HarmonyMethod(AccessTools.Method(typeof(Water), nameof(HeroPrefix)));
			var finalizer = new HarmonyMethod(AccessTools.Method(typeof(Water), nameof(Finalizer)));
			int applied = 0;
			foreach (string name in new[] { "OnTriggerEnter2D", "OnTriggerExit2D" })
			{
				applied += Patch(harmony, swr, name, colPrefix, finalizer);
			}
			foreach (string name in new[] { "DoTriggerEnterHeroInPosition", "DoTriggerEnterFinishedEnterScene", "DoTriggerEnter", "TryReentryInternal" })
			{
				applied += Patch(harmony, swr, name, heroPrefix, finalizer);
			}
			MethodInfo disable = AccessTools.Method(swr, "OnDisable");
			if (disable != null)
			{
				harmony.Patch(disable, postfix: new HarmonyMethod(AccessTools.Method(typeof(Water), nameof(DisablePostfix))));
			}
			Plugin.Log.LogInfo($"[Patch rescue] water: P2 keeps her own water state ({applied} methods patched, inside list {(insideRegions != null ? "found" : "MISSING")})");
		}

		private static int Patch(Harmony harmony, Type swr, string name, HarmonyMethod prefix, HarmonyMethod finalizer)
		{
			// Not AccessTools.DeclaredMethod: it logs a warning for each name this game version lacks (DoTriggerEnter).
			MethodInfo m = swr.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			if (m == null)
			{
				return 0;
			}
			harmony.Patch(m, prefix: prefix, finalizer: finalizer);
			return 1;
		}

		private static bool IsP2(GameObject go)
		{
			if (go == null || !p2Exists())
			{
				return false;
			}
			HeroController h = p2Hero();
			return h != null && go == h.gameObject;
		}

		private static void ColliderPrefix(SurfaceWaterRegion __instance, Collider2D collision, out Saved __state)
		{
			__state = Swap(__instance, collision != null && IsP2(collision.gameObject));
		}

		private static void HeroPrefix(SurfaceWaterRegion __instance, HeroController hero, out Saved __state)
		{
			__state = Swap(__instance, hero != null && IsP2(hero.gameObject));
		}

		private static Exception Finalizer(SurfaceWaterRegion __instance, Saved __state, Exception __exception)
		{
			return Restore(__instance, __state, __exception);
		}

		private static void DisablePostfix(SurfaceWaterRegion __instance)
		{
			p2States.Remove(__instance);
		}

		private static Saved Swap(SurfaceWaterRegion region, bool forP2)
		{
			if (!forP2 || swapping)
			{
				return default;
			}
			swapping = true;
			P2State st = p2States.GetOrCreateValue(region);
			var saved = new Saved { Swapped = true, Inside = insideRef(region), Collider = colliderRef(region) };
			insideRef(region) = st.Inside;
			colliderRef(region) = st.Collider;
			return saved;
		}

		private static Exception Restore(SurfaceWaterRegion region, Saved saved, Exception exception)
		{
			if (!saved.Swapped)
			{
				return exception;
			}
			P2State st = p2States.GetOrCreateValue(region);
			bool was = st.Inside;
			st.Inside = insideRef(region);
			st.Collider = colliderRef(region);
			insideRef(region) = saved.Inside;
			colliderRef(region) = saved.Collider;
			swapping = false;
			if (saved.Inside || st.Inside)
			{
				insideRegions?.Add(region);
			}
			else
			{
				insideRegions?.Remove(region);
			}
			if (was != st.Inside)
			{
				Plugin.Log.LogInfo($"[Patch rescue] P2 {(st.Inside ? "entered" : "left")} water '{region.name}' (P1 inside: {saved.Inside})");
			}
			return exception;
		}
	}
}
