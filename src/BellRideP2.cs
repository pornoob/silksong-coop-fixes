// The Bell Beast's ride ('Cinematic_Stag_travel') is a pre-rendered video with one Hornet in it. In co-op we draw P2 on
// top of it: seated behind P1, playing the Needolin, in P2's colours, with the tune Hornet plays to the beast.
//
// Nothing of the game's art ships with the plugin. The sprites ('Hornet_sit_needolin...', collection 'Knight') and the
// tune ('needolin_bell_beast_v2') are the ones the game has loaded for its hero. Ours is data/ride-*.bin: for each of
// the 260 frames, where the sprite goes, which pose, how dark the picture is (it fades out at the end) and the strips
// where something in the video (falling bells, P1 during the dive) must stay in front of P2. Those strips are drawn
// again from the video's own picture over P2, so the bells cover her as if she were in the video.
//
// The video, its player and the trip itself are left alone: if anything here fails, the ride is the game's own.
//
// Layout: a root placed at the picture's bottom left corner, whose units are the video's pixels (1920x1080, y up). The
// corners come from the screen mesh's own UVs, so a ride flipped to the left (the game mirrors the screen) flips P2 too.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using BepInEx.Configuration;
using HarmonyLib;
using TeamCherry.Cinematics;
using UnityEngine;
using UnityEngine.Video;

namespace SilksongCoopCamera;

internal static class BellRideP2
{
	internal static ConfigEntry<bool> Enabled, Melody;

	private const float Width = 1920f, Height = 1080f, PixelsPerUnit = 64f; // tk2d: 64 texels to a unit
	private const float SitScale = 1.12f, SitTurn = 8f, DiveScale = 0.95f, DiveTurn = 6f;
	private const int Poses = 12; // 0 = the dive, 1-11 = the Needolin loop
	private const float TuneAt = 0.45f, TuneFrom = 10.42f, TuneLength = 3.85f, TuneFadeOut = 3.3f;
	private const float TuneVolume = 0.7f; // on each of two sources in step: louder than one source can go
	private const float RideVolume = 0.85f; // the beast's own sound under the tune

	private struct Frame
	{
		public int Pose; // -1: no P2
		public float X, Y, Light;
		public ushort[] Strips; // x, y (from the top), width; 2 px high
	}

	private static readonly Frame[][] rides = new Frame[2][];

	private static CinematicVideoReference reference;
	private static Frame[] ride;
	private static VideoPlayer player;
	private static MeshRenderer screen;
	private static AudioSource rideSound;
	private static float rideSoundVolume;
	private static GameObject root;
	private static tk2dSprite sprite;
	private static MeshRenderer spriteRenderer, coverRenderer;
	private static Mesh cover;
	private static Material coverMaterial;
	private static tk2dSpriteCollectionData knight;
	private static readonly int[] poseIds = new int[Poses];
	private static AudioClip tune;
	private static readonly AudioSource[] tuneSources = new AudioSource[2];
	private static double tuneStart;
	private static int shown;
	private static bool seen;

	private static readonly List<Vector3> verts = new List<Vector3>();
	private static readonly List<Vector2> uvs = new List<Vector2>();
	private static readonly List<int> tris = new List<int>();

	// The ride's video, as the game picks it: remembered so that only this video gets P2.
	internal static void Picked(CinematicVideoReference game)
	{
		reference = game;
	}

	internal static void Began(CinematicVideoReference video, MeshRenderer target, AudioSource sound)
	{
		if (video == null || video != reference)
		{
			return;
		}
		End();
		if (!Enabled.Value || target == null || !Coop.Bind() || !Coop.P2Exists())
		{
			return;
		}
		VideoPlayer p = target.GetComponent<VideoPlayer>();
		if (p == null || !FindPoses())
		{
			return;
		}
		int which = video.name.IndexOf("Children", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0;
		ride = rides[which] ??= Load(which == 1 ? "ride-children.bin" : "ride-normal.bin");
		screen = target;
		player = p;
		rideSound = sound;
		rideSoundVolume = -1f;
		shown = -1;
		seen = false;
		if (Melody.Value)
		{
			FindTune();
		}
		Plugin.Log.LogInfo($"[Bell ride] co-op: P2 is drawn on '{video.name}' ({(Melody.Value ? tune != null ? "with the tune" : "tune not loaded: silent" : "tune off")})");
	}

	internal static void LateTick()
	{
		if (player is null)
		{
			return;
		}
		if (player == null || screen == null)
		{
			End();
			return;
		}
		if (!player.isPlaying || !screen.enabled || player.frame < 0)
		{
			if (seen)
			{
				End(); // over or skipped
			}
			return;
		}
		seen = true;
		try
		{
			int f = (int)player.frame;
			if (player.frameRate > 0f && player.frameRate < 45f)
			{
				f *= 2; // the 30 fps version of the same video
			}
			Draw(Mathf.Clamp(f, 0, ride.Length - 1));
			Play((float)player.time);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Bell ride] P2 left out of this ride: " + e);
			End();
		}
	}

