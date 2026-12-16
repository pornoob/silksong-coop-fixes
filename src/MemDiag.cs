// Diagnóstico de memoria (solo observación): una línea "[Mem]" cada 60 s y 5 s después de cada cambio de escena,
// y un censo de objetos "[Mem census]" 6 s después de un cambio de escena (máx. uno cada 120 s) y cada 10 min.
// No guarda referencias a objetos de Unity entre llamadas (solo números y textos) ni llama a GC.Collect ni a
// Resources.UnloadUnusedAssets. Se apaga con [Debug] MemoryLog = false.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace SilksongCoopCamera;

internal static class MemDiag
{
	private const float MB = 1024f * 1024f;

	private static bool subscribed, headerLogged;
	private static int sceneChanges;
	private static string sceneName = "?";
	private static float sceneChangedAt = -1f;
	private static bool pendingLight, pendingCensus;
	private static float nextLight;
	private static float lastCensus = -1000f;
	private static float nextPeriodicCensus = 600f;

	// Previous [Mem] line, for the deltas (-1 = unknown).
	private static long prevManaged = -1, prevMono = -1, prevAlloc = -1, prevReserved = -1;

	// Previous census: counts per kind and the Texture2D instance ids.
	private static long[] prevCensus;
	private static HashSet<int> prevTextures;

	private static readonly HashSet<string> warned = new HashSet<string>();

	private static FieldInfo mapBusy, mapLast;
	private static bool mapLooked;

	private static void Warn(string part, Exception e)
	{
		if (warned.Add(part))
		{
			Plugin.Log.LogWarning($"[Mem] part '{part}' failed, left out from now on where possible: {e.GetType().Name}: {e.Message}");
		}
	}

	private static long Try(string part, Func<long> f)
	{
		try
		{
			return f();
		}
		catch (Exception e)
		{
			Warn(part, e);
			return -1;
		}
	}

	private static string Mb(long bytes) => bytes < 0 ? "n/a" : (bytes / MB).ToString("0.0");

	private static string Delta(long now, long prev)
	{
		if (now < 0 || prev < 0)
		{
			return "n/a";
		}
		float d = (now - prev) / MB;
		return (d >= 0f ? "+" : "") + d.ToString("0.0");
	}

	private static void OnActiveSceneChanged(Scene from, Scene to)
	{
		try
		{
			sceneChanges++;
			sceneName = to.name;
			sceneChangedAt = Time.unscaledTime;
			pendingLight = true;
			pendingCensus = true;
		}
		catch
		{
		}
	}

	public static void Tick()
	{
		if (Plugin.MemoryLog == null || !Plugin.MemoryLog.Value)
		{
			return; // off: not even subscribed to scene changes
		}
		if (!subscribed)
		{
			subscribed = true;
			SceneManager.activeSceneChanged += OnActiveSceneChanged;
			nextLight = Time.unscaledTime + 60f;
		}
		float now = Time.unscaledTime;
		if (!headerLogged)
		{
			headerLogged = true;
			try
			{
				Plugin.Log.LogInfo($"[Mem] memory log on; development build: {UnityEngine.Debug.isDebugBuild}. Sizes marked 'est' are computed from dimensions/format because Profiler.GetRuntimeMemorySizeLong gives 0 in release builds.");
			}
			catch (Exception e)
			{
				Warn("header", e);
			}
		}
		if (now >= nextLight || (pendingLight && now >= sceneChangedAt + 5f))
		{
			pendingLight = false;
			nextLight = now + 60f;
			try
			{
				LogLight();
			}
			catch (Exception e)
			{
				Warn("light line", e);
			}
		}
		bool afterScene = pendingCensus && now >= sceneChangedAt + 6f && now >= lastCensus + 120f;
		if (afterScene || now >= nextPeriodicCensus)
		{
			pendingCensus = false;
			lastCensus = now;
			nextPeriodicCensus = now + 600f;
			try
			{
				LogCensus();
			}
			catch (Exception e)
			{
				Warn("census", e);
			}
		}
	}

