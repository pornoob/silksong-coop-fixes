// P2 también avanza los diálogos que nadie "inició" apretando arriba.
//
// El mod solo deja que el mando de P2 mueva el set de acciones de P1 (CoopInput.SharePadWithP1) mientras dura una
// interacción que P2 empezó con arriba (CoopInteract) o el inventario del banco. Una charla que arranca sola
// (zona "Force Talk Range" de la doctora en Belltown_Room_doctor, escenas de NPC, etc.) pasa por el "cutscene
// follow" y ahí el mando de P2 no cuenta: solo P1 puede pasar el texto o elegir Sí/No.
// Aquí: mientras hay un cuadro de diálogo (o un Sí/No) abierto y P1 no tiene el control, se comparte el mando de
// P2 con P1, igual que hace el mod en sus interacciones. Se suelta en cuanto el cuadro se cierra.
using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoopCamera;

[HarmonyPatch]
internal static class DialogueSharePatch
{
	internal static ConfigEntry<bool> Enabled;

	// Between two boxes of the same talk (text -> Yes/No, one conversation -> the next) nothing is open for a moment.
	private const float GraceSeconds = 0.3f;

	private static PropertyInfo shareProp;
	private static Func<bool> p2Exists;
	private static Func<bool> inP2;
	private static Func<bool> interactActive;
	private static Func<bool> followActive;
	private static Func<HeroActions> p2Actions;
	private static FieldInfo dialogueInstance;
	private static FieldInfo dialogueRunning;
	private static FieldInfo yesNoInstance;
	private static FieldInfo questInstance; // the Yes/No that accepts or hands in a wish
	private static FieldInfo yesNoYes;
	private static FieldInfo yesNoNo;
	private static bool ours;
	private static Component board; // the wish board last opened (its own pane, no dialogue or Yes/No box)
	private static float lastOpen = -10f;

	private static MethodBase TargetMethod()
	{
		Type coopInput = AccessTools.TypeByName("SilksongCoop.CoopInput");
		Type pt = AccessTools.TypeByName("SilksongCoop.PlayerTwo");
		shareProp = AccessTools.Property(coopInput, "SharePadWithP1") ?? throw new MissingMemberException("CoopInput.SharePadWithP1");
		p2Exists = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(pt, "Exists"));
		p2Actions = AccessTools.MethodDelegate<Func<HeroActions>>(AccessTools.PropertyGetter(pt, "Actions"));
		inP2 = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.PlayerContext"), "InP2"));
		interactActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopInteract"), "Active"));
		followActive = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(AccessTools.TypeByName("SilksongCoop.CoopCutscene"), "Active"));
		dialogueInstance = AccessTools.Field(typeof(DialogueBox), "_instance") ?? throw new MissingFieldException("DialogueBox._instance");
		dialogueRunning = AccessTools.Field(typeof(DialogueBox), "isDialogueRunning") ?? throw new MissingFieldException("DialogueBox.isDialogueRunning");
		yesNoInstance = AccessTools.Field(typeof(DialogueYesNoBox), "_instance");
		questInstance = AccessTools.Field(typeof(QuestYesNoBox), "_instance");
		if (questInstance == null)
		{
			Plugin.Log.LogWarning("[Dialogue share] quest box field not found: P2 can't accept wishes in talks she didn't start");
		}
		yesNoYes = AccessTools.Field(typeof(YesNoBox), "currentYes");
		yesNoNo = AccessTools.Field(typeof(YesNoBox), "currentNo");
		if (yesNoInstance == null || yesNoYes == null || yesNoNo == null)
		{
			Plugin.Log.LogWarning("[Dialogue share] Yes/No box fields not found: P2 can pass text but not choose Yes/No in talks she didn't start");
		}
		return AccessTools.Method(coopInput, "Tick");
	}

	// The board's pane sits on its own object and is deactivated once it has closed.
	internal static void NoteBoard(Component opened) => board = opened;

	private static bool BoxOpen()
	{
		if (board != null && board.gameObject.activeInHierarchy)
		{
			return true;
		}
		var box = dialogueInstance.GetValue(null) as DialogueBox;
		if (box != null && (bool)dialogueRunning.GetValue(box))
		{
			return true;
		}
		return IsAsking(yesNoInstance) || IsAsking(questInstance);
	}

	// Both Yes/No boxes (plain and quest) keep their answers in YesNoBox while they are open.
	private static bool IsAsking(FieldInfo instance)
	{
		if (instance == null || yesNoYes == null || yesNoNo == null)
		{
			return false;
		}
		var box = instance.GetValue(null) as YesNoBox;
		return box != null && box.gameObject.activeInHierarchy && (yesNoYes.GetValue(box) != null || yesNoNo.GetValue(box) != null);
	}

	private static void Release(string why)
	{
		if (!ours)
		{
			return;
		}
		ours = false;
		shareProp.SetValue(null, false);
		Plugin.Log.LogInfo("[Dialogue share] P2's pad no longer moves the dialogue (" + why + ")");
	}

	// Before the mod's Tick, so its EnsureP1Exclusion applies the change in the same frame.
	private static void Prefix()
	{
		if (inP2())
		{
			return;
		}
		if (Enabled == null || !Enabled.Value)
		{
			Release("option off");
			return;
		}
		if (!p2Exists())
		{
			ours = false; // the mod clears the flag itself when P2 goes
			return;
		}
		if (interactActive())
		{
			ours = false; // an interaction P2 started: the mod shares and unshares on its own
			return;
		}
		HeroController p1 = HeroController.UnsafeInstance;
		// Only while the mod's cutscene follow holds P2 too: her buttons do nothing else then.
		bool noControl = p1 != null && p1.controlReqlinquished && followActive();
		float now = Time.unscaledTime;
		if (noControl && BoxOpen())
		{
			lastOpen = now;
		}
		bool want = noControl && now - lastOpen < GraceSeconds;
		bool shared = (bool)shareProp.GetValue(null);
		if (!want)
		{
			Release(noControl ? "box closed" : "P1 has control back or the cutscene follow ended");
			return;
		}
		if (shared)
		{
			return; // ours already, or the bench inventory's
		}
		if (ours)
		{
			ours = false; // someone else turned it off (bench menu closing): start over
		}
		if (now - lastOpen > 0f)
		{
			return; // only take it while a box is really open, not during the grace
		}
		HeroActions a = p2Actions();
		if (a == null || a.Up.IsPressed || a.Down.IsPressed)
		{
			return; // same rule as the mod: not while P2 holds up/down
		}
		shareProp.SetValue(null, true);
		ours = true;
		Plugin.Log.LogInfo("[Dialogue share] a dialogue box is open in a talk P2 didn't start with Up: P2's pad can pass it too");
	}
}

[HarmonyPatch(typeof(QuestItemBoard), "OpenPane")]
internal static class QuestBoardOpenPatch
{
	private static void Postfix(QuestItemBoard __instance) => DialogueSharePatch.NoteBoard(__instance);
}
