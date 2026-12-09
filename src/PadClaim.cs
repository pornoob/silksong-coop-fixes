// P2 recupera su control apretando un botón.
//
// Con Steam Input todos los mandos se llaman "Xbox Controller". Cuando el de P2 se apaga por inactividad y
// vuelve, el mod reasigna "el segundo mando de la lista", que a menudo ya no es el de P2, y P2 queda quieto.
// Aquí: si P2 no ha tocado su mando en unos segundos (o no tiene) y se aprieta un botón en otro mando que
// no es el que P1 está usando, ese mando pasa a ser el de P2.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using InControl;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class PadClaimPatch
{
	internal static ConfigEntry<bool> Enabled;
	internal static ConfigEntry<float> IdleSeconds;

	private static Type coopInput;
	private static Func<bool> p2Exists;
	private static Func<bool> p2Parked;
	private static Func<HeroActions> p2Actions;
	private static Func<InputHandler> p2InputHandler;
	private static PropertyInfo p2DeviceProp;

	private static InputDevice p1Home;
	private static InputDevice watched;
	private static ulong watchedTick;
	private static float lastP2Input;

	// The mod's AssignDevices runs when a pad (dis)connects and gives P2 "the second pad", often the wrong one.
	// Keep P2's own pad if it is still there; if it went away and a pad has just come back, that one is P2's.
	[HarmonyPatch]
	internal static class AssignPatch
	{
		private static readonly HashSet<InputDevice> seen = new HashSet<InputDevice>();
		private static InputDevice before;
		private static bool p2Lost;

		private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopInput"), "AssignDevices");

		private static void Prefix()
		{
			before = p2DeviceProp != null ? (InputDevice)p2DeviceProp.GetValue(null) : null;
		}

		private static void Postfix()
		{
			if (Enabled == null || !Enabled.Value || p2DeviceProp == null)
			{
				return;
			}
			var pads = new List<InputDevice>();
			foreach (InputDevice d in InputManager.Devices)
			{
				if (d != null && d != InputDevice.Null && d.IsAttached && !d.Passive && d.DeviceClass != InputDeviceClass.Keyboard && d.DeviceClass != InputDeviceClass.Mouse)
				{
					pads.Add(d);
				}
			}
			if (p1Home == null)
			{
				// Seed P1's pad: the one P1's action set is using that isn't P2's.
				InputHandler ih0 = p2InputHandler != null ? p2InputHandler() : null;
				InputDevice a = ih0 != null && ih0.inputActions != null ? ih0.inputActions.ActiveDevice : null;
				InputDevice p2d = (InputDevice)p2DeviceProp.GetValue(null);
				if (a != null && a != InputDevice.Null && a != p2d)
				{
					p1Home = a;
				}
			}
			var fresh = pads.FindAll(d => !seen.Contains(d));
			bool firstTime = seen.Count == 0;
			seen.Clear();
			foreach (var d in pads) seen.Add(d);
			if (firstTime || before == null || before == InputDevice.Null)
			{
				return;
			}
			InputDevice chosen = (InputDevice)p2DeviceProp.GetValue(null);
			InputDevice keep = null;
			string why = null;
			if (before.IsAttached && pads.Contains(before))
			{
				p2Lost = false;
				if (chosen != before)
				{
					keep = before;
					why = "P2's pad is still connected";
				}
			}
			else
			{
				p2Lost = true;
			}
			if (p2Lost && fresh.Count > 0 && fresh[fresh.Count - 1] != p1Home)
			{
				keep = fresh[fresh.Count - 1];
				why = "P2's pad went away and this one just connected";
				p2Lost = false;
			}
			else if (p2Lost && keep == null && chosen != InputDevice.Null)
			{
				keep = InputDevice.Null;
				why = "P2's pad went away; P2 waits for it (or a button on a free pad) instead of taking another pad";
			}
			if (keep == null || keep == chosen)
			{
				return;
			}
			p2DeviceProp.SetValue(null, keep);
			HeroActions actions = p2Actions();
			if (actions != null)
			{
				actions.Device = keep;
				actions.ClearInputState();
			}
			watched = keep;
			watchedTick = keep != InputDevice.Null ? keep.LastInputTick : 0;
			lastP2Input = Time.unscaledTime;
			Plugin.Log.LogInfo($"[Pad claim] reassignment fixed: P2 = {(keep == InputDevice.Null ? "none" : "'" + keep.Name + "'")} instead of '{chosen?.Name}' ({why})");
		}
	}

	private static MethodBase TargetMethod()
	{
		coopInput = AccessTools.TypeByName("SilksongCoop.CoopInput");
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Parked = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Parked"));
		p2Actions = AccessTools.MethodDelegate<Func<HeroActions>>(AccessTools.PropertyGetter(pt, "Actions"));
		p2InputHandler = AccessTools.MethodDelegate<Func<InputHandler>>(AccessTools.PropertyGetter(pt, "Input"));
		p2DeviceProp = AccessTools.Property(coopInput, "P2Device") ?? throw new MissingMemberException("CoopInput.P2Device");
		return AccessTools.Method(coopInput, "Tick");
	}

	private static void Postfix()
	{
		if (Enabled == null || !Enabled.Value || !p2Exists())
		{
			return;
		}
		HeroActions actions = p2Actions();
		if (actions == null)
		{
			return;
		}
		float now = Time.unscaledTime;
		InputDevice p2 = (InputDevice)p2DeviceProp.GetValue(null);
		bool p2HasPad = p2 != null && p2 != InputDevice.Null && p2.IsAttached;
		if (p2 != watched)
		{
			watched = p2;
			watchedTick = p2HasPad ? p2.LastInputTick : 0;
			lastP2Input = now;
		}
		else if (p2HasPad && p2.LastInputTick != watchedTick)
		{
			watchedTick = p2.LastInputTick;
			lastP2Input = now;
		}
		InputHandler ih = p2InputHandler();
		HeroActions p1Actions = ih != null ? ih.inputActions : null;
		InputDevice p1Now = (p1Actions != null && p1Actions != actions) ? p1Actions.ActiveDevice : null;
		if (p2HasPad && now - lastP2Input < IdleSeconds.Value)
		{
			// While both play normally, P1's pad is the one P1 is using. Once P2's pad is lost, P2's presses on
			// another pad would make that pad "P1's active" too, so remember P1's pad from before.
			if (p1Now != null && p1Now != InputDevice.Null && p1Now != p2)
			{
				p1Home = p1Now;
			}
			return;
		}
		InputDevice p1Pad = p1Home != null && p1Home.IsAttached ? p1Home : p1Now;
		foreach (InputDevice d in InputManager.Devices)
		{
			if (d == null || d == InputDevice.Null || !d.IsAttached || d.Passive || d == p2 || d == p1Pad
				|| d.DeviceClass == InputDeviceClass.Keyboard || d.DeviceClass == InputDeviceClass.Mouse)
			{
				continue;
			}
			if (!d.AnyButtonWasPressed)
			{
				continue;
			}
			p2DeviceProp.SetValue(null, d);
			actions.Device = d;
			actions.ClearInputState();
			string why = p2HasPad ? $"P2's pad idle for {now - lastP2Input:F0}s" : "P2 had no pad";
			watched = d;
			watchedTick = d.LastInputTick;
			lastP2Input = now;
			Plugin.Log.LogInfo($"[Pad claim] a button on '{d.Name}' (not P1's pad) gave it to P2 ({why}; P1 is on '{p1Pad?.Name ?? "keyboard/none"}')");
			return;
		}
	}
}
