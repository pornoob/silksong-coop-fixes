// P2 recupera su control apretando un botón.
//
// Con Steam Input todos los mandos se llaman "Xbox Controller". Cuando el de P2 se apaga por inactividad y
// vuelve, el mod reasigna "el segundo mando de la lista", que a menudo ya no es el de P2, y P2 queda quieto.
// Aquí: si P2 no ha tocado su mando en unos segundos (o no tiene) y se aprieta un botón en otro mando que
// no es el que P1 está usando, ese mando pasa a ser el de P2.
// Con LockP1Pad, una vez confirmado el mando de P1, P1 solo escucha ese mando (y el teclado): un mando que
// despierta o se conecta no mueve a P1, y un botón en él se lo da al jugador cuyo mando lleva más tiempo callado.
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
	internal static ConfigEntry<bool> LockP1Pad;

	// Not confirmed for P1: a P2 pad silent this long is taken as a Steam Input ghost.
	private const float GhostSeconds = 60f;

	private static Type coopInput;
	private static Func<bool> p2Exists;
	private static Func<bool> p2Parked;
	private static Func<HeroActions> p2Actions;
	private static Func<InputHandler> p2InputHandler;
	private static PropertyInfo p2DeviceProp;
	private static Func<bool> sharePad;
	private static FieldInfo modExcludedFrom;
	private static FieldInfo modExcludedDevice;

	private static InputDevice p1Home;
	// p1Home was seen in use while both played on their own pads: it stays P1's until it goes away.
	private static bool p1Confirmed;
	private static InputDevice p1Watched;
	private static ulong p1WatchedTick;
	private static InputDevice staleP1;
	private static ulong staleP1Tick;
	private static float lastP1Input;
	// The pad that last moved P1's action set (never P2's pad): where P1's player really is. Steam Input can
	// move a controller to another virtual pad without the pad list changing, so this may differ from p1Home.
	private static InputDevice p1Driving;
	private static ulong p1DrivingTick;
	private static float lastDrivingInput;
	private static float drivingSince;
	private static InputDevice blockedLogged;
	// Pads WE added to P1's ExcludeDevices (never P2's pad, which the mod excludes), and on which action set.
	private static readonly List<InputDevice> locked = new List<InputDevice>();
	private static HeroActions lockedOn;
	private static bool lockActive;
	// P1's ActiveDevice / LastInputType on the previous frame: on the frame P2 presses a free pad, P1's action
	// set already reports that pad (and a device input) as its own, so only last frame's values say where P1 is.
	private static InputDevice p1Prev;
	private static BindingSourceType p1PrevType;
	private static InputDevice watched;
	private static ulong watchedTick;
	private static float lastP2Input;

	// The mod's OnPadSettingChanged (P2Controller changed, F5) marks the next AssignDevices as asked for.
	private static bool settingAsked;

	[HarmonyPatch]
	internal static class SettingPatch
	{
		private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopInput"), "OnPadSettingChanged");

		private static void Prefix()
		{
			settingAsked = true;
		}
	}

	// The mod's AssignDevices runs when a pad (dis)connects and gives P2 "the second pad", often the wrong one.
	// Keep P2's own pad if it is still there; if it went away and a pad has just come back, that one is P2's.
	[HarmonyPatch]
	internal static class AssignPatch
	{
		private static readonly HashSet<InputDevice> seen = new HashSet<InputDevice>();
		private static InputDevice before;
		private static bool p2Lost;
		private static bool p2PadResolved;
		private static FieldInfo p2PadField;

		private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopInput"), "AssignDevices");

		// CoopConfig.P2Pad (P2Controller), trimmed; null if it can't be read.
		private static string P2PadSetting()
		{
			if (!p2PadResolved)
			{
				p2PadResolved = true;
				Type ct = AccessTools.TypeByName("SilksongCoop.CoopConfig");
				p2PadField = ct != null ? AccessTools.Field(ct, "P2Pad") : null;
				if (p2PadField == null || p2PadField.FieldType != typeof(ConfigEntry<string>))
				{
					p2PadField = null;
					Plugin.Log.LogWarning("[Pad claim] CoopConfig.P2Pad not found; a P2Controller reloaded with F5 may be undone");
				}
			}
			ConfigEntry<string> entry = p2PadField != null ? p2PadField.GetValue(null) as ConfigEntry<string> : null;
			return entry != null ? (entry.Value ?? "").Trim() : null;
		}

		private static void Prefix()
		{
			before = p2DeviceProp != null ? (InputDevice)p2DeviceProp.GetValue(null) : null;
		}

		private static void Postfix()
		{
			bool asked = settingAsked;
			settingAsked = false;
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
			// Real pads came or went (not the test bot's fake pad): Steam Input may have reordered the controllers, so
			// the pad P1 was confirmed on may now belong to someone else. Forget it; it is learned again when both
			// players are seen playing on their own pads. Which controller feeds which pad is Steam's business.
			bool realChange = false;
			foreach (var d in fresh)
			{
				if (d.Name != BotPadName) realChange = true;
			}
			foreach (var d in seen)
			{
				if (d != null && d.Name != BotPadName && !pads.Contains(d)) realChange = true;
			}
			seen.Clear();
			foreach (var d in pads) seen.Add(d);
			if (realChange && !firstTime && (p1Confirmed || p1Home != null))
			{
				// The pad P1 was on may now be an empty seat: it is not "P1's known pad" until it speaks again.
				staleP1 = p1Prev;
				staleP1Tick = p1Prev != null ? p1Prev.LastInputTick : 0;
				p1Confirmed = false;
				p1Home = null;
				p2Old = null;
				p1Driving = null;
				blockedLogged = null;
				Plugin.Log.LogInfo("[Pad claim] the controller list changed: P1's pad is learned again (until then any pad that isn't P2's moves P1)");
			}
			InputDevice chosen = (InputDevice)p2DeviceProp.GetValue(null);
			if (!asked && p1Confirmed && p1Home != null && p1Home.IsAttached && chosen == p1Home)
			{
				// The mod handed P1's own confirmed pad to P2 (it thought P1 was on the keyboard): never.
				InputDevice alt = fresh.Count > 0 && fresh[fresh.Count - 1] != p1Home ? fresh[fresh.Count - 1] : InputDevice.Null;
				p2DeviceProp.SetValue(null, alt);
				HeroActions a2 = p2Actions();
				if (a2 != null)
				{
					a2.Device = alt;
					a2.ClearInputState();
				}
				p2Lost = alt == InputDevice.Null;
				watched = alt;
				watchedTick = alt != InputDevice.Null ? alt.LastInputTick : 0;
				lastP2Input = Time.unscaledTime;
				p2RealInput = false;
				Plugin.Log.LogInfo($"[Pad claim] reassignment fixed: the mod gave P1's pad to P2; P2 = {(alt == InputDevice.Null ? "none (waits for a button on a free pad)" : "'" + alt.Name + "' (just connected)")}");
				return;
			}
			if (firstTime || before == null || before == InputDevice.Null)
			{
				return;
			}
			if (asked && chosen != null && chosen != InputDevice.Null)
			{
				// The user changed P2Controller and reloaded (F5): the mod's pick is what was asked for.
				string setting = P2PadSetting();
				if (!string.IsNullOrEmpty(setting) && !setting.Equals("Auto", StringComparison.OrdinalIgnoreCase))
				{
					p2Lost = false;
					watched = chosen;
					watchedTick = chosen.LastInputTick;
					lastP2Input = Time.unscaledTime;
					p2RealInput = false;
					Plugin.Log.LogInfo($"[Pad claim] P2Controller '{setting}' asked in the config: P2 = '{chosen.Name}' kept as the mod chose");
					return;
				}
			}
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
			p2RealInput = false;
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
		p2DeviceGet = AccessTools.MethodDelegate<Func<InputDevice>>(p2DeviceProp.GetGetMethod(true));
		// The mod's own P1 exclusion of P2's pad (EnsureP1Exclusion), to know when our entry for that pad is redundant.
		MethodInfo share = AccessTools.PropertyGetter(coopInput, "SharePadWithP1");
		sharePad = share != null ? AccessTools.MethodDelegate<Func<bool>>(share) : null;
		modExcludedFrom = AccessTools.Field(coopInput, "excludedFrom");
		modExcludedDevice = AccessTools.Field(coopInput, "excludedDevice");
		if (sharePad == null || modExcludedFrom == null || modExcludedDevice == null)
		{
			Plugin.Log.LogWarning("[Pad claim] can't see the mod's P1 exclusion; P1's pad lock falls back to counting entries");
		}
		return AccessTools.Method(coopInput, "Tick");
	}

	private static bool IsPad(InputDevice d)
	{
		return d != null && d != InputDevice.Null && d.IsAttached && !d.Passive
			&& d.DeviceClass != InputDeviceClass.Keyboard && d.DeviceClass != InputDeviceClass.Mouse;
	}

	// Same numbering as the mod's "pad[i]" log lines (attached gamepads only, in InputManager order).
	private static int PadIndex(InputDevice d)
	{
		var devs = InputManager.Devices;
		int n = 0;
		for (int i = 0; i < devs.Count; i++)
		{
			InputDevice x = devs[i];
			if (!IsPad(x))
			{
				continue;
			}
			if (x == d)
			{
				return n;
			}
			n++;
		}
		return -1;
	}

	private static string Secs(float s) => float.IsInfinity(s) ? "never/no pad" : s.ToString("F0") + "s";

	// Does the mod itself exclude d from P1 right now (so our entry for d is a duplicate)?
	private static bool ModCovers(InputDevice d, List<InputDevice> ex)
	{
		if (modExcludedFrom != null && modExcludedDevice != null)
		{
			return ReferenceEquals(modExcludedFrom.GetValue(null), lockedOn) && ReferenceEquals(modExcludedDevice.GetValue(null), d);
		}
		int count = 0;
		for (int i = 0; i < ex.Count; i++)
		{
			if (ex[i] == d)
			{
				count++;
			}
		}
		return count >= 2;
	}

	private static void ReleaseLock(string why)
	{
		if (lockedOn != null)
		{
			for (int i = 0; i < locked.Count; i++)
			{
				lockedOn.ExcludeDevices.Remove(locked[i]);
			}
		}
		locked.Clear();
		lockedOn = null;
		if (lockActive)
		{
			lockActive = false;
			Plugin.Log.LogInfo("[Pad claim] P1's pad lock released (" + why + ")");
		}
	}

	// Keep every attached pad except P1's and P2's in P1's ExcludeDevices; only our own entries are touched.
	private static void ReconcileLock(HeroActions p1a, InputDevice p2)
	{
		string off = null;
		if (LockP1Pad == null || !LockP1Pad.Value)
		{
			off = "LockP1Pad is off";
		}
		else if (!p1Confirmed || p1Home == null || !p1Home.IsAttached)
		{
			off = "P1's pad isn't confirmed";
		}
		else if (p1a == null)
		{
			off = "P1's action set isn't available";
		}
		if (off != null)
		{
			ReleaseLock(off);
			return;
		}
		if (lockedOn != null && lockedOn != p1a)
		{
			ReleaseLock("P1's action set changed");
		}
		lockedOn = p1a;
		List<InputDevice> ex = p1a.ExcludeDevices;
		bool changed = false;
		bool added = false;
		for (int i = locked.Count - 1; i >= 0; i--)
		{
			InputDevice d = locked[i];
			bool drop;
			if (d == p2)
			{
				// Now P2's pad: the mod excludes it itself. Keep ours until the mod's entry is there (so P1 never
				// hears it in between), unless P1 is meant to share it.
				drop = (sharePad != null && sharePad()) || ModCovers(d, ex);
			}
			else
			{
				drop = d == null || !d.IsAttached || d.Passive || d == p1Home;
			}
			if (drop)
			{
				ex.Remove(d);
				locked.RemoveAt(i);
				changed = true;
			}
		}
		var devs = InputManager.Devices;
		for (int i = 0; i < devs.Count; i++)
		{
			InputDevice d = devs[i];
			if (!IsPad(d) || d == p1Home || d == p2 || locked.Contains(d))
			{
				continue;
			}
			ex.Add(d);
			locked.Add(d);
			changed = true;
			added = true;
		}
		if (added)
		{
			p1a.ClearInputState();
		}
		if (changed || !lockActive)
		{
			lockActive = true;
			Plugin.Log.LogInfo($"[Pad claim] P1 listens only to pad[{PadIndex(p1Home)}] '{p1Home.Name}'; {locked.Count} other pad(s) ignored for P1");
		}
	}

	// The pad P2 had before the last hand-over: a button on it takes P2 straight back
	// (undoes a hand-over caused by a bumped button on a spare pad).
	private static InputDevice p2Old;
	// True once P2's current pad has produced input itself (lastP2Input is also reset when the pad merely changes).
	private static bool p2RealInput;
	private static Func<InputDevice> p2DeviceGet;
	private const string BotPadName = "CoopFixesTestBot";

	private static void SetP1Home(InputDevice d, float now)
	{
		p1Home = d;
		p1Watched = d;
		p1WatchedTick = d != null ? d.LastInputTick : 0;
		lastP1Input = now;
	}

	private static void Postfix()
	{
		if (Enabled == null || !Enabled.Value)
		{
			ReleaseLock("ClaimPadWithButton is off");
			return;
		}
		if (!p2Exists())
		{
			ReleaseLock("P2 is gone");
			p1Confirmed = false;
			p1Home = null;
			p2Old = null;
			p1Driving = null;
			blockedLogged = null;
			return;
		}
		HeroActions actions = p2Actions();
		if (actions == null)
		{
			ReleaseLock("P2 has no action set");
			return;
		}
		float now = Time.unscaledTime;
		InputDevice p2 = p2DeviceGet();
		bool p2HasPad = p2 != null && p2 != InputDevice.Null && p2.IsAttached;
		if (p2 != watched)
		{
			watched = p2;
			watchedTick = p2HasPad ? p2.LastInputTick : 0;
			lastP2Input = now;
			p2RealInput = false;
		}
		else if (p2HasPad && p2.LastInputTick != watchedTick)
		{
			watchedTick = p2.LastInputTick;
			lastP2Input = now;
			p2RealInput = true;
		}
		InputHandler ih = p2InputHandler();
		HeroActions p1Actions = ih != null ? ih.inputActions : null;
		bool p1Valid = p1Actions != null && p1Actions != actions;
		InputDevice p1Now = p1Valid ? p1Actions.ActiveDevice : null;
		BindingSourceType p1NowType = p1Valid ? p1Actions.LastInputType : BindingSourceType.None;
		try
		{
			if (p1Home != null && !p1Home.IsAttached)
			{
				p1Home = null;
				p1Confirmed = false;
				Plugin.Log.LogInfo("[Pad claim] P1's remembered pad went away");
			}
			bool bothPlaying = p2HasPad && now - lastP2Input < IdleSeconds.Value;
			if (bothPlaying && p2RealInput && !p1Confirmed && p1Now != null && p1Now != InputDevice.Null && p1Now.IsAttached && p1Now != p2
				&& p1Now == p1Prev && p1NowType == BindingSourceType.DeviceBindingSource)
			{
				// Both play on their own pads: the pad P1 is using is P1's. Once confirmed it stays until it goes away.
				SetP1Home(p1Now, now);
				p1Confirmed = true;
				Plugin.Log.LogInfo($"[Pad claim] P1's pad confirmed: pad[{PadIndex(p1Now)}] '{p1Now.Name}'");
			}
			// Where P1's player really is: the pad P1's action set was on last frame (this frame's may already be
			// a free pad P2 is pressing).
			if (p1Driving != null && !p1Driving.IsAttached)
			{
				p1Driving = null;
			}
			if (p1Prev != null && p1Prev != InputDevice.Null && p1Prev.IsAttached && p1Prev != p2
				&& p1PrevType == BindingSourceType.DeviceBindingSource && p1Prev.Name != BotPadName && p1Prev != p1Driving)
			{
				p1Driving = p1Prev;
				p1DrivingTick = p1Prev.LastInputTick;
				lastDrivingInput = now;
				drivingSince = now;
			}
			else if (p1Driving != null && p1Driving.LastInputTick != p1DrivingTick)
			{
				p1DrivingTick = p1Driving.LastInputTick;
				lastDrivingInput = now;
			}
			if (p1Confirmed && bothPlaying && p2RealInput && p1Home != null && p1Driving != null && p1Driving != p1Home && p1Driving != p2 && p1Driving != p2Old
				&& p1Now == p1Driving && p1Prev == p1Driving && now - lastDrivingInput < IdleSeconds.Value
				&& now - lastP1Input > GhostSeconds && now - drivingSince > GhostSeconds)
			{
				// P2 plays on its own pad, P1's hero has been moved by one other pad for over a minute and the pad
				// confirmed for P1 has been silent all that time: Steam Input moved P1's controller to this pad.
				// Without this, every button on it while P2 stands still would hand it to P2 (the players' controls
				// swap for a moment). Never the pad P2 just left: a button on that one takes P2 back.
				Plugin.Log.LogInfo($"[Pad claim] P1's pad moved: pad[{PadIndex(p1Home)}] silent for {Secs(now - lastP1Input)} while pad[{PadIndex(p1Driving)}] '{p1Driving.Name}' moves P1 and P2 plays on pad[{PadIndex(p2)}]; P1's pad is now pad[{PadIndex(p1Driving)}]");
				SetP1Home(p1Driving, now);
				blockedLogged = null;
			}
			if (p1Home != p1Watched)
			{
				SetP1Home(p1Home, now);
			}
			else if (p1Home != null && p1Home.IsAttached && p1Home.LastInputTick != p1WatchedTick)
			{
				p1WatchedTick = p1Home.LastInputTick;
				lastP1Input = now;
			}
			if (bothPlaying && !p1Confirmed)
			{
				return;
			}
			bool p1OnKeys = p1PrevType == BindingSourceType.KeyBindingSource || p1PrevType == BindingSourceType.MouseBindingSource;
			float p2Idle = p2HasPad ? now - lastP2Input : float.PositiveInfinity;
			// P1 on the keyboard counts as P1 being there: pads that wake up are P2's.
			float p1Idle = p1OnKeys ? 0f : (p1Home != null && p1Home.IsAttached ? now - lastP1Input : float.PositiveInfinity);
			if (p2HasPad && p2.Name == BotPadName)
			{
				return; // the test bot holds P2: no hand-overs
			}
			// P1's known pad: the confirmed/remembered one, else (not confirmed) the one P1 was using last frame
			// (this frame's may already be the free pad P2 is pressing).
			InputDevice known = p1Home;
			if (staleP1 != null && (p1Prev != staleP1 || staleP1.LastInputTick != staleP1Tick))
			{
				staleP1 = null; // P1 moved on, or that pad gave input again
			}
			if (known == null && !p1Confirmed && p1Prev != null && p1Prev != InputDevice.Null && p1Prev.IsAttached && p1Prev != p2 && p1Prev != staleP1)
			{
				known = p1Prev;
			}
			var devs = InputManager.Devices;
			for (int i = 0; i < devs.Count; i++)
			{
				InputDevice d = devs[i];
				if (!IsPad(d) || d == p2 || d == known || !d.AnyButtonWasPressed)
				{
					continue;
				}
				if (p1Confirmed && d != p2Old && d == p1Driving && drivingSince < lastP2Input && p2RealInput && p2Idle < GhostSeconds && p1Idle > p2Idle)
				{
					// Not a free pad: it is the one moving P1's hero, P1's confirmed pad has been silent for longer
					// than P2's, and P2's own pad was in use a moment ago. This is P1's player pressing a button.
					if (blockedLogged != d)
					{
						blockedLogged = d;
						Plugin.Log.LogInfo($"[Pad claim] a button on pad[{PadIndex(d)}] '{d.Name}' ignored: that pad is moving P1 (P1's confirmed pad[{PadIndex(p1Home)}] silent for {Secs(p1Idle)}, P2's pad[{PadIndex(p2)}] for {Secs(p2Idle)})");
					}
					continue;
				}
				if (p1Confirmed)
				{
					// A free pad woke up. A button on it never changes P1's pad (only the re-learning above does; the player reorders pads in Steam Input if
					// needed): the pad is P2's once P2's own has been silent for a moment, or at once if it is the
					// pad P2 had before.
					if (d != p2Old && p2Idle < IdleSeconds.Value)
					{
						continue;
					}
				}
				else if (known == null)
				{
					// No pad known for P1. If P2 still has a pad (only idle), or P1 wasn't on keyboard/mouse, this
					// press is P1's: remember it; the next press on ANOTHER pad will go to P2. But a P2 pad silent
					// for over a minute is a ghost (Steam Input keeps a sleeping pad "attached"): P2 takes this one.
					if ((p2HasPad && p2Idle <= GhostSeconds) || (!p2HasPad && !p1OnKeys))
					{
						p1Home = d;
						known = d;
						Plugin.Log.LogInfo($"[Pad claim] '{d.Name}' taken as P1's pad (P1 had none known)");
						continue;
					}
				}
				else
				{
					p1Home = known;
				}
				bool p2Back = d == p2Old;
				p2Old = p2Back ? null : (p2HasPad ? p2 : null);
				p2DeviceProp.SetValue(null, d);
				actions.Device = d;
				actions.ClearInputState();
				string why = p2Back ? "P2's previous pad" : p2HasPad ? (p2Idle > GhostSeconds && known == null && !p1Confirmed ? "P2's pad silent for over a minute, taken as a ghost" : "P2's pad idle") : "P2 had no pad";
				watched = d;
				watchedTick = d.LastInputTick;
				lastP2Input = now;
				p2RealInput = true;
				Plugin.Log.LogInfo($"[Pad claim] a button on pad[{PadIndex(d)}] '{d.Name}' (not P1's pad) gave it to P2 ({why}; P2's pad silent for {Secs(p2Idle)}, P1's for {Secs(p1Idle)}; P1 is on '{known?.Name ?? "keyboard/none"}' pad[{PadIndex(known)}], last moved by pad[{PadIndex(p1Driving)}]; P2 was on pad[{PadIndex(p2)}])");
				p2 = d;
				return;
			}
		}
		finally
		{
			ReconcileLock(p1Valid ? p1Actions : null, p2);
			p1Prev = p1Now;
			p1PrevType = p1NowType;
		}
	}
}