	private static string CurrentScene()
	{
		try
		{
			return SceneManager.GetActiveScene().name;
		}
		catch
		{
			return sceneName;
		}
	}

	private static void LogLight()
	{
		long managed = Try("GC.GetTotalMemory", () => GC.GetTotalMemory(false));
		long mono = Try("GetMonoHeapSizeLong", Profiler.GetMonoHeapSizeLong);
		long monoUsed = Try("GetMonoUsedSizeLong", Profiler.GetMonoUsedSizeLong);
		long alloc = Try("GetTotalAllocatedMemoryLong", Profiler.GetTotalAllocatedMemoryLong);
		long reserved = Try("GetTotalReservedMemoryLong", Profiler.GetTotalReservedMemoryLong);
		long unused = Try("GetTotalUnusedReservedMemoryLong", Profiler.GetTotalUnusedReservedMemoryLong);
		long gfx = Try("GetAllocatedMemoryForGraphicsDriver", Profiler.GetAllocatedMemoryForGraphicsDriver);
		long gc0 = Try("GC.CollectionCount", () => GC.CollectionCount(0));
		long scenes = Try("sceneCount", () => SceneManager.sceneCount);
		long fsms = Try("PlayMakerFSM.FsmList", () => PlayMakerFSM.FsmList?.Count ?? -1);

		var sb = new StringBuilder(512);
		sb.Append("[Mem] t=").Append((Time.realtimeSinceStartup / 60f).ToString("0.0")).Append("min scene '").Append(CurrentScene())
			.Append("' (#").Append(sceneChanges).Append("): managed ").Append(Mb(managed))
			.Append(", mono heap ").Append(Mb(mono)).Append(" used ").Append(Mb(monoUsed))
			.Append(", unity allocated ").Append(Mb(alloc)).Append(" reserved ").Append(Mb(reserved)).Append(" unused ").Append(Mb(unused))
			.Append(", gfx ").Append(Mb(gfx))
			.Append(", gc0 ").Append(gc0 < 0 ? "n/a" : gc0.ToString())
			.Append(", scenes loaded ").Append(scenes < 0 ? "n/a" : scenes.ToString())
			.Append(", FSMs ").Append(fsms < 0 ? "n/a" : fsms.ToString())
			.Append("; ours: ").Append(Ours())
			.Append("; Δ managed ").Append(Delta(managed, prevManaged))
			.Append(", mono ").Append(Delta(mono, prevMono))
			.Append(", alloc ").Append(Delta(alloc, prevAlloc))
			.Append(", reserved ").Append(Delta(reserved, prevReserved));
		prevManaged = managed;
		prevMono = mono;
		prevAlloc = alloc;
		prevReserved = reserved;
		Plugin.Log.LogInfo(sb.ToString());
	}

	private static string Counts(string part, Func<string> f)
	{
		try
		{
			return f();
		}
		catch (Exception e)
		{
			Warn("counts " + part, e);
			return part + " n/a";
		}
	}

	private static int CountOf(FieldInfo f)
	{
		return f?.GetValue(null) is ICollection c ? c.Count : -1;
	}

	private static string MapCounts()
	{
		// Read by reflection so MapFix.cs stays untouched.
		if (!mapLooked)
		{
			mapLooked = true;
			mapBusy = HarmonyLib.AccessTools.Field(typeof(MapFix), "busySince");
			mapLast = HarmonyLib.AccessTools.Field(typeof(MapFix), "lastState");
		}
		return $"busySince {CountOf(mapBusy)}, lastState {CountOf(mapLast)}";
	}

	private static string Ours()
	{
		return string.Join(" | ", new[]
		{
			"Worm: " + Counts("WormContext", WormContextPatch.DiagCounts),
			"Blackout: " + Counts("BlackoutFix", BlackoutFix.DiagCounts),
			"Tint: " + Counts("TintPerCharacter", TintPerCharacterPatch.DiagCounts),
			"P2Light: " + Counts("P2Light", P2Light.DiagCounts),
			"Float: " + Counts("FloatFix", FloatFix.DiagCounts),
			"HudSpool: " + Counts("HudSpool", HudSpool.DiagCounts),
			"HudClone: " + Counts("HudClone", HudClone.DiagCounts),
			"Maggot/Water: " + Counts("EventRegister", MaggotCheckRouting.DiagCounts),
			"Map: " + Counts("MapFix", MapCounts),
		});
	}

