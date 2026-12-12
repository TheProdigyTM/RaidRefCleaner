# RaidRefCleaner

> **DISCLAIMER — READ FIRST:** This mod is very use-case specific and may or may not help your setup. It was built around a specific mod list (listed under **Targets** below) to solve post-raid memory leaks we were running into.
> * If you run several of the targeted mods, it may help keep post-raid memory creep down.
> * If you don’t run any of these mods, it **probably won’t do much of anything** beyond running a post-raid garbage collection and asset unload.
> * It’s shared here because it works well for our group and is structured so anyone who knows their way around C# / reflection can easily expand the target list for their own modpack.

Tarkov leaks memory like a bucket with no bottom, and Unity’s garbage collector isn’t much help. I got tired of my 16 GB friends crashing after a raid or two, so I wrote this to clean up after the raid ends.

It won’t fix everything. It’s a mop, not a new floor. But it clears out the stuff mods forget to let go of, and it’s safe: I tested it the hard way, so you don’t have to.

A client-only BepInEx plugin for SPT 4.1.x (+ Fika). Author: **Devon (TheProdigalGoob)**. Current version: **1.9.11**.

---

## Install
* Extract `RaidRefCleaner.dll` into your `BepInEx/plugins/` folder.
* **Fika compatibility:** Client-only, so other players don’t need it and aren’t affected.

---

## What it does
After `EFT.GameWorld.OnDestroy` (a Harmony postfix), it waits 2 seconds, then:

1. **Phase 1:** Uses reflection to null or clear fields in a short list of mods that are still holding onto the finished raid (`GameWorld`, `Player`, `IPlayer`, `BotOwner`, and some EFT controllers). Then runs `GC.Collect()`.
2. **Phase 2:** About 13 seconds later (once the main menu settles), runs `Resources.UnloadUnusedAssets()` and another GC.

Both garbage collections and the asset unload can be turned off with **Force garbage collection** (section `Cleanup`, on by default). With it off, only the Phase 1 reference scrub runs and the game's own cleanup on the way back to the main menu (`Resources.UnloadUnusedAssets()` plus a forced collect) frees the memory.

It only touches the targets listed below. Everything else is left alone.  
It skips Hideout and trader dialog (`NarrateGameWorld`) teardown, and it cancels the cleanup if a new raid or Hideout starts loading before it finishes.

---

## Why
On a heavily modded install (~200 plugins), memory grew by several GB per raid and eventually crashed the lower-RAM players (`mono-2.0-bdwgc.dll`, `0xc0000005`). ODT-Telemetry’s `leaks.json` showed mods holding raid objects after exit.

---

## Does it work? (measured with ODT-Telemetry)
* Leak holders after a raid: **40 down to 9–10**.
* Clearing BigBrain’s `ExcludedLayers` removed the 16 held bots from the leak scan.
* Mono heap and Unity allocated memory are slightly lower after two raids.
* The cleaner by itself saves roughly **0.4 GB**. Honest answer: the big win came from ripping out heavy mods, not from this. It’s a tidy-up, not a cure.

---

## Targets

**Scanned for raid-type fields (static and instance):**
* `CustomSoundtrack.Plugin`
* `TraktorPerks.Client.Plugin`
* `AmandsSense.Components.AmandsSenseClass`
* `FOVFix.Plugin`
* `BotCensus.BotCensusPlugin`
* `NoMoreScopeRemote.HandDriver`
* `BotPlacementSystemClient.Utils.Utility`
* `SkillsExtended` `OnGameStartedPatch`
* `WTTClientCommonLib`
* `AishiKeys` (currency and press networks)
* `ISBSpecialForces` (loyalty state, revenge bridge, event population queue)
* `DrakiaXYZ.BigBrain` `BrainManager`
* `RealismCommonLib.Plugin`
* `KeyTips.PluginsCore`

**Explicit allowlist (collections and fields by name):**
AmandsSense `DeadPlayers` and `SenseWorlds`, BigBrain `ExcludedLayers`, WTTArmoryClient `<You>` backing field and `GameWorld`, and the nine `RealismCommonLib` per-raid components (`PlayerStateInstance`, `WeaponStateInstance`, `AimStateInstance`, `HealthStateInstance`, `HazardsStateInstance`, `GearStateInstance`, `FiringStateInstance`, `SkillStateInstance`, `ReloadStateInstance`).

---

## Things I tried to clean that bit me back
Each of these broke something in raid 2, so they’re out for good:

| Target | What broke |
| :--- | :--- |
| `AmandsGraphics.AmandsGraphicsClass` | `Update()` never null-checks `Player`, so it threw ~38,000 `NullReferenceExceptions` in the menu and Mono heap shot up to ~8 GB. Telemetry caught it, thanks ODT |
| `tarkin.doordash` (`OnPostfix` delegate) | Set once at startup. Null it and you can’t sprint through doors until you restart the game |
| `PressurePads` | Attachment keybinds stopped working |
| `KeepMeAlive` `BodyInteractableRuntime` | Couldn’t interact with corpses |
| `PackNStrap`, `PlayerEncumbranceBar`, `ImprovedSelfcare` `Globals` | Healthy Inventory layout broke |
| `WTT PackNStrap / Armory` (as targets) | Looting broke in raid 2 |
| `Aftermath` `BodyRegistry` | Corpse registry, so I left it alone |

---

## What I learned (the hard way)
* **Set-once vs set-per-raid.** If a mod assigns a field every raid, nulling it is safe. If it only assigns it once at startup, you just broke the feature until a restart. Easy check: if the log says “Nulled” in raid 1 but not in raid 2, the mod never set it again.
* **Don’t null something that’s read every frame** unless you know the mod null-checks it. Count the errors in Telemetry after each change.
* **Delegates and HUD state are usually startup-initialized.** Leave them alone.
* **One change at a time.** Run two raids, then compare errors and memory. Changing five things at once is how you end up not knowing which one broke it.

---

## Testing a new target
1. Add one target, rebuild, and bump the version in both the `[BepInPlugin]` attribute and the log line (ask me how I know).
2. Check the log to confirm the new version actually loaded.
3. Run two raids. In raid 2, make sure the mod’s feature still works. That’s the real test.
4. Capture Telemetry in the menu after raid 2: check `errors.json` for new errors, and `leaks.json` and `status.json` for holders and memory.
5. If anything breaks, pull the target.

---

## Build
* **Target Framework:** `net472`
* **References:** `0Harmony`, `Assembly-CSharp`, `BepInEx`, `UnityEngine`, `UnityEngine.CoreModule` (from the SPT install)
* **Output:** `RaidRefCleaner.dll` into `BepInEx/plugins/`

---

## Known limits
* Cached textures still add ~1.3–1.8 GB of creep per raid.
* It can’t shrink the big baseline of a ~200-plugin stack.

---

## AI Disclosure
I wrote the code myself and did all the testing and troubleshooting across 100+ raids to find the leaks and verify what broke. This is my first C# project of this scale, so I used AI (Claude) to help review my code, read through my telemetry, and catch bugs along the way, like the AmandsGraphics error spam. Every change was tested in raids before it went in.

If that’s a dealbreaker for you, totally understandable. I’d rather be upfront than hide it. This started as a personal project for my friend group, and I figured others might get some use out of it too.

---

## License
MIT License — see `LICENSE` for details.
