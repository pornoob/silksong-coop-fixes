// Diagnóstico de asignaciones (solo observación). Con el GC del juego deshabilitado casi todo el tiempo,
// GC.GetTotalMemory(false) crece de forma monótona entre colecciones: su delta mide lo asignado.
// - Total por cuadro (Tick, una vez por cuadro desde Plugin.Update).
// - Nuestros ticks (Plugin.Run) y los Update/LateUpdate/FixedUpdate/OnGUI de los MonoBehaviour de TODOS los plugins
//   (parches Harmony de medición, id "silksongcoop.allocdiag").
// - Informe "[Alloc]" cada 60 s con las 12 entradas mayores y lo no atribuido (el juego + parches de mods en métodos del juego).
// - Líneas "[Alloc startup]" en el arranque: Awake de EarlySkip y de Plugin, Awake de cada plugin que carga después de
//   EarlySkip (StartupWatch), primer Update y los 5 primeros sceneLoaded.
// Todo se enciende con [Debug] MemoryLog; con él apagado no se parchea ni se mide nada.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

internal static class AllocDiag
{
	private const float MB = 1024f * 1024f;
	private const float ReportSeconds = 60f;
	private const int TopN = 12;

	// Measuring on (MemoryLog). Read on the hot path; refreshed every Tick.
	internal static bool On;

	internal struct Mark
	{
		public long Bytes;
		public int Gc;
		public int Depth;
	}

	// Accumulators, indexed by key slot (no boxing, no allocation on the hot path).
	private static string[] names = new string[64];
	private static long[] bytes = new long[64];
	private static int count;
	private static readonly Dictionary<string, int> byName = new Dictionary<string, int>();
	// Keyed by the method handle (long: no boxing), so it doesn't depend on reflection objects being the same instance.
	private static readonly Dictionary<long, int> byMethod = new Dictionary<long, int>();
	private static MethodBase lastMethod;
	private static int lastMethodSlot;

	// Nesting depth of measured sections; only depth-0 sections count toward "measured callbacks".
	private static int depth;
	private static long topLevel;

	// Per-frame total.
	private static long prevTotal = -1;
	private static int prevGc = -1;
	private static long frameBytes;
	private static int frames, skippedFrames;
	private static float windowStart = -1f;
	private static int windowGc0;

	private static bool started, patched;
	private static float patchAt = -1f;
	private static int sceneLines;

	private static readonly HashSet<string> warned = new HashSet<string>();

	private static void Warn(string part, Exception e)
	{
		if (warned.Add(part))
		{
			Plugin.Log.LogWarning($"[Alloc] part '{part}' failed, left out: {e.GetType().Name}: {e.Message}");
		}
	}

	// ---- Slots --------------------------------------------------------------------------------------------

	private static int NewSlot(string name)
	{
		if (count == names.Length)
		{
			Array.Resize(ref names, count * 2);
			Array.Resize(ref bytes, count * 2);
		}
		names[count] = name;
		return count++;
	}

	private static int SlotFor(string name)
	{
		if (!byName.TryGetValue(name, out int s))
		{
			s = NewSlot(name);
			byName[name] = s;
		}
		return s;
	}

	// ---- Measuring (hot path) -------------------------------------------------------------------------------

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Mark Begin()
	{
		Mark m;
		m.Depth = depth++;
		m.Gc = GC.CollectionCount(0);
		m.Bytes = GC.GetTotalMemory(false);
		return m;
	}

	private static void EndSlot(int slot, Mark m)
	{
		long now = GC.GetTotalMemory(false);
		depth = m.Depth;
		long d = now - m.Bytes;
		if (d < 0 || GC.CollectionCount(0) != m.Gc)
		{
			return;
		}
		bytes[slot] += d;
		if (m.Depth == 0)
		{
			topLevel += d;
		}
	}

	// Our ticks (Plugin.Run). name is a literal: the lookup doesn't allocate.
	internal static void End(string name, Mark m)
	{
		EndSlot(SlotFor(name), m);
	}

	// Harmony prefix/postfix shared by every patched plugin callback.
	private static void CallbackPrefix(out Mark __state)
	{
		if (!On)
		{
			__state = default;
			__state.Bytes = -1;
			return;
		}
		__state = Begin();
	}

	private static void CallbackPostfix(Mark __state, MethodBase __originalMethod)
	{
		if (__state.Bytes < 0)
		{
			return;
		}
		int slot;
		if ((object)__originalMethod == lastMethod)
		{
			slot = lastMethodSlot;
		}
		else if (__originalMethod != null && byMethod.TryGetValue((long)__originalMethod.MethodHandle.Value, out slot))
		{
			lastMethod = __originalMethod;
			lastMethodSlot = slot;
		}
		else
		{
			depth = __state.Depth;
			return;
		}
		EndSlot(slot, __state);
	}

