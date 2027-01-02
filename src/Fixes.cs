// Arreglos a SilksongCoop 0.1.1 que no son de cámara.
//
// 1. Equipo de P2: CoopBuild guarda P2Build_slotN.json con JsonUtility, que descarta las listas de clases
//    del mod (Crests, Extra, Amounts): el archivo queda solo con el emblema y P2 pierde sus herramientas al
//    salir del juego. Aquí se cambia JsonUtility por un JSON propio en CoopBuild.Save y CoopBuild.Load.
//
// 2. Arena movediza (SINK, p. ej. Coral_02): el "último suelo firme" del mod es cualquier punto con onGround,
//    también encima de la arena. P1 reaparece en la arena y muere en bucle, y el capullo queda en la arena.
//    Si P1 vuelve a morir por un peligro poco después de reaparecer, o queda en capullo por un peligro,
//    se usa el punto de reaparición del juego (PlayerData.hazardRespawnLocation), que es seguro.
//    Al traer a P2 junto a P1: el 'Crusher' de un ascensor jaula (bajo su piso) no cuenta como peligro si P1 va
//    dentro de ese ascensor; y con P1 caída, el suelo seguro elegido es el más cercano al capullo de P1 (o al punto
//    de reaparición del cuarto), no el más cercano a donde P2 acaba de morir (Arborium_05: fondo del pozo de pinchos).
//    Nunca se guarda ni se usa un suelo fuera de los límites del cuarto o bajo la arena movediza (Coral_11, 2026-12-19:
//    un "suelo seguro" en y -19, bajo el piso), y con P1 fuera del cuarto no se trae a P2 junto a P1 (ver OutOfRoom.cs).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

internal static class MiniJson
{
	public static string ToJson(object obj, bool pretty)
	{
		var sb = new StringBuilder();
		Write(sb, obj, pretty ? 0 : -1);
		return sb.ToString();
	}

	private static void Indent(StringBuilder sb, int level)
	{
		if (level >= 0)
		{
			sb.Append('\n').Append(' ', level * 4);
		}
	}

	private static void Write(StringBuilder sb, object v, int level)
	{
		int inner = level >= 0 ? level + 1 : -1;
		switch (v)
		{
		case null:
			sb.Append("null");
			return;
		case string s:
			WriteString(sb, s);
			return;
		case bool b:
			sb.Append(b ? "true" : "false");
			return;
		case int or long or short or byte:
			sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
			return;
		case float or double:
			sb.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture));
			return;
		case IList list:
		{
			sb.Append('[');
			for (int i = 0; i < list.Count; i++)
			{
				if (i > 0) sb.Append(',');
				Indent(sb, inner);
				Write(sb, list[i], inner);
			}
			if (list.Count > 0) Indent(sb, level);
			sb.Append(']');
			return;
		}
		}
		sb.Append('{');
		bool first = true;
		foreach (FieldInfo f in v.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
		{
			if (!first) sb.Append(',');
			first = false;
			Indent(sb, inner);
			WriteString(sb, f.Name);
			sb.Append(level >= 0 ? ": " : ":");
			Write(sb, f.GetValue(v), inner);
		}
		if (!first) Indent(sb, level);
		sb.Append('}');
	}

	private static void WriteString(StringBuilder sb, string s)
	{
		sb.Append('"');
		foreach (char c in s)
		{
			switch (c)
			{
			case '"': sb.Append("\\\""); break;
			case '\\': sb.Append("\\\\"); break;
			case '\n': sb.Append("\\n"); break;
			case '\r': sb.Append("\\r"); break;
			case '\t': sb.Append("\\t"); break;
			default:
				if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
				else sb.Append(c);
				break;
			}
		}
		sb.Append('"');
	}

	// --- reading ---

	public static object FromJson(string json, Type type)
	{
		int i = 0;
		object tree = Parse(json, ref i);
		return Map(tree, type);
	}

	private static object Map(object node, Type type)
	{
		if (node == null) return type.IsValueType ? Activator.CreateInstance(type) : null;
		if (type == typeof(string)) return node as string ?? Convert.ToString(node, CultureInfo.InvariantCulture);
		if (type == typeof(int)) return Convert.ToInt32(node, CultureInfo.InvariantCulture);
		if (type == typeof(float)) return Convert.ToSingle(node, CultureInfo.InvariantCulture);
		if (type == typeof(bool)) return node is bool b && b;
		if (typeof(IList).IsAssignableFrom(type) && type.IsGenericType)
		{
			var list = (IList)Activator.CreateInstance(type);
			Type item = type.GetGenericArguments()[0];
			if (node is List<object> arr)
			{
				foreach (object o in arr) list.Add(Map(o, item));
			}
			return list;
		}
		object obj = Activator.CreateInstance(type, nonPublic: true);
		if (node is Dictionary<string, object> dict)
		{
			foreach (FieldInfo f in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
			{
				if (dict.TryGetValue(f.Name, out object v))
				{
					f.SetValue(obj, Map(v, f.FieldType));
				}
			}
		}
		return obj;
	}

	private static void Skip(string s, ref int i)
	{
		while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
	}

	private static object Parse(string s, ref int i)
	{
		Skip(s, ref i);
		if (i >= s.Length) throw new FormatException("unexpected end of JSON");
		char c = s[i];
		if (c == '{')
		{
			var d = new Dictionary<string, object>();
			i++;
			Skip(s, ref i);
			if (s[i] == '}') { i++; return d; }
			while (true)
			{
				Skip(s, ref i);
				string key = ParseString(s, ref i);
				Skip(s, ref i);
				if (s[i++] != ':') throw new FormatException("expected ':'");
				d[key] = Parse(s, ref i);
				Skip(s, ref i);
				char e = s[i++];
				if (e == '}') return d;
				if (e != ',') throw new FormatException("expected ',' or '}'");
			}
		}
		if (c == '[')
		{
			var l = new List<object>();
			i++;
			Skip(s, ref i);
			if (s[i] == ']') { i++; return l; }
			while (true)
			{
				l.Add(Parse(s, ref i));
				Skip(s, ref i);
				char e = s[i++];
				if (e == ']') return l;
				if (e != ',') throw new FormatException("expected ',' or ']'");
			}
		}
		if (c == '"') return ParseString(s, ref i);
		if (s.Substring(i).StartsWith("true")) { i += 4; return true; }
		if (s.Substring(i).StartsWith("false")) { i += 5; return false; }
		if (s.Substring(i).StartsWith("null")) { i += 4; return null; }
		int start = i;
		while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
		return double.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture);
	}

	private static string ParseString(string s, ref int i)
	{
		if (s[i] != '"') throw new FormatException("expected string");
		i++;
		var sb = new StringBuilder();
		while (s[i] != '"')
		{
			char c = s[i++];
			if (c != '\\') { sb.Append(c); continue; }
			char e = s[i++];
			switch (e)
			{
			case 'n': sb.Append('\n'); break;
			case 'r': sb.Append('\r'); break;
			case 't': sb.Append('\t'); break;
			case 'b': sb.Append('\b'); break;
			case 'f': sb.Append('\f'); break;
			case 'u': sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber)); i += 4; break;
			default: sb.Append(e); break;
			}
		}
		i++;
		return sb.ToString();
	}
}