	private static void Draw(int f)
	{
		if (f == shown && root != null)
		{
			return;
		}
		Frame now = ride[f];
		if (now.Pose < 0)
		{
			if (root != null)
			{
				root.SetActive(false);
			}
			return;
		}
		if (root == null)
		{
			Build();
		}
		shown = f;
		root.SetActive(true);
		bool dive = now.Pose == 0;
		int id = poseIds[now.Pose];
		if (sprite.spriteId != id)
		{
			sprite.SetSprite(knight, id);
		}
		float scale = (dive ? DiveScale : SitScale) * PixelsPerUnit;
		Transform t = sprite.transform;
		t.localPosition = new Vector3(now.X, Height - now.Y, 0f);
		t.localRotation = Quaternion.Euler(0f, 0f, dive ? DiveTurn : SitTurn);
		t.localScale = new Vector3(-scale, scale, 1f); // drawn facing left; the beast runs to the right
		sprite.color = new Color(now.Light, now.Light, now.Light, 1f);
		Cover(now.Strips);
	}

	private static void Cover(ushort[] s)
	{
		coverRenderer.enabled = s.Length > 0;
		if (s.Length == 0)
		{
			return;
		}
		verts.Clear();
		uvs.Clear();
		tris.Clear();
		for (int i = 0; i < s.Length; i += 3)
		{
			float x0 = s[i], x1 = s[i] + s[i + 2], y1 = Height - s[i + 1], y0 = y1 - 2f;
			int v = verts.Count;
			Corner(x0, y0);
			Corner(x1, y0);
			Corner(x1, y1);
			Corner(x0, y1);
			// Both sides: the root may be mirrored and the screen's material may hide back faces.
			tris.Add(v); tris.Add(v + 1); tris.Add(v + 2); tris.Add(v); tris.Add(v + 2); tris.Add(v + 3);
			tris.Add(v); tris.Add(v + 2); tris.Add(v + 1); tris.Add(v); tris.Add(v + 3); tris.Add(v + 2);
		}
		cover.Clear();
		cover.SetVertices(verts);
		cover.SetUVs(0, uvs);
		cover.SetTriangles(tris, 0);
		coverMaterial.SetTexture("_MainTex", player.texture);
	}

	private static void Corner(float x, float y)
	{
		verts.Add(new Vector3(x, y, 0f));
		uvs.Add(new Vector2(x / Width, y / Height));
	}

	private static void Build()
	{
		ScreenCorners(out Vector3 origin, out Vector3 right, out Vector3 up);
		float unit = up.magnitude / Height;
		root = new GameObject("SilksongCoopFixes P2 Bell Ride");
		UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, screen.gameObject.scene);
		Camera cam = GameCameras.instance != null ? GameCameras.instance.mainCamera : null;
		float nearer = cam != null && cam.transform.position.z > origin.z ? 1f : -1f;
		root.transform.position = origin + new Vector3(0f, 0f, 0.02f * nearer);
		root.transform.localScale = new Vector3(right.x < 0f ? -unit : unit, up.y < 0f ? -unit : unit, 1f);

		var body = new GameObject("P2") { layer = screen.gameObject.layer };
		body.transform.SetParent(root.transform, false);
		body.AddComponent<MeshFilter>();
		spriteRenderer = body.AddComponent<MeshRenderer>();
		sprite = tk2dSprite.AddComponent(body, knight, poseIds[1]);
		spriteRenderer.sortingLayerID = screen.sortingLayerID;
		spriteRenderer.sortingOrder = screen.sortingOrder + 1;
		bool on = P2DeathTint.HeroColours(true, out float shift);
		if (on)
		{
			P2DeathTint.Paint(sprite, on, shift);
		}

