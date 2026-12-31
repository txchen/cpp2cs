# Test scenes, progression, platform behavior and release boundaries

## Fast verification loop

1. **Logic edits:** Reproduce the failure in a headless, pure .NET test. Use fixed inputs to check branch outcomes, write order and state changes without Unity. Run the regression after each edit. For IL2CPP, [preview the edited methods](parity.md#preview-method-edits). Reserve engine behavior for the Editor and Player.
2. **Each wave:** Combine import, compilation, binding checks and focused PlayMode tests in one Editor launch. Capture results for each stage. A skipped stage is not a pass. For Unity 6, include the [static gates](unity-6-gates.md).
3. **Code-only changes:** Freeze the validated AssetBundles and their manifest. Build the Player incrementally against that set. Check bundle hashes before reuse. Rebuild affected bundles and dependencies if assets, shaders, serialization layouts, build settings, packages or the target change. Check the final shipping build separately.

### Fast input bridge

For each UI regression, feed press, hold and release frames through an input shim you control, such as a test implementation of `Rewired_Core`. Let the real input loop drive focus, UI events and callbacks. Wait through cutscenes. Assert the resulting screen and gameplay state. Do not call handlers directly or force progression. Keep the bridge test-only. Reserve slow browser or full-Player UI automation for one final release gate on the shipping build.

### First native Player tour

Start a live visual tour as soon as the first native Player boots. Do not wait for full parity. Use disposable copies of compatible offline saves with cloud sync off.

- Load separate saves for early, mid and late maps. At each stop, inspect the rendered map, open and close core UI panels, enter combat and return to the map. Compare sprites, localized text, particles and state changes with the expected behavior.
- Quit normally. Capture the full log through process exit. Split it at the quit request. Require **0/0** `NullReferenceException` counts (live/quit) and apply the [Player log gate](#runtime-playerlog-gate-template). Missing shutdown evidence leaves the check open.
- Record each stop, visual defect and blocked route privately. Repeat affected stops after fixes. A save jump does not prove progression between stops.

### Close each wave

Write a six-line retrospective, one line per item:

1. Scope and intended behavior.
2. First failing case and root cause.
3. Change and supporting evidence.
4. Checks run, time spent and coverage gaps.
5. What slowed the work or let the defect escape.
6. One process change and how to test it next wave.

Request an independent, read-only review of the diff, original evidence and test coverage. Resolve findings and rerun affected checks before closing the wave.

## Non-Code Visual/Audio/Engine Parity Checklist

Run the [silent-degradation recovery playbook](middleware.md#silent-degradation-recovery-playbook) before broad scene testing. Also check the following:

- Compare texture `WrapMode` on each axis, `sRGB` and `NormalMap` import settings. Test tiled UVs and lighting.
- Trace SpriteAtlas requests through `SpriteAtlasManager.atlasRequested`. Confirm that requested sprites load in the player.
- Change bus volume during playback. Compare sorting layer IDs and order. Test each interacting physics layer pair.
- Render localized text with TMP. Check missing glyphs and fallback fonts.

### Headless behavior and walkability

Run without graphics or a physical device. Add virtual keyboard or gamepad devices to the Unity Input System. Queue press, hold and release states through the real action maps. Advance input updates, gameplay and physics at fixed steps. Record the action values, displacement, grounded state, collisions and objective changes.

Sweep reachable routes from normal spawns through slopes, narrow passages, doors and scene transitions. Test blocked routes too. Fail on stalls, unintended crossings or missing state transitions. Log the input sequence and first failing step. Remove virtual devices after each test. Teleporting to a checkpoint can set up a test. It cannot prove that the player can reach it. A clean exception log is not a behavior check.

## Final Pre-Gold-Master Red-Team Checklist

Record the tested build, coverage and failures for each step. Repeat failed cases after repair.

Before sign-off, review every `// mod:` that changes UI or behavior against the original bindings and code. Remove temporary overrides. Record approval and a passing regression for each retained difference. Rerun the [shader closeout gate](shaders.md#shader-recovery-verification-gate) on the final project.

1. **Asset-mounted reachability.** Run the [zero-stub gate](reachability.md#zero-stub-gate) with `--project` and all implementation DLLs. Require zero `game_reachable_unrecovered` and `native_conditional_throw`. Review every native exemption.
2. **Spawnable Prefab Instantiation & Destroy Sweep.** Instantiate and activate every spawnable prefab in PlayMode. Let it update, then destroy it and wait for teardown. Require zero exceptions from `Awake` through `OnDestroy`.
3. **DOTween lifetimes.** Audit 100% of tween and sequence owners. Verify `.SetLink` or explicit `.Kill()` in `OnDestroy`. Destroy each owner mid-tween. Require no callbacks on destroyed targets.
4. **State reset.** Audit 100% of mutable `static` fields and retained `ScriptableObject` instances. Change each value before Return-to-Menu and Slot-Switch. Verify reset or reload from the selected slot. Require no state leaks.
5. **Execution order.** Compare `executionOrder` in 100% of `.cs.meta` files against the retail export. Match scripts by identity. Resolve every missing or changed entry.
6. **PlayMode regression.** Exercise multiple bosses, every weapon and every minigame. Test Death → Reload and Slot-2 isolation. Repeat rapid inventory changes, combat actions and map transitions. Verify progress, saves and logs after each sequence.

## Post-parity verification

Static code parity and static asset audits do not prove runtime equivalence.

**Early scene sweep.** Use the external Unity Test Framework in batch mode with PlayMode tests. Load every enabled scene and every other authored entry scene. Wait for initialization and activate normally inactive paths. Record load outcomes, exceptions and timeouts. Require the executed set to match the inventory. Run GPU checks separately on a rendering host.

**Progression graph.** Enumerate starts, unlock conditions, transitions, saves and endings from authored data. Walk from each legal start. Exercise each edge with its prerequisites. Verify that the expected next state persists after reload. Explain every unreachable node and unintended dead end.

**Zero-test-code release boundary.** Put editor-only drivers under `Assets/Editor/`. Keep PlayMode tests in test-only assemblies. Use a separate test build for player probes. Build Release from clean inputs without test defines. Inspect each shipped `Managed/` DLL with Cecil or another IL reader. For IL2CPP inspect the managed inputs before conversion too. Reject test assemblies, references, probe types, embedded test strings and test startup hooks. A passing reachability check does not perform this audit.

Run these additional checks before release:

1. **Clean-context pre-release review**: Review each critical subsystem in a fresh context from the original binary evidence and player data only. Do not assume earlier recovery notes are complete.
2. **Multi-run state and event leaks**: Start, reset and reload gameplay sessions multiple times. Check static caches, singleton state and event subscriptions (`+=` without matching `-=`) for cross-run accumulation.
3. **Localization and TMP glyph coverage**: Exercise every target locale. Confirm that every TMP font asset has valid atlas textures, non-zero `UnitsPerEM` and fallback coverage for all localized strings.
4. **Audio mixer restoration**: Trigger `AudioSettings.Reset` or device changes. Confirm that AudioMixer snapshot weights, exposed volume parameters and bus routing restore cleanly.
5. **Addressables re-entrancy**: Check synchronous `WaitForCompletion` calls inside load callbacks or nested asset loads for re-entrant deadlocks or ref-count leaks.
6. **Target-GPU visual verification and DXBC-vs-ShaderLab fidelity**: Render scenes on the target GPU backend. Compare reconstructed ShaderLab passes, blend states, stencil ops, render queues and keywords against the original compiled shader bytecode.
7. **Save round-trip diffing**: Capture a serialized save payload before deserialization, load it in the recovered build, re-save it and diff the raw payloads to catch silent field drops or defaults.
8. **OSS-first middleware and platform porting**: Prefer upstream open-source packages over custom shims when binary-compatible. For mobile or WebGL IL2CPP targets, audit `link.xml` preservation rules, AOT generic instantiations and platform plugin boundaries.
9. **Unity Audio**: After replacing a native audio engine with Unity Audio, check that `ProjectSettings/AudioManager.asset` contains `m_DisableAudio: 0`.
10. **QA/E2E probes**: Compile runtime probes only for test builds. Set their symbols with `BuildPlayerOptions.extraScriptingDefines`, never in `ProjectSettings/`. Check the release binaries. They must contain no types, strings or `RuntimeInitializeOnLoadMethod` hooks from the probes.

### Runtime mechanism and asset verification

Run these runtime checks in a built player to catch serialization, prefab and gameplay regressions that static checks and random playthroughs miss:

1. **Full prefab instantiation and activation sweep**: Iterate all authored room, prop, modal and enemy prefabs from the project's config databases. Instantiate and activate each prefab for one frame and assert zero `Awake` or `OnEnable` exceptions. This catches broken serialized references and null reveal lists.
2. **Database-driven mechanism and effect sweep**: Enumerate all authored passive events, destructible events, modals and concrete effect subclasses from the project's config databases. Execute each entry through real gameplay or UI flows rather than relying only on random playthroughs.
3. **Built-player binary serialization round-trip**: Verify Odin or custom binary `SerializedBytes` round-trips under `DataFormat.Binary` in built players, not only in Editor YAML loads. Missing attributes such as `[OdinSerialize]` can load in Editor YAML yet strip fields to `null` during player builds.
4. **Strict `Player.log` zero-exception gate**: Fail runtime suites on unhandled Unity exceptions and swallowed tween or callback warning summaries (such as positive callback-error summaries), not only on process exit codes.
5. **Targeted 4-pattern static code review**: Audit (a) lock, blocker and singleton-subscription symmetry (matching key types and cleanup in `OnExit`, `OnDisable` or `OnDestroy`), (b) `ISaveable` save/load symmetry and accidental `UnityEngine.Object` to `bool` implicit conversions on optional `bool` arguments, (c) initially-inactive (`m_IsActive: 0`) scene singletons referenced through `.Instance` lookups, and (d) `await`, `WaitUntil` and `ToUniTask` waits plus `try`/`finally` lock cleanup.
6. **Checkpoint-injected parallel coverage and live-effect GPU audit**: Jump directly into target stages, floors, modes or save states across parallel shards instead of linear playthroughs from stage 1. Inspect transient GPU shaders and materials (such as screen-shatter or fullscreen VFX) while active rather than after deactivation.
7. **Modular test and driver file discipline**: Keep authored test and end-to-end driver files modular (target 500 lines or fewer per file) by splitting partials and report validators.

#### Runtime `Player.log` gate template

Fail built-player test runs when `Player.log` contains any of the following error patterns, even if the process exits 0:

- **DOTween Safe Mode swallowed callback exceptions**:
  - Rich-text warning prefixes: `<color=#0099bc><b>DOTWEEN ► </b></color>` paired with `An error inside a tween callback`.
  - Shutdown summary counts: `- <N> errors inside callbacks` or `- <N> undetermined errors` where `N > 0`.
  - Do **not** fail the gate on benign scene-teardown summaries such as `- <N> missing target or field errors`.
- **GPU and shader compilation errors**:
  - `Hidden/InternalErrorShader`, `ErrorShader`, `Shader error in`, `Shader Unsupported:`, `shader is not supported on this GPU`.
  - Apple Metal backend failures: `Metal: (Error|Failed|Shader|Unsupported)` or `Failed to create Metal`.
