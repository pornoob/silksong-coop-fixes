// Bot de prueba (depuración): un bot sencillo juega como P2 con un mando falso de InControl.
//
// Sirve para probar el co-op a solas: Follow camina detrás de P1 y ataca a los enemigos cercanos;
// StayOnEnemy camina hasta el enemigo más cercano y se queda encima sin atacar (para probar golpes y heridas).
// El mando falso copia el TestPad del propio mod (DebugAutoTests): se conecta a InputManager y se le fuerza
// a P2 en cada fotograma; el mando real de P2 queda sin usar mientras el bot está encendido.
// Se aprieta por acción (Left, Jump, Attack...), no por botón: se mira a qué control está asociada cada acción
// en el juego de acciones de P2 (copiado del de P1) y se aprieta ese control.
// Modo: [Debug] TestBot en el cfg, o al vuelo el archivo SilksongCoopFixes.testbot.txt en BepInEx/config
// (primera palabra: Off, Follow o StayOnEnemy); si el archivo existe, manda sobre el cfg.
// Tecla [Debug] TestBotKey (F3 por defecto): alterna Off/Follow escribiendo ese archivo, con un aviso breve en pantalla.
using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using InControl;
using UnityEngine;

namespace SilksongCoopCamera;

internal enum BotMode { Off, Follow, StayOnEnemy }

internal static class TestBot
{
	internal static ConfigEntry<BotMode> Mode;
	internal static ConfigEntry<KeyCode> ToggleKey;

	// Archivo de modo al vuelo.
	private static string filePath;
	private static float nextFileCheck;
	private static bool fileSeen;
	private static DateTime fileStamp;
	private static BotMode? fileMode;
	private static BotMode? keyMode; // solo si la tecla no pudo escribir el archivo; manda sobre el cfg cuando no hay archivo
	private static BotMode effective = BotMode.Off;

	// Reflexión (una vez, perezosa).
	private static bool resolved, broken;
	private static Func<HeroActions> p2Actions;
	private static PropertyInfo p2DeviceProp;
	private static Func<bool> p1Down, p2Down;
	// El capullo del mod (CoopCocoon): si guarda a P1 en esta sala, el bot va y lo golpea.
	private static Func<bool> cocoonActive, cocoonForP1, cocoonHere;
	private static Func<Vector3> cocoonPos;
	private static float nextCocoonLog;

	private static BotPad pad;
	private static InputDevice padBefore; // el mando que tenía P2 antes del bot, para devolvérselo al apagar
	private static float nextForceLog;

	// Controles resueltos por acción.
	private static InputControlType cLeft, cRight, cUp, cDown, cJump, cAttack, cDash;
	private static float nextBindingCheck;
	private static string lastBindingLog;

	// Cerebro: reloj propio que solo avanza cuando el bot juega (no corre en pausa).
	private static float botTime;
	private static bool moving;
	private static float jumpHoldUntil = -1f, jumpReadyAt;
	private static float blockedFor, nextBlockedJump;
	private static float nextAttackAt;
	private static float nextHigherJump;
	private static int attackFrames;
	private static readonly List<HealthManager> enemies = new List<HealthManager>();
	private static float nextEnemyRefresh;
	private static float nextStatusLog;

	// Aviso en pantalla tras la tecla.
	private const string ToastFollow = "Bot P2: Follow", ToastOff = "Bot P2: Off";
	private static float toastUntil;
	private static GUIContent toastText;
	private static GUIContent toastFollow, toastOff;
	private static GUIStyle toastStyle;

	private static string FilePath => Path.Combine(BepInEx.Paths.ConfigPath, "SilksongCoopFixes.testbot.txt");