[HarmonyPatch]
internal static class BuildSavePatch
{
	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopBuild"), "Save");

	public static string ToJson(object obj, bool pretty) => MiniJson.ToJson(obj, pretty);

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo unity = AccessTools.Method(typeof(JsonUtility), nameof(JsonUtility.ToJson), new[] { typeof(object), typeof(bool) });
		int n = 0;
		foreach (CodeInstruction ins in code)
		{
			if (ins.Calls(unity))
			{
				ins.operand = AccessTools.Method(typeof(BuildSavePatch), nameof(ToJson));
				n++;
			}
			yield return ins;
		}
		Plugin.Log.LogInfo($"[Build fix] CoopBuild.Save: {n} JsonUtility.ToJson call(s) replaced");
	}
}

[HarmonyPatch]
internal static class BuildLoadPatch
{
	private static Type buildFile;

	private static MethodBase TargetMethod()
	{
		Type t = AccessTools.TypeByName("SilksongCoop.CoopBuild");
		buildFile = AccessTools.Inner(t, "BuildFile");
		return AccessTools.Method(t, "Load");
	}

	public static object FromJson(string json) => MiniJson.FromJson(json, buildFile);

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
	{
		int n = 0;
		foreach (CodeInstruction ins in code)
		{
			if (ins.operand is MethodInfo m && m.DeclaringType == typeof(JsonUtility) && m.Name == "FromJson" && m.IsGenericMethod)
			{
				ins.opcode = OpCodes.Call;
				ins.operand = AccessTools.Method(typeof(BuildLoadPatch), nameof(FromJson));
				yield return ins;
				yield return new CodeInstruction(OpCodes.Castclass, buildFile);
				n++;
				continue;
			}
			yield return ins;
		}
		Plugin.Log.LogInfo($"[Build fix] CoopBuild.Load: {n} JsonUtility.FromJson call(s) replaced");
	}
}