	// ---- Census ---------------------------------------------------------------------------------------------

	private struct NewTex
	{
		public long Bytes;
		public string Name;
		public int W, H;
	}

	private static long TexBytes(Texture2D t, out bool est)
	{
		est = false;
		long b = Profiler.GetRuntimeMemorySizeLong(t);
		if (b > 0)
		{
			return b;
		}
		est = true;
		return GraphicsFormatUtility.ComputeMipChainSize(t.width, t.height, t.format, t.mipmapCount);
	}

	private static long RtBytes(RenderTexture t, out bool est)
	{
		est = false;
		long b = Profiler.GetRuntimeMemorySizeLong(t);
		if (b > 0)
		{
			return b;
		}
		est = true;
		return (long)GraphicsFormatUtility.ComputeMipmapSize(t.width, t.height, t.graphicsFormat) * Math.Max(1, t.volumeDepth);
	}

	private static long AudioBytes(AudioClip a, out bool est)
	{
		est = false;
		long b = Profiler.GetRuntimeMemorySizeLong(a);
		if (b > 0)
		{
			return b;
		}
		// Only clips decompressed in memory have a size we can work out (16-bit PCM); others count 0.
		est = true;
		return a.loadType == AudioClipLoadType.DecompressOnLoad && a.loadState == AudioDataLoadState.Loaded ? (long)a.samples * a.channels * 2 : 0;
	}

	private static long MeshBytes(Mesh m, out bool est)
	{
		est = false;
		long b = Profiler.GetRuntimeMemorySizeLong(m);
		if (b > 0)
		{
			return b;
		}
		est = true;
		if (!m.isReadable)
		{
			return 0;
		}
		long v = 0;
		for (int s = 0; s < m.vertexBufferCount; s++)
		{
			v += (long)m.GetVertexBufferStride(s);
		}
		return v * m.vertexCount;
	}

	private delegate long Sizer<T>(T obj, out bool est);

	// Counts objects of a type and optionally sums their memory. sizeMb < 0: not measured.
	private static int Census<T>(string part, Sizer<T> sizer, out float sizeMb, out bool est) where T : UnityEngine.Object
	{
		sizeMb = -1f;
		est = false;
		T[] all;
		try
		{
			all = Resources.FindObjectsOfTypeAll<T>();
		}
		catch (Exception e)
		{
			Warn("census " + part, e);
			return -1;
		}
		if (sizer != null)
		{
			long total = 0;
			bool anyEst = false, ok = true;
			for (int i = 0; i < all.Length; i++)
			{
				if (all[i] == null)
				{
					continue;
				}
				try
				{
					total += sizer(all[i], out bool e);
					anyEst |= e;
				}
				catch (Exception e)
				{
					Warn("size " + part, e);
					ok = false;
					break;
				}
			}
			if (ok)
			{
				sizeMb = total / MB;
				est = anyEst;
			}
		}
		return all.Length;
	}