	internal static void Tick()
	{
		float now = Time.unscaledTime;
		if (ToggleKey != null && ToggleKey.Value != KeyCode.None && BepInEx.UnityInput.Current.GetKeyDown(ToggleKey.Value))
		{
			OnKey(now);
		}
		if (now >= nextFileCheck)
		{
			nextFileCheck = now + 1f;
			CheckFile();
		}
		BotMode want = fileMode ?? keyMode ?? (Mode != null ? Mode.Value : BotMode.Off);
		if (want != effective)
		{
			Plugin.Log.LogInfo($"[Test bot] mode {effective} -> {want} ({(fileMode.HasValue ? "file" : keyMode.HasValue ? "key" : "config")})");
			effective = want;
		}
		if (effective == BotMode.Off)
		{
			if (pad != null && pad.IsAttached)
			{
				Detach(true);
			}
			return;
		}
		if (broken || !Coop.Bind())
		{
			return;
		}
		if (Coop.InP2())
		{
			return;
		}
		if (!Resolve())
		{
			return;
		}
		if (!Coop.P2Exists())
		{
			if (pad != null && pad.IsAttached)
			{
				Detach(false);
			}
			return;
		}
		bool starting = pad == null || !pad.IsAttached;
		if (pad == null)
		{
			pad = new BotPad();
		}
		HeroActions actions = p2Actions();
		if (actions == null)
		{
			return;
		}
		if (starting)
		{
			InputDevice cur = (InputDevice)p2DeviceProp.GetValue(null);
			padBefore = cur != null && cur != InputDevice.Null && cur != pad ? cur : null;
			// Antes de conectar: el prefijo del mod en ControllerAttached solo salta el del juego si el mando ya es CoopInput.P2Device.
			p2DeviceProp.SetValue(null, pad);
			InputManager.AttachDevice(pad);
			nextBindingCheck = 0f;
		}
		ForcePad(actions, now);
		if (now >= nextBindingCheck)
		{
			nextBindingCheck = now + 2f;
			ResolveBindings(actions);
		}
		Brain(now);
	}