internal static class SafeSpot
{
	// What makes a spot unsafe: quicksand (SandRegion) or a hazard collider (spikes, acid, sink...) around the
	// hero's body or just under the feet. Null if the spot is fine. With onLift (the lift the hero at pos stands on),
	// that lift's own damagers don't count: a cage lift carries a 'Crusher' under its floor, which hurts only what
	// the lift lands on, never whoever rides inside. A hazard that lies whole under the floor at pos doesn't count
	// either (Dock_09: the lava under the arena's walkway made every spot on it "LAVA"); without that floor it does.
	public static string Danger(Vector3 pos, LiftControl onLift = null)
	{
		var probes = new[] { (Vector2)pos, (Vector2)pos + new Vector2(0f, -1.2f), (Vector2)pos + new Vector2(0f, -2f) };
		bool onFloor = Floor(pos, out float floorY);
		foreach (Vector2 p in probes)
		{
			foreach (Collider2D c in Physics2D.OverlapCircleAll(p, 0.8f))
			{
				if (c == null)
				{
					continue;
				}
				if (c.GetComponent<SandRegion>() != null)
				{
					return "quicksand ('" + c.name + "')";
				}
				DamageHero d = c.GetComponent<DamageHero>();
				if (d != null && d.hazardType != GlobalEnums.HazardType.ENEMY && d.hazardType != GlobalEnums.HazardType.NON_HAZARD
					&& (onLift == null || c.GetComponentInParent<LiftControl>() != onLift)
					&& (!onFloor || c.bounds.max.y > floorY - 0.2f))
				{
					return d.hazardType + " ('" + c.name + "')";
				}
			}
		}
		return null;
	}

	private static readonly RaycastHit2D[] floorHits = new RaycastHit2D[1];

	// Solid ground under the whole body at pos: three rays (centre and 0.6 to each side, as the probes look sideways too),
	// triggers left out. y = the lowest of the three. False at a ledge's edge, in the air or starting inside a collider.
	private static bool Floor(Vector2 pos, out float y)
	{
		y = float.MaxValue;
		var filter = new ContactFilter2D();
		filter.SetLayerMask(8448); // the mod's ground mask
		filter.useTriggers = false;
		for (int i = -1; i <= 1; i++)
		{
			if (Physics2D.Raycast(pos + new Vector2(0.6f * i, 0f), Vector2.down, filter, floorHits, 2.8f) == 0 || floorHits[0].distance <= 0.001f)
			{
				return false;
			}
			y = Mathf.Min(y, floorHits[0].point.y);
		}
		return true;
	}

	// The lift a hero stands on: the LiftControl her parent belongs to (a cage lift parents the rider to its 'Inside
	// Trigger'), else the one owning the ground right under her feet (a lift that let go of her at a stop). Null if none.
	public static LiftControl LiftUnder(HeroController h)
	{
		if (h == null)
		{
			return null;
		}
		Transform parent = h.transform.parent;
		LiftControl lift = parent != null ? parent.GetComponentInParent<LiftControl>() : null;
		if (lift != null)
		{
			return lift;
		}
		Collider2D body = h.GetComponent<Collider2D>();
		Vector2 from = body != null ? new Vector2(body.bounds.center.x, body.bounds.min.y + 0.1f) : (Vector2)h.transform.position;
		RaycastHit2D hit = Physics2D.Raycast(from, Vector2.down, 0.6f, 8448); // the mod's ground mask (terrain layers)
		return hit.collider != null ? hit.collider.GetComponentInParent<LiftControl>() : null;
	}

	private static int terrainMask = -1;

	// True if a hero standing at pos would be inside solid terrain (buried in the ground or a wall).
	public static bool InSolid(HeroController h, Vector3 pos)
	{
		if (terrainMask < 0)
		{
			int l = LayerMask.NameToLayer("Terrain");
			terrainMask = l >= 0 ? 1 << l : 1 << 8;
		}
		Collider2D body = h != null ? h.GetComponent<Collider2D>() : null;
		Vector2 offset = body != null ? (Vector2)(body.bounds.center - h.transform.position) : Vector2.zero;
		Vector2 size = body != null ? (Vector2)body.bounds.size * 0.7f : new Vector2(0.4f, 0.9f);
		// Into a reused list (OverlapBoxAll made a new array per call; this runs for both players every frame). Same
		// query: terrain layer, any depth; triggers are left out here instead of below.
		var filter = new ContactFilter2D();
		filter.SetLayerMask(terrainMask);
		filter.useTriggers = false;
		Physics2D.OverlapBox((Vector2)pos + offset, size, 0f, filter, overlaps);
		bool solid = false;
		foreach (Collider2D c in overlaps)
		{
			if (c != null && !c.isTrigger && c.enabled)
			{
				solid = true;
				break;
			}
		}
		overlaps.Clear();
		return solid;
	}

	private static readonly List<Collider2D> overlaps = new List<Collider2D>();

	// Recent spots where a player stood on solid ground, out of sand and hazards, in this scene.
	private static readonly List<Vector3> recent = new List<Vector3>();
	private static string recentScene;
	private static int recentSceneHandle;
	private static float nextSample;
	private static float buriedFor;
	// Each hero's own last safe footing in this scene (0 = P1, 1 = P2), taken only while she had control.
	private static readonly Vector3[] lastFoot = new Vector3[2];
	private static readonly bool[] lastFootSet = new bool[2];