	// ---- Tick and report ------------------------------------------------------------------------------------

	internal static void Init()
	{
		On = Plugin.MemoryLog != null && Plugin.MemoryLog.Value;
		if (On)
		{
			Startup("Plugin.Awake end", Plugin.Log);
			try
			{
				SceneManager.sceneLoaded += OnSceneLoaded;
			}
			catch (Exception e)
			{
				Warn("sceneLoaded", e);
			}
		}
	}

	private static void OnSceneLoaded(Scene s, LoadSceneMode mode)
	{
		if (!On || sceneLines >= 5)
		{
			return;
		}
		sceneLines++;
		Startup($"sceneLoaded #{sceneLines} '{s.name}' ({mode})", Plugin.Log);
	}

	public static void Tick()
	{
		StartupWatch.Stop(); // the Chainloader is done by the first Update
		On = Plugin.MemoryLog != null && Plugin.MemoryLog.Value;
		depth = 0; // a callback that threw leaves depth raised: reset at each frame
		if (!On)
		{
			prevTotal = -1;
			return;
		}
		float now = Time.realtimeSinceStartup;
		if (!started)
		{
			started = true;
			Startup("first Update", Plugin.Log);
			patchAt = now + 2f;
			windowStart = now;
			windowGc0 = GC.CollectionCount(0);
		}
		if (!patched && now >= patchAt)
		{
			patched = true;
			try
			{
				PatchPlugins();
			}
			catch (Exception e)
			{
				Warn("patch plugins", e);
			}
		}

		long total = GC.GetTotalMemory(false);
		int gc = GC.CollectionCount(0);
		if (prevTotal >= 0)
		{
			long d = total - prevTotal;
			if (d >= 0 && gc == prevGc)
			{
				frameBytes += d;
				frames++;
			}
			else
			{
				skippedFrames++;
			}
		}
		prevTotal = total;
		prevGc = gc;

		if (now - windowStart >= ReportSeconds)
		{
			try
			{
				Report(now, gc);
			}
			catch (Exception e)
			{
				Warn("report", e);
			}
			windowStart = now;
			windowGc0 = gc;
			frameBytes = 0;
			frames = skippedFrames = 0;
			topLevel = 0;
			Array.Clear(bytes, 0, bytes.Length);
			// The report allocated: don't count it in the next frame.
			prevTotal = GC.GetTotalMemory(false);
		}
	}

	private static void Report(float now, int gc)
	{
		int fr = Math.Max(1, frames);
		var order = new List<int>(count);
		for (int i = 0; i < count; i++)
		{
			if (bytes[i] > 0)
			{
				order.Add(i);
			}
		}
		order.Sort((a, b) => bytes[b].CompareTo(bytes[a]));
		var sb = new StringBuilder(1024);
		sb.Append("[Alloc] ").Append((now - windowStart).ToString("0")).Append(" s, ").Append(frames).Append(" frames");
		if (skippedFrames > 0)
		{
			sb.Append(" (+").Append(skippedFrames).Append(" skipped)");
		}
		sb.Append(", gc0 ").Append(gc - windowGc0)
			.Append(": total ").Append((frameBytes / MB).ToString("0.0")).Append(" MB (").Append((frameBytes / 1024f / fr).ToString("0.0")).Append(" KB/frame)")
			.Append("; measured callbacks ").Append((topLevel / MB).ToString("0.0")).Append(" MB; top: ");
		for (int k = 0; k < order.Count && k < TopN; k++)
		{
			int i = order[k];
			sb.Append(k > 0 ? ", " : "").Append(names[i]).Append(' ').Append((bytes[i] / MB).ToString("0.00")).Append(" MB (")
				.Append((bytes[i] / 1024f / fr).ToString("0.0")).Append(')');
		}
		if (order.Count == 0)
		{
			sb.Append("none");
		}
		sb.Append("; unattributed ").Append(((frameBytes - topLevel) / MB).ToString("0.0")).Append(" MB");
		Plugin.Log.LogInfo(sb.ToString());
	}

	// ---- Patching every plugin's MonoBehaviour callbacks ---------------------------------------------------

	private static readonly string[] Callbacks = { "Update", "LateUpdate", "FixedUpdate", "OnGUI" };

	private static bool ReferencesUnity(Assembly a)
	{
		foreach (AssemblyName r in a.GetReferencedAssemblies())
		{
			if (r.Name == "UnityEngine" || r.Name == "UnityEngine.CoreModule")
			{
				return true;
			}
		}
		return false;
	}

	private static Type[] TypesOf(Assembly a)
	{
		try
		{
			return a.GetTypes();
		}
		catch (ReflectionTypeLoadException e)
		{
			return e.Types ?? Type.EmptyTypes;
		}
	}

