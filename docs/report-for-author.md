# Bug report and fixes for True Local Co-op (SilksongCoop 0.1.1)

Hi! My partner and I play Silksong with your mod on a Steam Deck, and we love it. While playing we ran into
several bugs. I wrote a small BepInEx add-on that patches them with Harmony, without touching your DLL. Source:
https://github.com/pornoob/silksong-coop-fixes. Below is each bug, the root cause we found, and how the add-on fixes it, in case you want to
fold any of it into the mod. Status: ✅ confirmed in game, 🧪 fix written but not confirmed yet.

## Gameplay
1. **Sand worms (Sand Centipede) always act on P1.** ✅
   Cause: `Sand Centipede Hero Damager` has no `HealthManager`, so `CoopTargeting.EnemyInfo` doesn't treat it as an
   enemy. Its FSM ("Control" → 'Hazard Hit' → DamageHeroDirectly), the grab, the "Roar and Wound States" lock,
   no-gravity and collider-off all hit `HeroController.instance`, which is P1. P1 freezes mid-air or becomes a
   ghost while P2 is the one in the sand.
   Fix: prefix/finalizer on `FsmState.OnEnter/OnUpdate/OnFixedUpdate/OnLateUpdate/OnExit`. FSMs under a
   "Sand Centipede" object run in `PlayerContext.EnterP2()` when P2 is in the sand (or closest to the worm), and
   the choice is held during a grab.
2. **Water makes P1 float/swim in the air when P2 touches water.** 🧪
   Suspected cause: `HeroWaterController.Start()` stores `hc = HeroController.instance`, so P2's controller may
   drive P1. `CoopCutscene` then puts P2 into "cutscene follow", and both are stuck.
   Fix: repoint `hc`/`animCtrl`/`vc` and move the `OnTakenDamage` handler to the owning hero.
3. **Camera stays FROZEN after a hazard death** (quicksand, worms), especially while P2 is cocooned. ✅
   `RestoreCamera` doesn't handle FROZEN. Fix: `StopFreeze` once nobody is dying, respawning or in a cutscene,
   also while P2 is parked.
4. **P2's hazard return lands on P1's spot even when P1 is down.** ✅ P1's hidden body hung over spikes, so P2
   respawned onto the spikes again and again. Fix: remembered safe footings per scene.
5. **P1's hazard return can be inside terrain** (`hazardRespawnLocation` + `FindGroundPoint` returned a point
   under the sand). ✅ Fix: reject spots that overlap the Terrain layer.
6. **Hits sometimes land on the other player** (e.g. an enemy touching P2 damages P1). 🧪 Fix: compare contact
   distance to both players. Note: your `TakeDamagePrefix` enters P2 context for every P2 hit.
7. **P2's pad sleeps and comes back:** `AssignDevices` gives P2 "the second pad" (often the Deck's built-in pad)
   and adds P2's real pad to P1. ✅ Fix: keep P2's pad while it's attached; a pad that reconnects goes back to P2.

## HUD for P2 (looks like P1's)
- tk2d mask clones, the crest frame (`BindOrbHudFrame` idle clip per crest), a cloned silk spool with animated
  threads, and tool icons with the radial ring (tool type colour, uses left / storage). Skills are dimmed when
  silk < `SilkSkillCost`.
- P2's build (crest and tools) is saved across game restarts. `JsonUtility` couldn't serialize `BuildFile`.

## Other
- Camera look-ahead, so obstacles at the screen edge stay visible.
- P2 can rest at a bench to revive a downed P1.
- Bell Beast travel: a P2 rider is drawn next to P1.

Happy to share anything or adapt it to your code base. Thanks for the mod!