	// The last safe footing this hero stood on in this room, if it is still free of terrain and danger.
	public static bool LastFooting(HeroController h, int who, out Vector3 pos)
	{
		pos = lastFoot[who];
		if (!lastFootSet[who] || recentScene != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)
		{
			return false;
		}
		if (!OutOfRoom.InRoom(pos) || OutOfRoom.UnderSand(pos) || InSolid(h, pos) || Danger(pos) != null)
		{
			return false;
		}
		return GroundBelow(h, pos) != null;
	}

	// Ground still below (a platform or breakable floor she stood on may be gone): terrain under the body's centre
	// within the body's half height plus a little (the mod's ground mask).
	private static Collider2D GroundBelow(HeroController h, Vector3 pos)
	{
		Collider2D body = h != null ? h.GetComponent<Collider2D>() : null;
		float reach = (body != null && body.enabled ? h.transform.position.y - body.bounds.min.y : 1.3f) + 0.5f;
		var filter = new ContactFilter2D();
		filter.SetLayerMask(8448);
		filter.useTriggers = false; // layer 13 is full of triggers (camera zones, alert ranges): no ground
		return Physics2D.Raycast(pos, Vector2.down, filter, floorHits, Mathf.Clamp(reach, 0.5f, 3.5f)) > 0 ? floorHits[0].collider : null;
	}

	// No ground 2 units to that side at about the same height, and no wall before it.
	private static bool Drop(HeroController h, Vector3 p, float side)
	{
		var filter = new ContactFilter2D();
		filter.SetLayerMask(8448);
		filter.useTriggers = false;
		if (Physics2D.Raycast(p, new Vector2(side, 0f), filter, floorHits, 2f) > 0)
		{
			return false;
		}
		return GroundBelow(h, p + new Vector3(2f * side, 0f, 0f)) == null;
	}

	// Footings that killed the player put on them (a platform that gives way over quicksand): not used again in this scene.
	private static readonly List<Vector3> bad = new List<Vector3>();

	public static void Forget(Vector3 pos)
	{
		recent.RemoveAll(r => Vector2.Distance(r, pos) <= 1.5f);
		bad.Add(pos);
	}

	private static bool GoodFooting(HeroController h)
	{
		return h != null && h.gameObject.activeInHierarchy && h.cState.onGround && !h.cState.dead && !h.cState.hazardDeath
			&& !h.cState.hazardRespawning && !h.cState.transitioning && !HitFixPatch.InSand(h) && Danger(h.transform.position) == null
			&& !InSolid(h, h.transform.position) && OutOfRoom.InRoom(h.transform.position) && !OutOfRoom.UnderSand(h.transform.position);
	}

	// Called every frame: remembers safe footings, and pulls out a player stuck inside the terrain.
	public static void Track(HeroController p1, HeroController p2)
	{
		// The name only when the scene handle changes (Scene.name allocates a new string on every read).
		var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
		if (active.handle != recentSceneHandle)
		{
			recentSceneHandle = active.handle;
			string scene = active.name;
			if (scene != recentScene)
			{
				recentScene = scene;
				recent.Clear();
				bad.Clear();
				buriedFor = 0f;
				lastFootSet[0] = lastFootSet[1] = false;
			}
		}
		if (Time.unscaledTime >= nextSample)
		{
			nextSample = Time.unscaledTime + 0.5f;
			for (int k = 0; k < 2; k++)
			{
				HeroController h = k == 0 ? p1 : p2;
				if (GoodFooting(h))
				{
					Vector3 p = h.transform.position;
					// Her own: never while held (a grab may lift her before onGround catches up).
					if (!h.controlReqlinquished && h.acceptingInput)
					{
						lastFoot[k] = p;
						lastFootSet[k] = true;
					}
					if (!recent.Exists(r => Vector2.Distance(r, p) <= 1.5f) && !bad.Exists(r => Vector2.Distance(r, p) <= 1.5f))
					{
						recent.Add(p);
						if (recent.Count > 40)
						{
							recent.RemoveAt(0);
						}
					}
				}
			}
		}
		P2ReturnPatch.TrackFooting(p2);
		// Buried: a living, controllable player whose body overlaps solid terrain for 1 s goes to the last safe footing.
		HeroController stuck = null;
		for (int k = 0; k < 2; k++) // not foreach over new[] { p1, p2 }: a new array every frame
		{
			HeroController h = k == 0 ? p1 : p2;
			if (h != null && h.gameObject.activeInHierarchy && !h.cState.dead && !h.cState.hazardDeath && !h.cState.hazardRespawning
				&& !h.cState.transitioning && h.acceptingInput && InSolid(h, h.transform.position))
			{
				stuck = h;
			}
		}
		buriedFor = stuck != null ? buriedFor + Time.unscaledDeltaTime : 0f;
		if (buriedFor >= 1f && Nearest(stuck, stuck.transform.position, out Vector3 to))
		{
			buriedFor = 0f;
			Plugin.Log.LogInfo($"[Hazard fix] {(stuck == p1 ? "P1" : "P2")} stuck inside the terrain at {stuck.transform.position}; moved to the last safe footing {to}");
			HeroTrace.Dump($"[Hazard fix] {(stuck == p1 ? "P1" : "P2")} stuck inside the terrain");
			to.z = stuck.transform.position.z;
			stuck.transform.position = to;
			var rb = stuck.GetComponent<Rigidbody2D>();
			if (rb != null)
			{
				rb.linearVelocity = Vector2.zero;
			}
		}
	}