	internal static string LocationOf(Assembly a)
	{
		try
		{
			return a.IsDynamic ? null : a.Location;
		}
		catch
		{
			return null;
		}
	}

	internal static bool UnderPlugins(string loc)
	{
		if (string.IsNullOrEmpty(loc))
		{
			return false;
		}
		try
		{
			string root = Path.GetFullPath(Paths.PluginPath).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
			return Path.GetFullPath(loc).StartsWith(root, StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static void PatchPlugins()
	{
		var assemblies = new List<Assembly>();
		foreach (PluginInfo info in Chainloader.PluginInfos.Values)
		{
			Assembly a = info?.Instance != null ? info.Instance.GetType().Assembly : null;
			if (a != null && !assemblies.Contains(a))
			{
				assemblies.Add(a);
			}
		}
		foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
		{
			if (!assemblies.Contains(a) && UnderPlugins(LocationOf(a)))
			{
				assemblies.Add(a);
			}
		}

		var harmony = new Harmony("silksongcoop.allocdiag");
		var prefix = new HarmonyMethod(AccessTools.Method(typeof(AllocDiag), nameof(CallbackPrefix)));
		var postfix = new HarmonyMethod(AccessTools.Method(typeof(AllocDiag), nameof(CallbackPostfix)));
		var ok = new List<string>();
		var failed = new List<string>();
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		foreach (Assembly a in assemblies)
		{
			if (a.IsDynamic || !ReferencesUnity(a))
			{
				continue;
			}
			string an = a.GetName().Name;
			foreach (Type t in TypesOf(a))
			{
				try
				{
					if (t == null || t.ContainsGenericParameters || !typeof(MonoBehaviour).IsAssignableFrom(t))
					{
						continue;
					}
				}
				catch
				{
					continue;
				}
				foreach (string cb in Callbacks)
				{
					if (t == typeof(Plugin) && (cb == "Update" || cb == "LateUpdate"))
					{
						continue; // measured tick by tick through Plugin.Run
					}
					string key = an + ":" + t.Name + "." + cb;
					try
					{
						MethodInfo m = t.GetMethod(cb, Flags, null, Type.EmptyTypes, null);
						if (m == null || m.IsAbstract || m.IsGenericMethodDefinition)
						{
							continue;
						}
						int slot = NewSlot(key);
						byMethod[(long)m.MethodHandle.Value] = slot;
						harmony.Patch(m, prefix: prefix, postfix: postfix);
						ok.Add(key);
					}
					catch (Exception e)
					{
						failed.Add(key + " (" + e.GetType().Name + ": " + e.Message + ")");
					}
				}
			}
		}
		Plugin.Log.LogInfo($"[Alloc] measuring {ok.Count} plugin callbacks in {assemblies.Count} assemblies: {string.Join(", ", ok)}");
		if (failed.Count > 0)
		{
			Plugin.Log.LogWarning($"[Alloc] could not patch {failed.Count}: {string.Join("; ", failed)}");
		}
	}

	// ---- Startup lines --------------------------------------------------------------------------------------

	internal static void Startup(string where, BepInEx.Logging.ManualLogSource log)
	{
		try
		{
			long managed = GC.GetTotalMemory(false);
			long mono = -1;
			try
			{
				mono = Profiler.GetMonoHeapSizeLong();
			}
			catch
			{
			}
			log?.LogInfo($"[Alloc startup] {where}: managed {(managed / MB):0.0} MB, mono heap {(mono < 0 ? "n/a" : (mono / MB).ToString("0.0"))}, gc0 {GC.CollectionCount(0)}, t={Time.realtimeSinceStartup:0.0}s");
		}
		catch
		{
		}
	}
}

// Startup line before/after the Awake of every plugin that loads after EarlySkip.
// Chainloader.Start loads each plugin's DLL (Assembly.LoadFile) right before AddComponent, inside a loop that is
// already running, so the loop itself can't be patched. Instead: an AppDomain.AssemblyLoad handler sees each plugin
// DLL as it loads and patches the declared Awake of its [BepInPlugin] types (prefix/postfix) before AddComponent
// runs it. Plugin DLLs already loaded (ours) are patched at once. Everything is in try/catch (an exception escaping
// the AssemblyLoad handler could make that plugin fail to load), and it is all undone at the first Update.
internal static class StartupWatch
{
	private static Harmony harmony;
	private static BepInEx.Logging.ManualLogSource log;
	private static bool active;
	private static readonly HashSet<Type> done = new HashSet<Type>();
	private static readonly List<string> noAwake = new List<string>();

	// MemoryLog of the main plugin, read from its config file (EarlySkip loads before Plugin binds it).
	// Off unless the file says MemoryLog = true (no file, no key or any other value: off, like the option's default).
	internal static bool ConfigSaysOn()
	{
		try
		{
			string path = Path.Combine(Paths.ConfigPath, "silksongcoop.camera.lookahead.cfg");
			if (!File.Exists(path))
			{
				return false;
			}
			string section = "";
			foreach (string raw in File.ReadAllLines(path))
			{
				string line = raw.Trim();
				if (line.StartsWith("[") && line.EndsWith("]"))
				{
					section = line.Substring(1, line.Length - 2).Trim();
					continue;
				}
				if (section != "Debug" || line.StartsWith("#"))
				{
					continue;
				}
				int eq = line.IndexOf('=');
				if (eq > 0 && line.Substring(0, eq).Trim() == "MemoryLog")
				{
					return line.Substring(eq + 1).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
				}
			}
		}
		catch
		{
		}
		return false;
	}

	internal static void Begin(BepInEx.Logging.ManualLogSource logger)
	{
		log = logger;
		try
		{
			harmony = new Harmony("silksongcoop.allocdiag.startup");
			active = true;
			AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
			foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (AllocDiag.UnderPlugins(AllocDiag.LocationOf(a)))
				{
					PatchPluginTypes(a);
				}
			}
			log.LogInfo("[Alloc startup] watching the Awake of plugins that load from here on");
		}
		catch (Exception e)
		{
			log.LogWarning("[Alloc startup] per-plugin watch not set up: " + e.Message);
		}
	}

	internal static void Stop()
	{
		if (!active)
		{
			return;
		}
		active = false;
		try
		{
			AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
			harmony?.UnpatchSelf();
			if (noAwake.Count > 0)
			{
				log.LogInfo("[Alloc startup] plugins without a declared Awake (not timed): " + string.Join(", ", noAwake));
			}
		}
		catch (Exception e)
		{
			log.LogWarning("[Alloc startup] unwatch failed: " + e.Message);
		}
	}

	private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
	{
		try
		{
			if (!active)
			{
				return;
			}
			Assembly a = args.LoadedAssembly;
			if (a == null || !AllocDiag.UnderPlugins(AllocDiag.LocationOf(a)))
			{
				return;
			}
			AllocDiag.Startup("loaded " + Path.GetFileName(AllocDiag.LocationOf(a)), log);
			PatchPluginTypes(a);
		}
		catch
		{
		}
	}

	private static bool AlreadyCreated(Type t)
	{
		foreach (PluginInfo info in Chainloader.PluginInfos.Values)
		{
			if (info?.Instance != null && info.Instance.GetType() == t)
			{
				return true;
			}
		}
		return false;
	}

	private static void PatchPluginTypes(Assembly a)
	{
		try
		{
			bool refsBepInEx = false;
			foreach (AssemblyName r in a.GetReferencedAssemblies())
			{
				if (r.Name == "BepInEx")
				{
					refsBepInEx = true;
					break;
				}
			}
			if (!refsBepInEx)
			{
				return;
			}
			Type[] types;
			try
			{
				types = a.GetTypes();
			}
			catch (ReflectionTypeLoadException e)
			{
				types = e.Types ?? Type.EmptyTypes;
			}
			var prefix = new HarmonyMethod(AccessTools.Method(typeof(StartupWatch), nameof(AwakePrefix)));
			var postfix = new HarmonyMethod(AccessTools.Method(typeof(StartupWatch), nameof(AwakePostfix)));
			foreach (Type t in types)
			{
				try
				{
					// EarlySkip is running its own Awake now; Plugin logs its own lines.
					if (t == null || t == typeof(EarlySkip) || t == typeof(Plugin) || !done.Add(t) || t.IsAbstract
						|| !typeof(BaseUnityPlugin).IsAssignableFrom(t) || t.GetCustomAttributes(typeof(BepInPlugin), false).Length == 0
						|| AlreadyCreated(t))
					{
						continue;
					}
					MethodInfo awake = t.GetMethod("Awake", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
					if (awake == null)
					{
						noAwake.Add(t.FullName);
						continue;
					}
					harmony.Patch(awake, prefix: prefix, postfix: postfix);
				}
				catch (Exception e)
				{
					log.LogWarning($"[Alloc startup] could not watch {t?.FullName}: {e.Message}");
				}
			}
		}
		catch (Exception e)
		{
			log.LogWarning($"[Alloc startup] could not scan {a.GetName().Name}: {e.Message}");
		}
	}

	private static void AwakePrefix(MethodBase __originalMethod)
	{
		if (active)
		{
			AllocDiag.Startup("before " + __originalMethod.DeclaringType.FullName + ".Awake", log);
		}
	}

	private static void AwakePostfix(MethodBase __originalMethod)
	{
		if (active)
		{
			AllocDiag.Startup("after " + __originalMethod.DeclaringType.FullName + ".Awake", log);
		}
	}
}
