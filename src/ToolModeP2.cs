// P2's own mode for tools with two or more modes (the electric tool you transform with X in the inventory, and any other
// ToolItemToggleState / ToolItemCycleState). The game keeps that mode in ONE PlayerData field per tool (statePdBool /
// statePdInt), so P2 transforming her tool also transformed P1's.
//
// The base mod already gives P2 her own build by swapping P2's crest/tools/charges into PlayerData whenever "P2's build is
// in" (CoopBuild.Exchange, private; P2BuildIn = P2 context, P2 editing her tools pane, or a P2 scope such as her HUD read).
// Here each tool's mode field is swapped in that same Exchange, so every reader of the field (CurrentState, Usage, the HUD
// and inventory sprites, DoToggle, and any FSM that reads the PlayerData field by name) sees P2's value exactly when P2's
// build is in, and P1's otherwise. P2's value starts as P1's the first time P2's build comes in.
//
// Saved next to the mod's P2 build file, per save slot: BepInEx/config/SilksongCoop/P2ToolModes_slotN.txt
// ("toolName=value" lines), written when the mod saves P2's build. The game save keeps P1's value (CoopBuild.ApplyP1Values).
// Applied from Plugin.Awake (Install). Any binding failure: one warning, nothing patched, the mode stays shared as in vanilla. Log: [Tool mode].
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

// Not a [HarmonyPatch] class: Plugin.Awake calls Install(harmony) so all hooks go on together or not at all.
internal static class ToolModeP2
{
	internal static ConfigEntry<bool> Enabled;

	// True once every hook is applied; the HUD fallback in HudSpool is gated on it.
	internal static bool On => p2BuildIn != null;

	private sealed class Entry
	{
		public string Tool;
		public string FieldName;
		public bool IsInt;
		public AccessTools.FieldRef<PlayerData, bool> B;
		public AccessTools.FieldRef<PlayerData, int> I;
		// Cycle tools: number of states (-1 if unknown); a loaded value must be below it.
		public int StateCount = -1;
		// The value that is NOT in PlayerData right now (P1's while P2's value is in, P2's otherwise).
		public int Other;
		public bool Known;
		// P2's value is in PlayerData. Per entry, so a swap is never a blind toggle.
		public bool P2InPd;
	}

	private static readonly List<Entry> entries = new List<Entry>();
	private static bool session;
	private static int profile;

	private static Func<bool> p2BuildIn;
	private static Func<bool> buildActive;
	private static AccessTools.FieldRef<ToolItemToggleState, string> toggleField;
	private static AccessTools.FieldRef<ToolItemCycleState, string> cycleField;