	// The remembered safe footing closest to near, still free of terrain and danger. With sameSideAs, only footings
	// with no closed arena gate between them and that point: a footing from before the fight may be outside the
	// arena, and the mod then takes the other player out there too (Dock_09, 2027-01-02). The ground must still be there:
	// Coral_24's coral platforms break, and P2 fell from a remembered one onto the sand worm 8 times in a row. With
	// preferFirm, a footing on something that moves or breaks (an Animator or a body of its own) only if there is no other.
	public static bool Nearest(HeroController h, Vector3 near, out Vector3 pos, Vector3? sameSideAs = null, bool preferFirm = false)
	{
		pos = Vector3.zero;
		if (recentScene != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)
		{
			return false;
		}
		float best = float.MaxValue;
		for (int i = recent.Count - 1; i >= 0; i--)
		{
			Vector3 p = recent[i];
			// Never a footing outside the room or under quicksand (Coral_11: a "footing" at y -19 under the floor).
			if (!OutOfRoom.InRoom(p) || OutOfRoom.UnderSand(p) || InSolid(h, p) || Danger(p) != null)
			{
				continue;
			}
			Collider2D ground = GroundBelow(h, p);
			if (ground == null)
			{
				continue;
			}
			float d = Vector2.Distance(p, near);
			if (preferFirm && ((ground.attachedRigidbody != null && ground.attachedRigidbody.bodyType != RigidbodyType2D.Static)
				|| ground.GetComponentInParent<Animator>() != null))
			{
				d += 10000f;
			}
			// Beside a drop she may step off before seeing where she is (Coral_24: 0.8 from the edge, back in the sand in 2 s).
			if (preferFirm && (Drop(h, p, -1f) || Drop(h, p, 1f)))
			{
				d += 1000f;
			}
			if (d < best && (sameSideAs == null || !GateLockout.Between(sameSideAs.Value, p)))
			{
				best = d;
				pos = p;
			}
		}
		return best < float.MaxValue;
	}

	// A safe spot for P1 near P2: the closest remembered safe footing; else the game's hazard respawn point
	// for this room, on the ground, if a hero fits there. False if neither.
	public static bool Get(out Vector3 pos)
	{
		HeroController hero = HeroController.UnsafeInstance;
		Vector3 near = hero != null ? hero.transform.position : Vector3.zero;
		Vector3? side = null;
		try
		{
			var p2 = (HeroController)AccessTools.Property(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Hero").GetValue(null);
			if (p2 != null && p2.gameObject.activeInHierarchy)
			{
				near = p2.transform.position;
				side = near;
			}
		}
		catch
		{
		}
		if (Nearest(hero, near, out pos, side))
		{
			pos.z = hero.transform.position.z;
			return true;
		}
		if (!GetRoomRespawn(out pos))
		{
			return false;
		}
		if (side != null && GateLockout.Between(side.Value, pos))
		{
			Plugin.Log.LogInfo($"[Hazard fix] the room's hazard respawn {pos} is behind a closed arena gate; not using it");
			return false;
		}
		if (InSolid(hero, pos))
		{
			Plugin.Log.LogInfo($"[Hazard fix] the room's hazard respawn {pos} is inside the terrain; not using it");
			return false;
		}
		return true;
	}

	// The game's own hazard respawn point for this room, on the ground. False if there isn't one.
	public static bool GetRoomRespawn(out Vector3 pos)
	{
		pos = Vector3.zero;
		HeroController p1 = HeroController.UnsafeInstance;
		PlayerData pd = PlayerData.instance;
		if (p1 == null || pd == null)
		{
			return false;
		}
		Vector3 loc = pd.hazardRespawnLocation;
		if (loc == Vector3.zero)
		{
			return false;
		}
		pos = p1.FindGroundPoint(loc, useExtended: true);
		pos.z = p1.transform.position.z;
		return OutOfRoom.InRoom(pos);
	}
}

[HarmonyPatch]
internal static class P1HazardReturnPatch
{
	private const float LoopWindow = 15f;
	private const float LoopRadius = 8f;

	private static float lastTime = -100f;
	private static Vector3 lastSpot;

	private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("SilksongCoop.CoopHazard"), "P1SpotNearP2");

	internal static BepInEx.Configuration.ConfigEntry<bool> Always;