	// Tecla: Off -> Follow; cualquier otro modo (también StayOnEnemy) -> Off. Se guarda en el archivo para que sobreviva a un reinicio.
	private static void OnKey(float now)
	{
		BotMode next = effective == BotMode.Off ? BotMode.Follow : BotMode.Off;
		if (filePath == null)
		{
			filePath = FilePath;
		}
		Plugin.Log.LogInfo($"[Test bot] key {ToggleKey.Value}: {effective} -> {next}");
		bool written = false;
		try
		{
			File.WriteAllText(filePath, next.ToString() + Environment.NewLine);
			written = true;
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Test bot] can't write " + filePath + ", the key's choice applies until a restart only: " + e.Message);
		}
		fileMode = next;
		keyMode = written ? (BotMode?)null : next;
		// Que CheckFile no lo relea como cambio. Si no se pudo escribir y no hay archivo, CheckFile pondrá fileMode = null y keyMode toma el relevo.
		if (File.Exists(filePath))
		{
			fileSeen = true;
			fileStamp = File.GetLastWriteTimeUtc(filePath);
		}
		if (toastFollow == null)
		{
			toastFollow = new GUIContent(ToastFollow);
			toastOff = new GUIContent(ToastOff);
		}
		toastText = next == BotMode.Follow ? toastFollow : toastOff;
		toastUntil = now + 2.5f;
	}

	// Llamado desde Plugin.OnGUI: aviso centrado arriba durante 2,5 s tras la tecla.
	internal static void OnGUI()
	{
		if (Time.unscaledTime >= toastUntil || toastText == null)
		{
			return;
		}
		Event ev = Event.current;
		if (ev == null || ev.type != EventType.Repaint)
		{
			return;
		}
		if (toastStyle == null)
		{
			// Sin TextAnchor/FontStyle (su ensamblado no está referenciado): se centra a mano con CalcSize.
			toastStyle = new GUIStyle(GUI.skin.label) { wordWrap = false };
		}
		float scale = Screen.height / 1080f;
		toastStyle.fontSize = Mathf.Max(12, Mathf.RoundToInt(28f * scale));
		Vector2 sz = toastStyle.CalcSize(toastText);
		float x = (Screen.width - sz.x) * 0.5f;
		float y = 60f * scale;
		float shadow = Mathf.Max(1f, 2f * scale);
		toastStyle.normal.textColor = Color.black;
		GUI.Label(new Rect(x + shadow, y + shadow, sz.x, sz.y), toastText, toastStyle);
		toastStyle.normal.textColor = Color.white;
		GUI.Label(new Rect(x, y, sz.x, sz.y), toastText, toastStyle);
	}

	private static void CheckFile()
	{
		if (filePath == null)
		{
			filePath = FilePath;
		}
		if (!File.Exists(filePath))
		{
			fileSeen = false;
			fileMode = null;
			return;
		}
		DateTime stamp = File.GetLastWriteTimeUtc(filePath);
		if (fileSeen && stamp == fileStamp)
		{
			return;
		}
		fileSeen = true;
		fileStamp = stamp;
		string text;
		try
		{
			text = File.ReadAllText(filePath);
		}
		catch (Exception e)
		{
			Plugin.Log.LogWarning("[Test bot] can't read " + filePath + ", ignored: " + e.Message);
			fileMode = null;
			return;
		}
		string word = text.Trim();
		int cut = word.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
		if (cut >= 0)
		{
			word = word.Substring(0, cut);
		}
		if (word.Length > 0 && Enum.TryParse(word, true, out BotMode m) && Enum.IsDefined(typeof(BotMode), m) && !char.IsDigit(word[0]))
		{
			fileMode = m;
			keyMode = null;
		}
		else
		{
			fileMode = null;
			Plugin.Log.LogWarning($"[Test bot] '{word}' in {filePath} is not Off/Follow/StayOnEnemy; file ignored, the config value rules");
		}
	}

	private static bool Resolve()
	{
		if (resolved)
		{
			return true;
		}
		try
		{
			Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo") ?? throw new TypeLoadException("SilksongCoop.PlayerTwo");
			Type ci = AccessTools.TypeByName("SilksongCoop.CoopInput") ?? throw new TypeLoadException("SilksongCoop.CoopInput");
			p2Actions = AccessTools.MethodDelegate<Func<HeroActions>>(AccessTools.PropertyGetter(pt, "Actions"));
			p2DeviceProp = AccessTools.Property(ci, "P2Device") ?? throw new MissingMemberException("CoopInput.P2Device");
			if (p2DeviceProp.GetSetMethod(true) == null)
			{
				throw new MissingMemberException("CoopInput.P2Device setter");
			}
			p2Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopHealth"), "P2Down"));
			p1Down = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopP1Down"), "Down"));
			try
			{
				Type cc = AccessTools.TypeByName("SilksongCoop.CoopCocoon");
				cocoonActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "Active"));
				cocoonForP1 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "ForP1"));
				cocoonHere = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(cc, "InThisRoom"));
				cocoonPos = AccessTools.MethodDelegate<Func<Vector3>>(AccessTools.PropertyGetter(cc, "StandPos"));
			}
			catch (Exception e)
			{
				cocoonActive = null;
				Plugin.Log.LogWarning("[Test bot] CoopCocoon not found; the bot won't free P1 from the cocoon: " + e.Message);
			}
			resolved = true;
			return true;
		}
		catch (Exception e)
		{
			broken = true;
			Plugin.Log.LogWarning("[Test bot] SilksongCoop internals not found, test bot disabled for this session: " + e.Message);
			return false;
		}
	}

	// Cada fotograma: P2 usa el mando del bot. El mod o PadClaim pueden reasignar; esto gana.
	private static void ForcePad(HeroActions actions, float now)
	{
		InputDevice cur = (InputDevice)p2DeviceProp.GetValue(null);
		if (cur == pad && actions.Device == pad)
		{
			return;
		}
		p2DeviceProp.SetValue(null, pad);
		actions.Device = pad;
		actions.ClearInputState();
		if (now >= nextForceLog)
		{
			nextForceLog = now + 5f;
			Plugin.Log.LogInfo($"[Test bot] P2's pad forced to the bot pad (was '{(cur == null || cur == InputDevice.Null ? "none" : cur.Name)}')");
		}
	}

	// Apagar: soltar todo y desconectar como DetachPad del mod. Antes se le devuelve a P2 su mando de antes,
	// para que la reasignación (y PadClaim) lo vean como "el mando de P2 sigue conectado" y no dejen a P2 sin mando.
	private static void Detach(bool restore)
	{
		pad.LetAll();
		if (restore && resolved && Coop.P2Exists() && padBefore != null && padBefore.IsAttached)
		{
			HeroActions actions = p2Actions();
			if ((InputDevice)p2DeviceProp.GetValue(null) == pad)
			{
				p2DeviceProp.SetValue(null, padBefore);
			}
			if (actions != null && actions.Device == pad)
			{
				actions.Device = padBefore;
				actions.ClearInputState();
			}
		}
		GameManager gm = GameManager.UnsafeInstance;
		InputHandler ih = gm != null ? gm.GetComponent<InputHandler>() : null;
		if (ih != null && ih.gameController == pad)
		{
			ih.gameController = InputDevice.Null;
		}
		InputManager.DetachDevice(pad);
		padBefore = null;
		moving = false;
		jumpHoldUntil = -1f;
		blockedFor = 0f;
		attackFrames = 0;
		Plugin.Log.LogInfo("[Test bot] off; bot pad detached");
	}

	private static InputControlType Bound(PlayerAction a, InputControlType fallback)
	{
		if (a != null)
		{
			var list = a.UnfilteredBindings;
			for (int i = 0; i < list.Count; i++)
			{
				if (list[i] is DeviceBindingSource d && BotPad.Has(d.Control))
				{
					return d.Control;
				}
			}
		}
		return fallback;
	}

	private static void ResolveBindings(HeroActions a)
	{
		cLeft = Bound(a.Left, InputControlType.LeftStickLeft);
		cRight = Bound(a.Right, InputControlType.LeftStickRight);
		cUp = Bound(a.Up, InputControlType.LeftStickUp);
		cDown = Bound(a.Down, InputControlType.LeftStickDown);
		cJump = Bound(a.Jump, InputControlType.Action1);
		cAttack = Bound(a.Attack, InputControlType.Action3);
		cDash = Bound(a.Dash, InputControlType.RightTrigger);
		string s = $"Left={cLeft}, Right={cRight}, Up={cUp}, Down={cDown}, Jump={cJump}, Attack={cAttack}, Dash={cDash}";
		if (s != lastBindingLog)
		{
			lastBindingLog = s;
			Plugin.Log.LogInfo("[Test bot] bindings: " + s);
		}
	}

	private static bool Down(Func<bool> f) => f != null && f();

	private static bool Usable(HeroController h)
	{
		return h != null && h.gameObject.activeInHierarchy && !h.cState.dead && !h.cState.hazardDeath && !h.cState.hazardRespawning;
	}

	private static bool Alive(HealthManager hm)
	{
		return hm != null && hm.gameObject.activeInHierarchy && !hm.isDead && hm.hp > 0;
	}

	// Salidas tempranas del cerebro: no arrastrar estado viejo.
	private static void Idle()
	{
		moving = false;
		blockedFor = 0f;
		attackFrames = 0;
	}

	private static void Brain(float now)
	{
		pad.LetAll();
		GameManager gm = GameManager.UnsafeInstance;
		if (gm != null && (gm.isPaused || gm.IsGamePaused()))
		{
			Idle();
			return;
		}
		HeroController p2 = Coop.P2Hero();
		if (p2 == null || !p2.gameObject.activeInHierarchy || Down(p2Down))
		{
			Idle();
			return;
		}
		HeroControllerStates s = p2.cState;
		if (s.dead || s.hazardDeath || s.hazardRespawning || s.transitioning || p2.controlReqlinquished)
		{
			Idle();
			return;
		}
		float dt = Time.deltaTime;
		botTime += dt;
		float t = botTime;

		if (t >= nextEnemyRefresh)
		{
			nextEnemyRefresh = t + 0.5f;
			enemies.Clear();
			enemies.AddRange(UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None));
		}
		Vector2 me = p2.transform.position;
		int live = 0;
		HealthManager nearest = null, close = null;
		float nearestD = 30f, closeD = float.MaxValue;
		for (int i = 0; i < enemies.Count; i++)
		{
			HealthManager hm = enemies[i];
			if (!Alive(hm))
			{
				continue;
			}
			live++;
			Vector2 ep = hm.transform.position;
			float d = Vector2.Distance(me, ep);
			if (d <= nearestD)
			{
				nearestD = d;
				nearest = hm;
			}
			if (Mathf.Abs(ep.x - me.x) <= 2.6f && Mathf.Abs(ep.y - me.y) <= 2f && d < closeD)
			{
				closeD = d;
				close = hm;
			}
		}

		// Objetivo.
		bool onEnemy = effective == BotMode.StayOnEnemy && nearest != null;
		bool hasTarget = false;
		bool onCocoon = false;
		Vector2 target = me;
		string targetName = "none";
		if (onEnemy)
		{
			hasTarget = true;
			target = nearest.transform.position;
			targetName = nearest.gameObject.name;
		}
		else
		{
			HeroController p1 = Coop.P1Hero() ?? HeroController.UnsafeInstance;
			if (p1 != null && p1 != p2 && Usable(p1) && !Down(p1Down))
			{
				hasTarget = true;
				target = p1.transform.position;
				targetName = "P1";
			}
			else if (Down(p1Down) && cocoonActive != null && cocoonActive() && cocoonForP1() && cocoonHere())
			{
				// P1 está en el capullo en esta sala: ir hasta él y golpearlo (el mod lo abre a los 3 golpes).
				hasTarget = true;
				onCocoon = true;
				target = cocoonPos();
				targetName = "P1's cocoon";
			}
		}
		float stop = onEnemy ? 0.3f : onCocoon ? 0.9f : 2f;
		float resume = onEnemy ? 0.8f : onCocoon ? 1.3f : 3f;
		float dx = target.x - me.x;
		int dir = 0;
		if (hasTarget)
		{
			float adx = Mathf.Abs(dx);
			if (moving && adx <= stop)
			{
				moving = false;
			}
			else if (!moving && adx > resume)
			{
				moving = true;
			}
			if (moving)
			{
				dir = dx > 0f ? 1 : -1;
			}
		}
		else
		{
			moving = false;
		}

		// Ataque (solo Follow): mirar al enemigo cercano y tocar Attack 2 fotogramas cada 0.45 s.
		bool attack = false;
		if (effective == BotMode.Follow && close != null)
		{
			float ex = close.transform.position.x - me.x;
			bool right = ex >= 0f;
			if (s.facingRight != right)
			{
				dir = right ? 1 : -1;
			}
			if (attackFrames <= 0 && t >= nextAttackAt)
			{
				nextAttackAt = t + 0.45f;
				attackFrames = 2;
			}
		}
		// Capullo de P1 a tiro (y sin enemigo pegado): mirarlo y golpear; hacia arriba si cuelga justo encima.
		bool strikeUp = false;
		if (onCocoon && close == null && Mathf.Abs(dx) <= 1.6f && Mathf.Abs(target.y - me.y) <= 3.5f)
		{
			bool right = dx >= 0f;
			strikeUp = target.y - me.y > 1.2f && Mathf.Abs(dx) <= 1.0f;
			if (!strikeUp && Mathf.Abs(dx) > 0.2f && s.facingRight != right)
			{
				dir = right ? 1 : -1;
			}
			if (attackFrames <= 0 && t >= nextAttackAt)
			{
				nextAttackAt = t + 0.45f;
				attackFrames = 2;
				if (now >= nextCocoonLog)
				{
					nextCocoonLog = now + 3f;
					Plugin.Log.LogInfo($"[Test bot] striking P1's cocoon at ({target.x:F1},{target.y:F1}) from ({me.x:F1},{me.y:F1}){(strikeUp ? " (upwards)" : "")}");
				}
			}
		}
		if (attackFrames > 0)
		{
			attackFrames--;
			attack = true;
		}

		// Salto: mantener 0.30 s, luego soltar al menos 0.15 s.
		float vx = p2.Body != null ? p2.Body.linearVelocity.x : 0f;
		if (dir != 0 && Mathf.Abs(vx) < 0.5f)
		{
			blockedFor += dt;
		}
		else
		{
			blockedFor = 0f;
		}
		bool jumping = t < jumpHoldUntil;
		if (!jumping && t >= jumpReadyAt && s.onGround)
		{
			float dy = target.y - me.y;
			// Saltar por altura solo si el objetivo está cerca en x o vamos hacia él, y no absurdamente alto;
			// sobre un enemigo volador, como mucho un salto por segundo.
			bool higher = hasTarget && dy > 1.5f && dy < 8f && (dir != 0 || Mathf.Abs(dx) <= 4f)
				&& (!onEnemy || t >= nextHigherJump);
			bool blocked = blockedFor > 0.35f && t >= nextBlockedJump;
			if (higher || blocked)
			{
				if (higher)
				{
					nextHigherJump = t + 1f;
				}
				if (blocked && !higher)
				{
					nextBlockedJump = t + 0.8f;
				}
				blockedFor = 0f;
				jumpHoldUntil = t + 0.30f;
				jumpReadyAt = jumpHoldUntil + 0.15f;
				jumping = true;
			}
		}

		if (dir > 0)
		{
			pad.Hold(cRight);
		}
		else if (dir < 0)
		{
			pad.Hold(cLeft);
		}
		if (jumping)
		{
			pad.Hold(cJump);
		}
		if (attack)
		{
			pad.Hold(cAttack);
			if (strikeUp)
			{
				pad.Hold(cUp);
			}
		}

		if (now >= nextStatusLog)
		{
			nextStatusLog = now + 5f;
			var held = new StringBuilder();
			if (dir > 0) held.Append("Right");
			if (dir < 0) held.Append("Left");
			if (jumping) held.Append(held.Length > 0 ? ", Jump" : "Jump");
			if (attack) held.Append(held.Length > 0 ? ", Attack" : "Attack");
			string tgt = hasTarget ? $"'{targetName}' ({target.x:F1},{target.y:F1})" : "none";
			Plugin.Log.LogInfo($"[Test bot] {effective}: P2 ({me.x:F1},{me.y:F1}) -> target {tgt}, dx {dx:F1}, holding [{held}], enemies {live}");
		}
	}

	// Mando falso, como el TestPad del mod.
	private sealed class BotPad : InputDevice
	{
		private static readonly InputControlType[] Buttons =
		{
			InputControlType.LeftStickLeft, InputControlType.LeftStickRight, InputControlType.LeftStickUp, InputControlType.LeftStickDown,
			InputControlType.DPadLeft, InputControlType.DPadRight, InputControlType.DPadUp, InputControlType.DPadDown,
			InputControlType.Action1, InputControlType.Action2, InputControlType.Action3, InputControlType.Action4,
			InputControlType.LeftBumper, InputControlType.RightBumper, InputControlType.LeftTrigger, InputControlType.RightTrigger,
		};

		// Indexado por el valor del control (todos los de arriba son < 32).
		private readonly bool[] held = new bool[32];

		internal static bool Has(InputControlType c)
		{
			for (int i = 0; i < Buttons.Length; i++)
			{
				if (Buttons[i] == c)
				{
					return true;
				}
			}
			return false;
		}

		public BotPad()
			: base("CoopFixesTestBot")
		{
			DeviceClass = InputDeviceClass.Controller;
			DeviceStyle = (InputDeviceStyle)1; // Xbox360: el estilo genérico que usan las pruebas del mod
			for (int i = 0; i < Buttons.Length; i++)
			{
				AddControl(Buttons[i], Buttons[i].ToString());
			}
		}

		public void Hold(InputControlType c)
		{
			int i = (int)c;
			if (i >= 0 && i < held.Length)
			{
				held[i] = true;
			}
		}

		public void Let(InputControlType c)
		{
			int i = (int)c;
			if (i >= 0 && i < held.Length)
			{
				held[i] = false;
			}
		}

		public void LetAll()
		{
			Array.Clear(held, 0, held.Length);
		}

		public override void Update(ulong updateTick, float deltaTime)
		{
			for (int i = 0; i < Buttons.Length; i++)
			{
				InputControlType c = Buttons[i];
				UpdateWithState(c, held[(int)c], updateTick, deltaTime);
			}
		}
	}
}