		var front = new GameObject("In front of P2") { layer = screen.gameObject.layer };
		front.transform.SetParent(root.transform, false);
		front.transform.localPosition = new Vector3(0f, 0f, 0.01f * nearer);
		cover = new Mesh { name = "In front of P2" };
		cover.MarkDynamic();
		front.AddComponent<MeshFilter>().sharedMesh = cover;
		coverRenderer = front.AddComponent<MeshRenderer>();
		coverMaterial = new Material(screen.sharedMaterial) { renderQueue = 3100 }; // after the sprites
		coverRenderer.sharedMaterial = coverMaterial;
		coverRenderer.sortingLayerID = screen.sortingLayerID;
		coverRenderer.sortingOrder = screen.sortingOrder + 2;
		Plugin.Log.LogInfo($"[Bell ride] P2 on screen: picture {right.x:0.0}x{up.y:0.0} at {origin}, sprite material '{(spriteRenderer.sharedMaterial != null ? spriteRenderer.sharedMaterial.name : "-")}', screen shader '{coverMaterial.shader.name}', P2's colours {(on ? "on" : "off")}");
	}

	// World position of the picture's bottom left corner, and the vectors to its right and top edges.
	private static void ScreenCorners(out Vector3 origin, out Vector3 right, out Vector3 up)
	{
		Transform t = screen.transform;
		Mesh m = screen.GetComponent<MeshFilter>()?.sharedMesh;
		Vector3 a, b, c;
		if (m != null && m.isReadable)
		{
			Vector3[] v = m.vertices;
			Vector2[] uv = m.uv;
			a = b = c = Vector3.zero;
			float da = 9f, db = 9f, dc = 9f;
			for (int i = 0; i < v.Length; i++)
			{
				Nearest(uv[i], new Vector2(0f, 0f), v[i], ref da, ref a);
				Nearest(uv[i], new Vector2(1f, 0f), v[i], ref db, ref b);
				Nearest(uv[i], new Vector2(0f, 1f), v[i], ref dc, ref c);
			}
		}
		else
		{
			// Unity's built-in Plane, which is what the scene uses: 10x10 on XZ, uv (0,0) at +x +z.
			a = new Vector3(5f, 0f, 5f);
			b = new Vector3(-5f, 0f, 5f);
			c = new Vector3(5f, 0f, -5f);
		}
		origin = t.TransformPoint(a);
		right = t.TransformPoint(b) - origin;
		up = t.TransformPoint(c) - origin;
		if (Mathf.Abs(right.x) < 1f || Mathf.Abs(up.y) < 1f)
		{
			throw new InvalidOperationException($"unexpected screen: right {right}, up {up}");
		}
	}

	private static void Nearest(Vector2 uv, Vector2 want, Vector3 vertex, ref float best, ref Vector3 at)
	{
		float d = (uv - want).sqrMagnitude;
		if (d < best)
		{
			best = d;
			at = vertex;
		}
	}

	private static void Play(float time)
	{
		if (tune == null)
		{
			return;
		}
		if (tuneSources[0] == null)
		{
			if (time < TuneAt - 0.1f || time > TuneAt + 1f || root == null || tune.loadState != AudioDataLoadState.Loaded)
			{
				return;
			}
			tuneStart = AudioSettings.dspTime + Mathf.Max(0.05f, TuneAt - time);
			for (int i = 0; i < tuneSources.Length; i++)
			{
				AudioSource s = root.AddComponent<AudioSource>();
				s.playOnAwake = false;
				s.clip = tune;
				s.spatialBlend = 0f;
				s.outputAudioMixerGroup = rideSound != null ? rideSound.outputAudioMixerGroup : null;
				s.volume = 0f;
				s.time = TuneFrom;
				s.PlayScheduled(tuneStart);
				s.SetScheduledEndTime(tuneStart + TuneLength);
				tuneSources[i] = s;
			}
			rideSoundVolume = rideSound != null ? rideSound.volume : -1f;
		}
		float at = (float)(AudioSettings.dspTime - tuneStart);
		float level = TuneVolume * Mathf.Clamp01((at + 0.02f) / 0.04f) * (1f - Mathf.Clamp01((at - TuneFadeOut) / (TuneLength - TuneFadeOut)));
		for (int i = 0; i < tuneSources.Length; i++)
		{
			tuneSources[i].volume = level;
		}
		if (rideSoundVolume >= 0f && rideSound != null)
		{
			rideSound.volume = rideSoundVolume * Mathf.Lerp(1f, RideVolume, at / 0.45f);
		}
	}

	private static void End()
	{
		if (root != null)
		{
			UnityEngine.Object.Destroy(root);
		}
		if (cover != null)
		{
			UnityEngine.Object.Destroy(cover);
		}
		if (coverMaterial != null)
		{
			UnityEngine.Object.Destroy(coverMaterial);
		}
		// The ride's own sound keeps its lower volume: its source goes with the scene, and raising it back would be heard.
		root = null;
		sprite = null;
		spriteRenderer = coverRenderer = null;
		cover = null;
		coverMaterial = null;
		tuneSources[0] = tuneSources[1] = null;
		player = null;
		screen = null;
		rideSound = null;
		rideSoundVolume = -1f;
	}

	private static bool FindPoses()
	{
		if (knight != null)
		{
			return true;
		}
		foreach (tk2dSpriteCollectionData c in Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>())
		{
			if (c == null || c.spriteCollectionName != "Knight" || c.spriteDefinitions == null)
			{
				continue;
			}
			int found = 0;
			for (int i = 0; i < poseIds.Length; i++)
			{
				string want = i == 0 ? "Hornet_sit_breath_look0000" : "Hornet_sit_needolin" + (i + 5).ToString("0000");
				poseIds[i] = Array.FindIndex(c.spriteDefinitions, d => d != null && d.name == want);
				found += poseIds[i] >= 0 ? 1 : 0;
			}
			if (found == poseIds.Length)
			{
				knight = c;
				return true;
			}
		}
		Plugin.Log.LogWarning("[Bell ride] Hornet's seated sprites are not loaded: the game's own ride plays");
		return false;
	}

	private static void FindTune()
	{
		if (tune == null)
		{
			tune = null;
			foreach (AudioClip c in Resources.FindObjectsOfTypeAll<AudioClip>())
			{
				if (c != null && c.name == "needolin_bell_beast_v2")
				{
					tune = c;
					break;
				}
			}
		}
		if (tune != null && tune.loadState == AudioDataLoadState.Unloaded)
		{
			tune.LoadAudioData();
		}
	}

	private static Frame[] Load(string file)
	{
		using Stream raw = typeof(BellRideP2).Assembly.GetManifestResourceStream(file) ?? throw new FileNotFoundException(file);
		using var zip = new GZipStream(raw, CompressionMode.Decompress);
		using var r = new BinaryReader(zip);
		var frames = new Frame[r.ReadUInt16()];
		for (int i = 0; i < frames.Length; i++)
		{
			int pose = r.ReadByte();
			if (pose == 255)
			{
				frames[i].Pose = -1;
				continue;
			}
			frames[i].Pose = pose;
			frames[i].Light = r.ReadByte() / 255f;
			frames[i].X = r.ReadInt16() / 8f;
			frames[i].Y = r.ReadInt16() / 8f;
			var s = new ushort[r.ReadUInt16() * 3];
			for (int k = 0; k < s.Length; k++)
			{
				s[k] = r.ReadUInt16();
			}
			frames[i].Strips = s;
		}
		return frames;
	}
}

[HarmonyPatch(typeof(StagTravel), "GetVideoReference")]
internal static class BellRidePickPatch
{
	private static void Postfix(CinematicVideoReference __result)
	{
		BellRideP2.Picked(__result);
	}
}

[HarmonyPatch(typeof(CinematicSequence), nameof(CinematicSequence.Begin))]
internal static class BellRideBeginPatch
{
	private static void Postfix(CinematicVideoReference ___videoReference, MeshRenderer ___targetRenderer, AudioSource ___audioSource)
	{
		try
		{
			BellRideP2.Began(___videoReference, ___targetRenderer, ___audioSource);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Bell ride] the game's own ride plays: " + e);
		}
	}
}