	// Called once for each P1 hazard return. P1 comes back next to P2 (the mod's choice) when that spot is
	// solid ground; if it lies on quicksand or another hazard, or P1 just died there, P1 goes to the room's
	// hazard respawn instead. With HazardReturnAlwaysSafeSpot, always the room's hazard respawn.
	private static void Postfix(ref Vector3 __result, ref string how)
	{
		float now = Time.unscaledTime;
		bool loop = now - lastTime < LoopWindow && Vector2.Distance(__result, lastSpot) < LoopRadius;
		lastTime = now;
		lastSpot = __result;
		string danger = OutOfRoom.On && OutOfRoom.Outside(__result) ? "outside the room" : OutOfRoom.UnderSand(__result) ? "under the quicksand" : SafeSpot.Danger(__result);
		bool always = Always != null && Always.Value;
		string why = always ? "always" : danger != null ? "next to P2 is " + danger : loop ? "died there just before" : null;
		if (why == null)
		{
			Plugin.Log.LogInfo($"[Hazard fix] P1 returns next to P2 at {__result}: solid ground ({how})");
			return;
		}
		if (SafeSpot.Get(out Vector3 safe))
		{
			Plugin.Log.LogInfo($"[Hazard fix] P1 returns at a safe footing {safe} instead of {__result} ({why}; {how})");
			how = "safe footing";
			__result = safe;
			lastSpot = safe;
		}
		else
		{
			Plugin.Log.LogInfo($"[Hazard fix] P1 returns at the mod's spot {__result} ({why}; {how}): no safe footing on P2's side");
		}
	}
}

[HarmonyPatch]
internal static class P1CocoonPatch
{
	private static Type t;

	private static MethodBase TargetMethod()
	{
		t = AccessTools.TypeByName("SilksongCoop.CoopP1Down");
		return AccessTools.Method(t, "PlaceCocoon");
	}

	private static bool warned;

	private static void Prefix()
	{
		try
		{
			Place();
		}
		catch (Exception e)
		{
			// restore stays as set: the Finalizer puts back whatever was saved before the throw.
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Hazard fix] P1's cocoon spot override failed, the mod's spot stays: " + (e.InnerException ?? e).Message);
			}
		}
	}

	private static void Place()
	{
		if (HeldCocoon.Take(false, out Vector3 foot, out Vector3 died))
		{
			float offset = (float)AccessTools.Field(t, "downFeetOffset").GetValue(null);
			// The mod's own "last footing" is put back after the cocoon is placed (Finalizer).
			prevSafe = AccessTools.Field(t, "p1LastSafe").GetValue(null);
			prevScene = AccessTools.Field(t, "p1LastSafeScene").GetValue(null);
			restore = true;
			AccessTools.Field(t, "p1LastSafe").SetValue(null, foot);
			AccessTools.Field(t, "p1LastSafeScene").SetValue(null, AccessTools.Field(t, "downScene").GetValue(null));
			AccessTools.Field(t, "downPos").SetValue(null, foot);
			AccessTools.Field(t, "downFeetY").SetValue(null, foot.y - offset);
			Plugin.Log.LogInfo($"[Hazard fix] P1 died held in the air at {died}: cocoon goes to her last safe footing {foot}");
			return;
		}
		restore = false;
		if (!(bool)AccessTools.Field(t, "downByHazard").GetValue(null) || !SafeSpot.Get(out Vector3 safe))
		{
			return;
		}
		AccessTools.Field(t, "p1LastSafe").SetValue(null, safe);
		AccessTools.Field(t, "p1LastSafeScene").SetValue(null, AccessTools.Field(t, "downScene").GetValue(null));
		AccessTools.Field(t, "downPos").SetValue(null, safe);
		Plugin.Log.LogInfo($"[Hazard fix] P1's cocoon goes to a safe footing {safe}, not the last footing (may be quicksand)");
	}

	private static bool restore;
	private static object prevSafe, prevScene;

	private static Exception Finalizer(Exception __exception)
	{
		if (restore)
		{
			restore = false;
			AccessTools.Field(t, "p1LastSafe").SetValue(null, prevSafe);
			AccessTools.Field(t, "p1LastSafeScene").SetValue(null, prevScene);
		}
		return __exception;
	}
}

[HarmonyPatch]
internal static class P2CocoonPatch
{
	private static Type t;

	private static MethodBase TargetMethod()
	{
		t = AccessTools.TypeByName("SilksongCoop.CoopHealth");
		return AccessTools.Method(t, "PlaceCocoon");
	}

	private static bool warned;

	private static void Prefix()
	{
		try
		{
			Place();
		}
		catch (Exception e)
		{
			// restore stays as set: the Finalizer puts back whatever was saved before the throw.
			if (!warned)
			{
				warned = true;
				Plugin.Log.LogWarning("[Hazard fix] P2's cocoon spot override failed, the mod's spot stays: " + (e.InnerException ?? e).Message);
			}
		}
	}

