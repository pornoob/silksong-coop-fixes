// P2 sentada en la balsa (RestBench_Boat): el mod calcula el asiento una vez, al sentarse (CoopBench.seat), y la clava
// ahí en cada cuadro. La balsa sube y baja con la marea, así que P2 quedaba sentada en el aire. Aquí el asiento se
// mueve lo mismo que se haya movido la banca desde el cuadro anterior. En una banca fija no cambia nada.
using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class BoatSeatFix
{
	internal static ConfigEntry<bool> Enabled;

	private static AccessTools.FieldRef<Transform> anchorRef;
	private static AccessTools.FieldRef<Vector3> seatRef, fromRef;
	private static Func<bool> sitting;
	private static Transform anchor;
	private static Vector3 last;
	private static bool logged;

	private static bool Prepare(MethodBase original)
	{
		if (original != null)
		{
			return true;
		}
		try
		{
			Type t = AccessTools.TypeByName("SilksongCoop.CoopBench");
			anchorRef = AccessTools.StaticFieldRefAccess<Transform>(AccessTools.Field(t, "benchAnchor"));
			seatRef = AccessTools.StaticFieldRefAccess<Vector3>(AccessTools.Field(t, "seat"));
			fromRef = AccessTools.StaticFieldRefAccess<Vector3>(AccessTools.Field(t, "tweenFrom"));
			sitting = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(t, "P2Sitting"));
			return TargetMethod() != null;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Boat seat] SilksongCoop internals not found, fix off: " + e.Message);
			return false;
		}
	}

	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBench"), "Tick");

	private static void Prefix()
	{
		Transform now = Enabled != null && Enabled.Value && sitting() ? anchorRef() : null;
		if (now == null)
		{
			anchor = null;
			return;
		}
		Vector3 pos = now.position;
		if (!ReferenceEquals(now, anchor))
		{
			anchor = now;
			last = pos;
			logged = false;
			return;
		}
		Vector3 moved = pos - last;
		last = pos;
		moved.z = 0f;
		if (moved == Vector3.zero)
		{
			return;
		}
		seatRef() += moved;
		fromRef() += moved;
		if (!logged)
		{
			logged = true;
			Plugin.Log.LogInfo($"[Boat seat] '{now.name}' moves while P2 sits on it: her seat follows it (logged once per sit)");
		}
	}
}
