// La brújula por jugadora. El juego decide si el mapa marca la posición en GameMap.PositionCompassAndCorpseNoUpdate
// (privado) con Gameplay.CompassTool.IsEquipped, y coloca el icono en Update sobre HeroController.instance. El mod
// de co-op parchea PositionCompassAndCorpse (el envoltorio público, que no lee IsEquipped: "0 compass read(s)" en el
// log), así que con la brújula solo en P2 el mapa no marcaba a nadie, y nunca marcaba a P2.
// Aquí: el mapa marca a la Hornet que lleva la brújula. Solo P1: el icono del juego sobre P1. Solo P2: el icono del
// juego va sobre P2. Las dos: el icono del juego sobre P1 y una copia sobre P2. Cada una con un tono suave de su
// color (P1 rojizo, P2 azulado; [HUD] MapMarkerP1/P2). Sin P2, el icono queda blanco como en el juego.
// Con el equipo compartido (P2OwnBuild apagado en el mod) no cambia nada. Log: [Compass].
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class MapCompassP2
{
	internal static BepInEx.Configuration.ConfigEntry<bool> Enabled; // [Fixes] CompassPerPlayer

	// [HUD] Multiplied over the game's white marker: pale tones of each player's dress.
	internal static BepInEx.Configuration.ConfigEntry<Color> P1Colour, P2Colour;
	internal static readonly Color P1Default = new Color32(255, 208, 200, 255), P2Default = new Color32(192, 218, 255, 255);

	private static bool bound, failed;
	private static Func<bool> buildActive, p2BuildIn;
	private static Action pushScope, popScope;
	private static AccessTools.FieldRef<GameMap, GameObject> iconRef, sceneObjRef;
	private static AccessTools.FieldRef<GameMap, bool> displayingRef;
	private static AccessTools.FieldRef<GameMap, GameMapScene> sceneRef;
	private static AccessTools.FieldRef<GameMap, Vector2> scenePosRef, sceneSizeRef;
	private static Func<GameMap, Vector2, GameMapScene, GameObject, Vector2, Vector2, Vector2> mapPosition;

	// Who wears it, as of the last time the map placed its compass (map opened or zoomed in).
	private static bool p1Shown, p2Shown;
	private static bool p1Wears; // last known, for when P1's build can't be read (P2 editing hers)
	private static string lastLogged;
	private static bool errorLogged;

	private static GameMap ownerMap;
	private static GameObject clone;
	private static readonly List<SpriteRenderer> iconSprites = new List<SpriteRenderer>();
	private static readonly List<Color> iconSpriteColours = new List<Color>();
	private static readonly List<tk2dBaseSprite> iconTk = new List<tk2dBaseSprite>();
	private static readonly List<Color> iconTkColours = new List<Color>();
	private static SpriteRenderer[] cloneSprites = new SpriteRenderer[0];
	private static tk2dBaseSprite[] cloneTk = new tk2dBaseSprite[0];
	private static Color iconTint = Color.white, cloneTint = Color.white;

	private static bool Bind()
	{
		if (bound) return true;
		if (failed) return false;
		try
		{
			Type build = AccessTools.TypeByName("SilksongCoop.CoopBuild") ?? throw new Exception("SilksongCoop.CoopBuild not found");
			buildActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(build, "Active") ?? throw new Exception("CoopBuild.Active not found"));
			p2BuildIn = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(build, "P2BuildIn") ?? throw new Exception("CoopBuild.P2BuildIn not found"));
			pushScope = AccessTools.MethodDelegate<Action>(AccessTools.Method(build, "PushScope") ?? throw new Exception("CoopBuild.PushScope not found"));
			popScope = AccessTools.MethodDelegate<Action>(AccessTools.Method(build, "PopScope") ?? throw new Exception("CoopBuild.PopScope not found"));
			iconRef = AccessTools.FieldRefAccess<GameMap, GameObject>("compassIcon");
			sceneObjRef = AccessTools.FieldRefAccess<GameMap, GameObject>("currentSceneObj");
			displayingRef = AccessTools.FieldRefAccess<GameMap, bool>("displayingCompass");
			sceneRef = AccessTools.FieldRefAccess<GameMap, GameMapScene>("currentScene");
			scenePosRef = AccessTools.FieldRefAccess<GameMap, Vector2>("currentScenePos");
			sceneSizeRef = AccessTools.FieldRefAccess<GameMap, Vector2>("currentSceneSize");
			mapPosition = AccessTools.MethodDelegate<Func<GameMap, Vector2, GameMapScene, GameObject, Vector2, Vector2, Vector2>>(
				AccessTools.Method(typeof(GameMap), "GetMapPosition") ?? throw new Exception("GameMap.GetMapPosition not found"));
			if (!Coop.Bind()) throw new Exception("co-op internals not bound");
			bound = true;
			return true;
		}
		catch (Exception e)
		{
			failed = true;
			Plugin.Log.LogWarning("[Compass] per-player compass off: " + e.Message);
			return false;
		}
	}

	private static void LogError(string where, Exception e)
	{
		if (!errorLogged)
		{
			errorLogged = true;
			Plugin.Log.LogError($"[Compass] {where}: {e}");
		}
	}

	// False when the players share one build or there is no P2: the game's own answer stands.
	private static bool ReadWearers(ToolItem compass, out bool p1, out bool p2)
	{
		p1 = p2 = false;
		if (!Coop.P2Exists() || !buildActive())
		{
			return false;
		}
		bool inP2 = Coop.InP2();
		if (inP2) Coop.SuspendP2();
		try
		{
			if (!p2BuildIn())
			{
				p1 = p1Wears = compass.IsEquipped;
				pushScope();
				try { p2 = compass.IsEquipped; }
				finally { popScope(); }
			}
			else
			{
				// P2's build stays in (she is editing it): P1's can't be read now, keep the last known.
				p2 = compass.IsEquipped;
				p1 = p1Wears;
			}
		}
		finally
		{
			if (inP2) Coop.ResumeP2();
		}
		return true;
	}

	// After the game decided whether to show its compass.
	internal static void AfterPlace(GameMap map)
	{
		if (Enabled == null || !Enabled.Value || !Bind())
		{
			return;
		}
		if (sceneObjRef(map) == null)
		{
			return; // the game left its compass as it was
		}
		ToolItem compass = GlobalSettings.Gameplay.CompassTool;
		GameObject icon = iconRef(map);
		if (!compass || icon == null || !ReadWearers(compass, out bool p1, out bool p2))
		{
			p1Shown = p2Shown = false; // Update then leaves the game's icon alone
			return;
		}
		bool allowed = !map.IsLostInAbyssPreMap() && (!map.IsOnIslandMap(out _, false, out bool unlocked) || unlocked);
		p1Shown = allowed && p1;
		p2Shown = allowed && p2;
		bool show = p1Shown || p2Shown;
		if (icon.activeSelf != show)
		{
			icon.SetActive(show);
		}
		displayingRef(map) = show;
		string line = $"P1 {(p1 ? "wears" : "doesn't wear")} the compass, P2 {(p2 ? "wears" : "doesn't wear")} it{(allowed ? "" : " (this map shows no compass)")}";
		if (line != lastLogged)
		{
			lastLogged = line;
			Plugin.Log.LogInfo("[Compass] " + line);
		}
	}

	private static void Prepare(GameMap map, GameObject icon)
	{
		if (ownerMap == map && clone != null)
		{
			return;
		}
		if (ownerMap == map) TintIcon(Color.white); // only the copy was lost: read the original colours
		ownerMap = map;
		iconSprites.Clear();
		iconSpriteColours.Clear();
		iconTk.Clear();
		iconTkColours.Clear();
		iconTint = Color.white;
		foreach (SpriteRenderer s in icon.GetComponentsInChildren<SpriteRenderer>(true))
		{
			iconSprites.Add(s);
			iconSpriteColours.Add(s.color);
		}
		foreach (tk2dBaseSprite s in icon.GetComponentsInChildren<tk2dBaseSprite>(true))
		{
			iconTk.Add(s);
			iconTkColours.Add(s.color);
		}
		// The copy hangs from the game's icon: shown and hidden with it, and out of the map's own lists of areas.
		clone = UnityEngine.Object.Instantiate(icon, icon.transform);
		clone.name = "Compass Icon P2";
		clone.transform.localRotation = Quaternion.identity;
		clone.transform.localScale = Vector3.one;
		cloneSprites = clone.GetComponentsInChildren<SpriteRenderer>(true);
		cloneTk = clone.GetComponentsInChildren<tk2dBaseSprite>(true);
		cloneTint = Color.white;
		clone.SetActive(false);
		Plugin.Log.LogInfo($"[Compass] P2's map marker made from '{icon.name}' ({iconSprites.Count} sprite renderer(s), {iconTk.Count} tk2d sprite(s))");
	}

	// The game's icon times c (white = as in the game). Only writes when the colour changes.
	private static void TintIcon(Color c)
	{
		if (iconTint == c)
		{
			return;
		}
		iconTint = c;
		for (int i = 0; i < iconSprites.Count; i++)
		{
			if (iconSprites[i] != null) iconSprites[i].color = iconSpriteColours[i] * c;
		}
		for (int i = 0; i < iconTk.Count; i++)
		{
			if (iconTk[i] != null) iconTk[i].color = iconTkColours[i] * c;
		}
	}

	// The copy has the same children as the icon, in the same order: same original colours.
	private static void TintClone(Color c)
	{
		if (cloneTint == c)
		{
			return;
		}
		cloneTint = c;
		for (int i = 0; i < cloneSprites.Length && i < iconSpriteColours.Count; i++)
		{
			if (cloneSprites[i] != null) cloneSprites[i].color = iconSpriteColours[i] * c;
		}
		for (int i = 0; i < cloneTk.Length && i < iconTkColours.Count; i++)
		{
			if (cloneTk[i] != null) cloneTk[i].color = iconTkColours[i] * c;
		}
	}

	private static Vector2 MapPos(GameMap map, HeroController hero) =>
		mapPosition(map, hero.transform.position, sceneRef(map), sceneObjRef(map), scenePosRef(map), sceneSizeRef(map));

	// Only X and Y, like the game: the icon keeps its prefab depth.
	private static void Place(GameObject icon, Vector2 p)
	{
		Vector3 local = icon.transform.localPosition;
		icon.transform.localPosition = new Vector3(p.x, p.y, local.z);
	}

	private static void Clear(GameMap map)
	{
		if (clone != null && clone.activeSelf) clone.SetActive(false);
		if (ownerMap == map) TintIcon(Color.white);
	}

	// After the game put its compass on HeroController.instance.
	internal static void AfterUpdate(GameMap map)
	{
		if (!bound || Enabled == null)
		{
			return;
		}
		if (!Enabled.Value)
		{
			Clear(map);
			return;
		}
		if (!displayingRef(map) || (!p1Shown && !p2Shown))
		{
			Clear(map);
			return;
		}
		GameObject icon = iconRef(map);
		if (icon == null)
		{
			return;
		}
		Prepare(map, icon);
		HeroController p1 = Coop.P1Hero();
		HeroController p2 = Coop.P2Exists() ? Coop.P2Hero() : null;
		bool coop = Coop.P2Exists(); // P2 gone with the map open: back to the game's white
		bool p2Here = p2 != null && p2.gameObject.activeInHierarchy;
		if (p1Shown)
		{
			if (p1 != null) Place(icon, MapPos(map, p1));
			TintIcon(coop ? P1Colour.Value : Color.white);
			bool both = p2Shown && p2Here;
			if (clone.activeSelf != both) clone.SetActive(both);
			if (both)
			{
				TintClone(P2Colour.Value);
				// A hair behind P1's marker, so the two don't flicker when they overlap.
				Vector2 p = MapPos(map, p2);
				clone.transform.position = map.transform.TransformPoint(new Vector3(p.x, p.y, icon.transform.localPosition.z + 0.01f));
			}
		}
		else
		{
			// Only P2 wears it: the game's icon is hers.
			if (p2 != null) Place(icon, MapPos(map, p2));
			TintIcon(coop ? P2Colour.Value : Color.white);
			if (clone.activeSelf) clone.SetActive(false);
		}
	}

	[HarmonyPatch(typeof(GameMap), "PositionCompassAndCorpseNoUpdate")]
	private static class CompassPlacePatch
	{
		private static void Postfix(GameMap __instance)
		{
			try { AfterPlace(__instance); }
			catch (Exception e) { LogError("placing", e); }
		}
	}

	[HarmonyPatch(typeof(GameMap), "Update")]
	private static class CompassUpdatePatch
	{
		private static void Postfix(GameMap __instance)
		{
			try { AfterUpdate(__instance); }
			catch (Exception e) { LogError("update", e); }
		}
	}
}