	private static void Place()
	{
		if (HeldCocoon.Take(true, out Vector3 foot, out Vector3 died))
		{
			GameManager g = GameManager.instance;
			float offset = (float)AccessTools.Field(t, "downFeetOffset").GetValue(null);
			// The mod's own "last footing" (also read by CoopHealth.TryGetP2Footing) is put back after the cocoon is placed.
			prevSafe = AccessTools.Field(t, "lastSafePos").GetValue(null);
			prevScene = AccessTools.Field(t, "lastSafeScene").GetValue(null);
			restore = true;
			AccessTools.Field(t, "lastSafePos").SetValue(null, foot);
			AccessTools.Field(t, "lastSafeScene").SetValue(null, g != null ? g.GetSceneNameString() : null);
			AccessTools.Field(t, "downPos").SetValue(null, foot);
			AccessTools.Field(t, "downFeetY").SetValue(null, foot.y - offset);
			Plugin.Log.LogInfo($"[Hazard fix] P2 died held in the air at {died}: cocoon goes to her last safe footing {foot}");
			return;
		}
		restore = false;
		if (!(bool)AccessTools.Field(t, "downByHazard").GetValue(null) || !SafeSpot.Get(out Vector3 safe))
		{
			return;
		}
		GameManager gm = GameManager.instance;
		AccessTools.Field(t, "lastSafePos").SetValue(null, safe);
		AccessTools.Field(t, "lastSafeScene").SetValue(null, gm != null ? gm.GetSceneNameString() : null);
		AccessTools.Field(t, "downPos").SetValue(null, safe);
		Plugin.Log.LogInfo($"[Hazard fix] P2's cocoon goes to the room's hazard respawn {safe}, not the last footing (may be quicksand)");
	}

	private static bool restore;
	private static object prevSafe, prevScene;

	private static Exception Finalizer(Exception __exception)
	{
		if (restore)
		{
			restore = false;
			AccessTools.Field(t, "lastSafePos").SetValue(null, prevSafe);
			AccessTools.Field(t, "lastSafeScene").SetValue(null, prevScene);
		}
		return __exception;
	}
}

// P2's hazard return (and other "bring P2 to P1" moves) put P2 on P1's spot. With P1 down, P1's hidden body
// can hang over spikes, so P2 dies again and again. Then P2 goes to the nearest remembered safe footing; the
// same if P1's spot is a hazard or P2 just died there.
[HarmonyPatch]
internal static class P2ReturnPatch
{
	private static Func<bool> p1Down;
	private static Func<HeroController> p2Hero;
	private static Func<bool> cocoonActive, cocoonForP1, cocoonHere;
	private static Func<Vector3> cocoonPos;
	private static Vector3 before;
	private static float lastTime = -100f;
	private static Vector3 lastSpot;
	private static Vector3 lastSafe;
	private static float lastSafeTime = -100f, stoodFor;

	// Every frame, from SafeSpot.Track: how long P2 has stood on the footing she was put on.
	internal static void TrackFooting(HeroController p2)
	{
		if (Time.unscaledTime - lastSafeTime < 6f && p2 != null && p2.cState.onGround && Vector2.Distance(p2.transform.position, lastSafe) < 1.5f)
		{
			stoodFor += Time.deltaTime;
		}
	}

