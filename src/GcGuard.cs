// Guardia del recolector. El GCManager del juego deja el GC de Mono deshabilitado y recoge a mano al pasar
// HeapUsageThreshold; pero si tras recoger el uso sigue por encima (memoria viva), pone pauseGCAttempts y no vuelve a
// recoger hasta que el uso baje del umbral, lo que puede no pasar hasta el siguiente cambio de sala: el heap crece
// gigas (5 GB en 9 min; 10 GB con swap y cierre en otra sesión).
// Criterio: "floor" es el uso de Mono justo después de la última colección (del juego o nuestra). Si el uso pasa de
// umbral x 1,5 y ya se acumuló al menos un umbral (~1 GB) de basura sobre ese suelo, y hace >= 30 s de la última
// colección, forzamos una (GCManager.ForceCollect, que restaura el GCMode él solo). Así el heap queda acotado a
// suelo vivo + ~1 umbral, con la misma cadencia que las recogidas normales del juego (~cada 3 min a ~350 MB/min).
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace SilksongCoopCamera;

internal static class GcGuard
{
	private const float MB = 1024f * 1024f;
	private const float MinInterval = 30f;

	private static bool disabled, warned;
	private static int lastGc = -1;
	private static float lastGcAt;
	private static double floor = -1;

	public static void Tick()
	{
		if (disabled || Plugin.GcGuard == null || !Plugin.GcGuard.Value)
		{
			return;
		}
		try
		{
			Check();
		}
		catch (Exception e)
		{
			if (e is MissingMemberException || e is TypeLoadException)
			{
				disabled = true;
				Plugin.Log.LogWarning("[GC guard] the game's GCManager isn't as expected (different game version?), guard off: " + e.Message);
			}
			else if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[GC guard] tick failed (further errors not shown): " + e);
			}
		}
	}

	private static void Check()
	{
		float now = Time.realtimeSinceStartup;
		int gc = GC.CollectionCount(0);
		if (gc != lastGc || floor < 0)
		{
			lastGc = gc;
			lastGcAt = now;
			floor = Profiler.GetMonoUsedSizeLong() / (double)MB;
			return;
		}
		if (now - lastGcAt < MinInterval || GarbageCollector.GCMode != GarbageCollector.Mode.Disabled)
		{
			return;
		}
		double threshold = Threshold();
		double used = Profiler.GetMonoUsedSizeLong() / (double)MB;
		if (used <= threshold * 1.5 || used - floor < threshold)
		{
			return;
		}
		GameManager gm = GameManager.UnsafeInstance;
		if (gm != null && (gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition))
		{
			return;
		}
		float idle = now - lastGcAt;
		double before = floor;
		var sw = Stopwatch.StartNew();
		Collect();
		sw.Stop();
		double after = Profiler.GetMonoUsedSizeLong() / (double)MB;
		long heap = Profiler.GetMonoHeapSizeLong();
		lastGc = GC.CollectionCount(0);
		lastGcAt = Time.realtimeSinceStartup;
		floor = after;
		Plugin.Log.LogInfo($"[GC guard] collector stuck (used {used:0} MB, {used - before:0} MB above the last collection's {before:0}, none for {idle:0} s): forced collect, used {used:0} -> {after:0} MB, heap {heap / MB:0}, took {sw.ElapsedMilliseconds} ms");
	}

	// Direct references to GCManager live in their own non-inlined methods, so a game version without them
	// fails here (MissingMemberException / TypeLoadException, caught in Tick) instead of breaking the caller.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static double Threshold() => GCManager.HeapUsageThreshold;

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void Collect() => GCManager.ForceCollect();
}