	private static void LogCensus()
	{
		var sw = Stopwatch.StartNew();
		string[] names = { "Texture2D", "Sprite", "AudioClip", "Mesh", "Material", "AnimationClip", "GameObject", "PlayMakerFSM", "tk2dSpriteCollectionData", "RenderTexture" };
		long[] counts = new long[names.Length];
		float[] sizes = new float[names.Length];
		bool[] ests = new bool[names.Length];
		for (int i = 0; i < sizes.Length; i++)
		{
			sizes[i] = -1f;
		}
		counts[0] = Census<Texture2D>(names[0], TexBytes, out sizes[0], out ests[0]);
		counts[1] = Census<Sprite>(names[1], null, out sizes[1], out ests[1]);
		counts[2] = Census<AudioClip>(names[2], AudioBytes, out sizes[2], out ests[2]);
		counts[3] = Census<Mesh>(names[3], MeshBytes, out sizes[3], out ests[3]);
		counts[4] = Census<Material>(names[4], null, out sizes[4], out ests[4]);
		counts[5] = Census<AnimationClip>(names[5], null, out sizes[5], out ests[5]);
		counts[6] = Census<GameObject>(names[6], null, out sizes[6], out ests[6]);
		counts[7] = Census<PlayMakerFSM>(names[7], null, out sizes[7], out ests[7]);
		counts[8] = CensusTk2d(names[8]);
		counts[9] = Census<RenderTexture>(names[9], RtBytes, out sizes[9], out ests[9]);

		List<NewTex> fresh = null;
		bool firstCensus = prevTextures == null;
		try
		{
			fresh = NewTextures();
		}
		catch (Exception e)
		{
			Warn("new textures", e);
		}
		sw.Stop();

		var sb = new StringBuilder(1024);
		sb.Append("[Mem census] scene '").Append(CurrentScene()).Append("' (#").Append(sceneChanges).Append("): ");
		for (int i = 0; i < names.Length; i++)
		{
			if (i > 0)
			{
				sb.Append(", ");
			}
			sb.Append(names[i]).Append(' ').Append(counts[i] < 0 ? "n/a" : counts[i].ToString());
			if (sizes[i] >= 0f)
			{
				sb.Append(" (").Append(sizes[i].ToString("0.0")).Append(ests[i] ? " MB est)" : " MB)");
			}
		}
		sb.Append(" ; took ").Append(sw.ElapsedMilliseconds).Append(" ms");
		if (prevCensus != null)
		{
			sb.Append(" ; Δ");
			for (int i = 0; i < names.Length; i++)
			{
				long d = counts[i] < 0 || prevCensus[i] < 0 ? long.MinValue : counts[i] - prevCensus[i];
				sb.Append(i > 0 ? ", " : " ").Append(names[i]).Append(' ').Append(d == long.MinValue ? "n/a" : (d >= 0 ? "+" : "") + d);
			}
		}
		prevCensus = counts;
		Plugin.Log.LogInfo(sb.ToString());

		if (fresh != null && fresh.Count > 0)
		{
			var tb = new StringBuilder(512);
			tb.Append(firstCensus ? "[Mem census] largest Texture2D (first census): " : "[Mem census] largest new Texture2D since last census: ");
			for (int i = 0; i < fresh.Count; i++)
			{
				NewTex t = fresh[i];
				tb.Append(i > 0 ? "; " : "").Append('\'').Append(t.Name).Append("' ").Append(t.W).Append('x').Append(t.H).Append(' ').Append((t.Bytes / MB).ToString("0.00")).Append(" MB");
			}
			Plugin.Log.LogInfo(tb.ToString());
		}
	}

	private static long CensusTk2d(string part)
	{
		try
		{
			return Census<tk2dSpriteCollectionData>(part, null, out _, out _);
		}
		catch (Exception e)
		{
			// The type lives in TeamCherry.TK2D; if it can't load, leave it out.
			Warn("census " + part, e);
			return -1;
		}
	}

	// The 8 biggest Texture2D that weren't there at the previous census (ids only are kept between calls).
	private static List<NewTex> NewTextures()
	{
		Texture2D[] all = Resources.FindObjectsOfTypeAll<Texture2D>();
		var ids = new HashSet<int>();
		var fresh = new List<NewTex>();
		for (int i = 0; i < all.Length; i++)
		{
			Texture2D t = all[i];
			if (t == null)
			{
				continue;
			}
			int id = t.GetInstanceID();
			ids.Add(id);
			if (prevTextures != null && prevTextures.Contains(id))
			{
				continue;
			}
			long bytes;
			try
			{
				bytes = TexBytes(t, out _);
			}
			catch
			{
				bytes = 0;
			}
			fresh.Add(new NewTex { Bytes = bytes, Name = t.name, W = t.width, H = t.height });
		}
		prevTextures = ids;
		fresh.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
		if (fresh.Count > 8)
		{
			fresh.RemoveRange(8, fresh.Count - 8);
		}
		return fresh;
	}
}