	private static MethodBase TargetMethod()
	{
		p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
		p2Hero = AccessTools.MethodDelegate<Func<HeroController>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerTwo"), "Hero"));
		Type cocoon = AccessTools.TypeByName("SilksongCoop.CoopCocoon");
		cocoonActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cocoon, "Active"));
		cocoonForP1 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cocoon, "ForP1"));
		cocoonHere = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cocoon, "InThisRoom"));
		cocoonPos = AccessTools.MethodDelegate<Func<Vector3>>(AccessTools.PropertyGetter(cocoon, "StandPos"));
		return AccessTools.Method(AccessTools.TypeByName("SilksongCoop.PlayerTwoSpawner"), "TeleportToP1");
	}

	private static bool skipped;
	private static float nextSkipLog;

	// P1 outside the room (under the floor, Coral_11): the mod's leash, our rescue and P2's hazard return would put P2
	// on P1's spot every few seconds, where she falls out of the room too: a teleport loop. Then P2 is not brought to
	// P1; if P2 isn't standing safely inside the room herself, she goes to her nearest safe footing instead.
	private static bool Prefix()
	{
		HeroController p2 = p2Hero();
		before = p2 != null ? p2.transform.position : Vector3.zero;
		skipped = false;
		HeroController p1 = HeroController.UnsafeInstance;
		if (!OutOfRoom.On || p1 == null || p2 == null || p1.cState.transitioning || !OutOfRoom.Outside(p1))
		{
			return true;
		}
		skipped = true;
		bool p2Fine = p2.cState.onGround && !p2.cState.hazardDeath && !OutOfRoom.Outside(p2) && OutOfRoom.InRoom(p2.transform.position, 0f)
			&& !OutOfRoom.UnderSand(p2.transform.position);
		string what = "left where she is";
		if (!p2Fine)
		{
			Vector3 near = SafeSpot.GetRoomRespawn(out Vector3 r) ? r : p2.transform.position;
			if (SafeSpot.Nearest(p2, near, out Vector3 safe))
			{
				safe.z = p2.transform.position.z;
				p2.transform.position = safe;
				var rb = p2.GetComponent<Rigidbody2D>();
				if (rb != null)
				{
					rb.position = safe;
					rb.linearVelocity = Vector2.zero;
				}
				what = $"moved to her nearest safe footing {safe}";
			}
			else
			{
				what = "no safe footing known, left where she is";
			}
		}
		if (!p2Fine || Time.unscaledTime >= nextSkipLog)
		{
			nextSkipLog = Time.unscaledTime + 10f;
			Plugin.Log.LogInfo($"[Out of room] not bringing P2 to P1: P1 at {p1.transform.position} is outside the room; P2 at {before} {what}");
		}
		return false;
	}

	private static void Postfix()
	{
		try
		{
			HeroController p2 = p2Hero();
			if (p2 == null || skipped)
			{
				skipped = false;
				return;
			}
			Vector3 at = p2.transform.position;
			float now = Time.unscaledTime;
			bool loop = now - lastTime < 10f && Vector2.Distance(at, lastSpot) < 3f;
			lastTime = now;
			lastSpot = at;
			HeroController p1 = HeroController.UnsafeInstance;
			bool down = p1Down();
			if (down)
			{
				Rescue.P2ReturnedAt = now;
			}
			// Brought back again without ever having stood a second on the footing she was given (she fell through): no good.
			if (now - lastSafeTime < 6f && stoodFor < 1f)
			{
				SafeSpot.Forget(lastSafe);
				Plugin.Log.LogInfo($"[Hazard fix] footing {lastSafe} given up: P2 never stood on it, brought back again {now - lastSafeTime:0.0}s later from {before}");
			}
			lastSafeTime = -100f;
			// P1 riding a cage lift: the cage's own crusher (under its floor) is no danger to a spot inside the cage.
			LiftControl lift = down ? null : SafeSpot.LiftUnder(p1);
			string danger = SafeSpot.Danger(at, lift);
			string why = down ? "P1 is down (its hidden body is no place to stand)" : danger != null ? "P1's spot is " + danger : loop ? "P2 was just brought here" : null;
			if (why == null && lift != null && SafeSpot.Danger(at) != null)
			{
				Plugin.Log.LogInfo($"[Hazard fix] P2 stays at P1's spot {at}: P1 rides the lift '{lift.name}', whose own damagers don't count");
			}
			// Which remembered footing: the one nearest P1. With P1 down, nearest P1's cocoon (where P2 must go anyway,
			// and a footing checked when it was placed), else nearest the room's hazard respawn. Not nearest P2's spot
			// before the move: after a hazard death that is where the hazard killed her, so the nearest footing was the
			// bottom of the spike pit she had just died in (Arborium_05, 2026-12-18).
			Vector3 near;
			Vector3 side; // no closed arena gate between this point and the footing
			string nearWhat;
			if (!down && p1 != null)
			{
				near = p1.transform.position;
				side = near;
				nearWhat = "P1";
			}
			else if (down && cocoonActive() && cocoonForP1() && cocoonHere())
			{
				near = cocoonPos();
				side = near;
				nearWhat = "P1's cocoon";
			}
			else if (down && SafeSpot.GetRoomRespawn(out near))
			{
				side = before; // the respawn point may be outside the arena she was fighting in
				nearWhat = "the room's hazard respawn";
			}
			else
			{
				near = before;
				side = before;
				nearWhat = "P2's spot before the move";
			}
			if (why == null)
			{
				return;
			}
			if (!SafeSpot.Nearest(p2, near, out Vector3 safe, side, down)
				&& !(down && SafeSpot.GetRoomRespawn(out safe) && !GateLockout.Between(side, safe)))
			{
				Plugin.Log.LogInfo($"[Hazard fix] P2 stays at {at} ({why}): no safe footing known on that side");
				return;
			}
			safe.z = at.z;
			p2.transform.position = safe;
			var rb = p2.GetComponent<Rigidbody2D>();
			if (rb != null)
			{
				rb.linearVelocity = Vector2.zero;
			}
			lastSpot = safe;
			lastSafe = safe;
			lastSafeTime = now;
			stoodFor = 0f;
			Plugin.Log.LogInfo($"[Hazard fix] P2 goes to a safe footing {safe} instead of {at} ({why}; the footing nearest {nearWhat} {near})");
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Hazard fix] P2 return: " + e.Message);
		}
	}
}