	internal static void Install(Harmony harmony)
	{
		if (Enabled == null || !Enabled.Value)
		{
			Plugin.Log.LogInfo("[Tool mode] OwnToolModeForP2 is off: tool modes stay shared by both players");
			return;
		}
		var done = new List<KeyValuePair<MethodBase, MethodInfo>>();
		try
		{
			Type build = AccessTools.TypeByName("SilksongCoop.CoopBuild") ?? throw new Exception("SilksongCoop.CoopBuild not found");
			Func<bool> inGetter = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(build, "P2BuildIn") ?? throw new Exception("CoopBuild.P2BuildIn not found"));
			buildActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(build, "Active") ?? throw new Exception("CoopBuild.Active not found"));
			toggleField = AccessTools.FieldRefAccess<ToolItemToggleState, string>("statePdBool");
			cycleField = AccessTools.FieldRefAccess<ToolItemCycleState, string>("statePdInt");
			var hooks = new (MethodBase target, string patch, bool finalizer)[]
			{
				(Need(AccessTools.Method(build, "Exchange", new[] { typeof(PlayerData) }), "CoopBuild.Exchange(PlayerData)"), nameof(ExchangeFinalizer), true),
				(Need(AccessTools.Method(build, "ApplyP1Values", new[] { typeof(PlayerData) }), "CoopBuild.ApplyP1Values(PlayerData)"), nameof(AfterApplyP1Values), false),
				(Need(AccessTools.Method(build, "Save", Type.EmptyTypes), "CoopBuild.Save()"), nameof(AfterSave), false),
				(Need(AccessTools.Method(build, "OnP2Spawned", new[] { typeof(GameManager) }), "CoopBuild.OnP2Spawned(GameManager)"), nameof(AfterSpawned), false),
				(Need(AccessTools.Method(build, "Clear", Type.EmptyTypes), "CoopBuild.Clear()"), nameof(AfterClear), true),
				(Need(AccessTools.Method(typeof(ToolItemToggleState), nameof(ToolItemToggleState.DoToggle), new[] { typeof(bool).MakeByRefType() }), "ToolItemToggleState.DoToggle"), nameof(AfterToggle), false),
				(Need(AccessTools.Method(typeof(ToolItemCycleState), nameof(ToolItemCycleState.DoToggle), new[] { typeof(bool).MakeByRefType() }), "ToolItemCycleState.DoToggle"), nameof(AfterCycle), false),
			};
			foreach (var (target, patch, finalizer) in hooks)
			{
				MethodInfo m = AccessTools.Method(typeof(ToolModeP2), patch);
				if (finalizer)
				{
					harmony.Patch(target, finalizer: new HarmonyMethod(m));
				}
				else
				{
					harmony.Patch(target, postfix: new HarmonyMethod(m));
				}
				done.Add(new KeyValuePair<MethodBase, MethodInfo>(target, m));
			}
			p2BuildIn = inGetter;
			Plugin.Log.LogInfo($"[Tool mode] {done.Count} hooks applied: P2 gets her own mode for tools with modes");
		}
		catch (Exception e)
		{
			foreach (var kv in done)
			{
				try { harmony.Unpatch(kv.Key, kv.Value); } catch { }
			}
			p2BuildIn = null;
			Plugin.Log.LogWarning("[Tool mode] couldn't bind, tool modes stay shared by both players: " + e.Message);
		}
	}

	private static MethodBase Need(MethodBase m, string what) => m ?? throw new Exception(what + " not found");

	private static bool P2In()
	{
		return p2BuildIn != null && p2BuildIn();
	}

	private static int Read(PlayerData pd, Entry e)
	{
		return e.IsInt ? e.I(pd) : (e.B(pd) ? 1 : 0);
	}

	private static void Write(PlayerData pd, Entry e, int value)
	{
		if (e.IsInt)
		{
			e.I(pd) = value;
		}
		else
		{
			e.B(pd) = value != 0;
		}
	}

	private static string FilePath => Path.Combine(BepInEx.Paths.ConfigPath, "SilksongCoop", $"P2ToolModes_slot{profile}.txt");

	// Start of a co-op session: list the tools with modes and load P2's saved values for this slot.
	private static void AfterSpawned(GameManager gm)
	{
		// A Clear that threw before its swap back never reached AfterClear: put P1's values back before dropping them.
		if (entries.Count > 0 && PlayerData.instance != null)
		{
			RestoreP1(PlayerData.instance);
		}
		session = false;
		entries.Clear();
		try
		{
			if (!buildActive() || PlayerData.instance == null || gm == null)
			{
				Plugin.Log.LogInfo("[Tool mode] P2 has no own build (P2OwnBuild off or it failed), tool modes stay shared");
				return;
			}
			if (P2In())
			{
				Plugin.Log.LogWarning("[Tool mode] P2's build is already in at spawn, tool modes stay shared this session");
				return;
			}
			profile = gm.profileID;
			var seen = new HashSet<string>();
			foreach (ToolItem tool in ToolItemManager.GetAllTools())
			{
				string field = null;
				bool isInt = false;
				int count = -1;
				if (tool is ToolItemToggleState toggle)
				{
					field = toggleField(toggle);
				}
				else if (tool is ToolItemCycleState cycle)
				{
					field = cycleField(cycle);
					isInt = true;
					if (Traverse.Create(cycle).Field("states").GetValue() is Array states)
					{
						count = states.Length;
					}
				}
				if (string.IsNullOrEmpty(field) || !seen.Add(field))
				{
					continue;
				}
				FieldInfo fi = AccessTools.Field(typeof(PlayerData), field);
				if (fi == null || fi.IsStatic || fi.FieldType != (isInt ? typeof(int) : typeof(bool)))
				{
					Plugin.Log.LogInfo($"[Tool mode] '{tool.name}': its state '{field}' is not a PlayerData {(isInt ? "int" : "bool")} field (a property?); that tool's mode stays shared");
					continue;
				}
				var e = new Entry { Tool = tool.name, FieldName = field, IsInt = isInt, StateCount = count };
				if (isInt)
				{
					e.I = AccessTools.FieldRefAccess<PlayerData, int>(fi);
				}
				else
				{
					e.B = AccessTools.FieldRefAccess<PlayerData, bool>(fi);
				}
				entries.Add(e);
			}
			int loaded = Load();
			session = entries.Count > 0;
			var names = new StringBuilder();
			foreach (Entry e in entries)
			{
				names.Append(names.Length > 0 ? ", " : "").Append(e.Tool).Append(" (").Append(e.FieldName).Append(')');
			}
			Plugin.Log.LogInfo($"[Tool mode] P2 keeps her own mode for {entries.Count} tool(s): {names}; {loaded} loaded from {FilePath}");
		}
		catch (Exception e)
		{
			session = false;
			entries.Clear();
			Plugin.Log.LogWarning("[Tool mode] couldn't set up, tool modes stay shared this session: " + e.Message);
		}
	}

	private static int Load()
	{
		string path = FilePath;
		if (!File.Exists(path))
		{
			return 0;
		}
		int n = 0;
		foreach (string line in File.ReadAllLines(path))
		{
			int eq = line.LastIndexOf('=');
			if (eq <= 0 || !int.TryParse(line.Substring(eq + 1).Trim(), out int v))
			{
				continue;
			}
			string tool = line.Substring(0, eq).Trim();
			foreach (Entry e in entries)
			{
				if (e.Tool != tool)
				{
					continue;
				}
				if (e.IsInt && (v < 0 || (e.StateCount > 0 && v >= e.StateCount)))
				{
					Plugin.Log.LogInfo($"[Tool mode] saved state {v} of '{tool}' is out of range, P2 starts with P1's");
					continue;
				}
				e.Other = e.IsInt ? v : (v != 0 ? 1 : 0);
				e.Known = true;
				n++;
			}
		}
		return n;
	}

	// The mod swapped (or tried to swap) P1's and P2's builds in PlayerData. A finalizer, so it also runs when Exchange
	// threw after flipping its flag: each entry is brought to whatever P2BuildIn says now, never blindly toggled.
	private static void ExchangeFinalizer(PlayerData pd)
	{
		if (session && pd != null)
		{
			Sync(pd);
		}
	}

	private static void Sync(PlayerData pd)
	{
		bool want = P2In();
		try
		{
			foreach (Entry e in entries)
			{
				if (e.P2InPd == want)
				{
					continue;
				}
				if (!e.Known)
				{
					// First time P2's build comes in: P2 starts with P1's value (nothing changes in PlayerData).
					if (want)
					{
						e.Other = Read(pd, e);
						e.Known = true;
						e.P2InPd = true;
					}
					continue;
				}
				int inPd = Read(pd, e);
				Write(pd, e, e.Other);
				e.Other = inPd;
				e.P2InPd = want;
			}
		}
		catch (Exception ex)
		{
			RestoreP1(pd);
			session = false;
			Plugin.Log.LogWarning("[Tool mode] swap failed, P1's modes put back; tool modes stay shared from now on: " + ex.Message);
		}
	}

	// Puts P1's value back in PlayerData for every entry that holds P2's.
	private static void RestoreP1(PlayerData pd)
	{
		foreach (Entry e in entries)
		{
			if (!e.P2InPd)
			{
				continue;
			}
			try
			{
				int p2 = Read(pd, e);
				Write(pd, e, e.Other);
				e.Other = p2;
				e.P2InPd = false;
			}
			catch (Exception ex)
			{
				Plugin.Log.LogWarning($"[Tool mode] couldn't put P1's mode of '{e.Tool}' back: " + ex.Message);
			}
		}
	}

	// The game save gets P1's values even when it is taken while P2's are in.
	private static void AfterApplyP1Values(PlayerData copy)
	{
		// Not gated on the session: after a failed swap an entry may still hold P2's value.
		if (copy == null)
		{
			return;
		}
		try
		{
			foreach (Entry e in entries)
			{
				if (e.P2InPd)
				{
					Write(copy, e, e.Other);
				}
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tool mode] couldn't put P1's tool modes in the save: " + e.Message);
		}
	}

	private static void AfterSave()
	{
		PlayerData pd = PlayerData.instance;
		if (!session || pd == null)
		{
			return;
		}
		try
		{
			var sb = new StringBuilder();
			foreach (Entry e in entries)
			{
				if (e.Known)
				{
					sb.Append(e.Tool).Append('=').Append(e.P2InPd ? Read(pd, e) : e.Other).Append('\n');
				}
			}
			// Atomic, like the mod's own Save: .tmp, then replace.
			string path = FilePath;
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			string tmp = path + ".tmp";
			File.WriteAllText(tmp, sb.ToString());
			if (File.Exists(path))
			{
				File.Replace(tmp, path, null);
			}
			else
			{
				File.Move(tmp, path);
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tool mode] couldn't save P2's tool modes: " + e.Message);
		}
	}

	// A finalizer, so it also runs when Clear throws. Clear saves (AfterSave) and swaps P1's build back (ExchangeFinalizer) before this runs; anything still holding
	// P2's value (a failed swap) gets P1's back here.
	private static void AfterClear()
	{
		if (entries.Count > 0 && PlayerData.instance != null)
		{
			RestoreP1(PlayerData.instance);
		}
		session = false;
		entries.Clear();
	}

	private static Entry Find(string field)
	{
		foreach (Entry e in entries)
		{
			if (e.FieldName == field)
			{
				return e;
			}
		}
		return null;
	}

	private static void AfterToggle(ToolItemToggleState __instance, bool __result)
	{
		if (!session || !__result || !P2In())
		{
			return;
		}
		Entry e = Find(toggleField(__instance));
		if (e == null || !e.P2InPd)
		{
			return;
		}
		bool p2 = Read(PlayerData.instance, e) != 0;
		Plugin.Log.LogInfo($"[Tool mode] P2 switched '{__instance.name}' to {(p2 ? "on" : "off")} (P1 keeps {(e.Other != 0 ? "on" : "off")})");
	}

	private static void AfterCycle(ToolItemCycleState __instance, bool __result)
	{
		if (!session || !__result || !P2In())
		{
			return;
		}
		Entry e = Find(cycleField(__instance));
		if (e == null || !e.P2InPd)
		{
			return;
		}
		Plugin.Log.LogInfo($"[Tool mode] P2 switched '{__instance.name}' to state {Read(PlayerData.instance, e)} (P1 keeps state {e.Other})");
	}

	// For the HUD's sprite -> tool lookup (HudSpool): a tool with modes whose HUD sprite in any mode is this one.
	// HudSpriteBase read outside P2's build only gives P1's mode, and P2's icon can be the other mode's.
	internal static ToolItem ToolWithStateSprite(Sprite icon)
	{
		if (!On || icon == null)
		{
			return null;
		}
		try
		{
			foreach (ToolItem tool in ToolItemManager.GetAllTools())
			{
				if (tool is ToolItemToggleState)
				{
					var t = Traverse.Create(tool);
					if (HasSprite(t.Field("offState"), icon) || HasSprite(t.Field("onState"), icon))
					{
						return tool;
					}
				}
				else if (tool is ToolItemCycleState)
				{
					if (Traverse.Create(tool).Field("states").GetValue() is Array states)
					{
						foreach (object s in states)
						{
							if (s != null && HasSprite(Traverse.Create(s), icon))
							{
								return tool;
							}
						}
					}
				}
			}
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Tool mode] HUD sprite lookup failed: " + e.Message);
		}
		return null;
	}

	private static bool HasSprite(Traverse state, Sprite icon)
	{
		return state.Field("HudSprite").GetValue<Sprite>() == icon || state.Field("HudSpritePoison").GetValue<Sprite>() == icon;
	}
}
