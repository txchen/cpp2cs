---
name: cpp2cs
description: Recover C# and managed assemblies from Unity IL2CPP, inspect native slices, lift offline or with model repair, verify CIL parity, track source provenance and manual recovery risk, or trace cross-assembly NotImplementedException paths with check-reachability. Repair AssetRipper exports, audit Unity metadata drift, silent degradation and portability, restore texture compression, inspect serialized shaders, lift DXBC to named HLSL with lift-shader, or verify reconstructed HLSL and material keyword coverage with verify-shaders for Mono, IL2CPP and standalone projects.
---

Run `cpp2cs --version`. Check for `0.30.0` and exit 0. Work outside the checkout. Keep the original inputs unchanged.

## Choose the starting point

- **Compiled DLLs, zero-stub gate:** Go to [Check reachability](#check-reachability). Use the Unity project for release checks.
- **Existing source or assemblies:** Preserve the candidate. Start at [Verify early](#verify-early). Skip scaffold and lift.
- **IL2CPP recovery:** Follow [Recover code](#recover-code). Stop at the requested artifact. For a complete project, also generate dummy DLLs and follow [Assets and shaders](#assets-and-shaders).
- **Mono, standalone project or assets only:** Use [Assets and shaders](#assets-and-shaders) without native inputs.

## Recover code

For native commands, pass `--binary GameAssembly.dll --metadata global-metadata.dat` from the same build. Repeat `--assembly NAME` with exact image names from `inspect`. Keep the selection fixed in a workspace. Use `--reference DIR` for compiler references and `--dummy DIR` for original declarations. Supply dummy evidence for pre-v29 custom attributes.

1. **Inspect.** Run `cpp2cs inspect` with the pair. Check for `PE32+ AMD64` or `ELF64 AMD64 SysV`, metadata 27–31, 39 or 108, unique registration and the requested images. Copy exact method keys. For a dependency inventory, repeat `--coupling PREFIX`. Use `--project DIR` for a scene frontier, not a release gate.
2. **Prepare.** For project export, run `dummy --out declarations` and use those DLLs with AssetRipper outside the checkout. Run `scaffold --out work --script-identity-map`. Check `work/src` and `script-identity-map.json`. Use separate workspaces for different builds.
3. **Recover middleware first.** Trace runtime decoders, data loaders and shims. Apply the [silent-degradation recovery playbook](#silent-degradation-recovery-playbook) and the [Closed-source Runtime Middleware Contract Gate](REFERENCE.md#closed-source-runtime-middleware-contract-gate) before bulk gameplay batches. A compiling shim with an empty body is not evidence of behavior.
4. **Lift offline.** Run `lift --tier 1 --out work` without chat options. Use `--tier 0` for the smaller pass. On edited source, use `--fill-stubs` to replace only exact placeholders. Check lifted and reverted counts and `needs-review.json`. See [offline limits](REFERENCE.md#offline-recovery-and-incremental-stub-filling).
5. **Inspect open bodies.** Run `slice --method KEY`. Repeat `--method`, or use `--methods-file FILE` with optional `--out DIR`. Check unknowns, generated children, virtual slots, exception paths and runtime helpers against [slice idioms](REFERENCE.md#scoped-verification-and-slice-idioms). Submit a block or matching declaration with `apply --method KEY --out work --candidate FILE`. Use `--candidates FILE` for batches. For authorized model repair, see [chat clients and tier selection](REFERENCE.md#model-repair).

## Minimize `hand-*`

Keep a single line 1 header: `// cpp2cs: <origin> | method=<method> | tool=<version>`. Put `// mod: <concise reason>` only above intentional post-recovery behavior changes. Run `cpp2cs provenance --in work/src --in stages --out manifests/provenance.tsv --fail-on-missing` after each batch. Regenerate this ledger from source. Use the [Risk Heatmap](REFERENCE.md#source-provenance) to burn down `hand-*` files by runtime blast radius: middleware core, then character controller and combat input, then save/load and audio managers. Sweep each batch with `cpp2cs verify` (including `BRANCH_POLARITY_MISMATCH`, `COMPARE_DIRECTION_MISMATCH` and `ARITHMETIC_OP_MISMATCH`). Replace approximations with `lift`, `lift-shader` or binary-table shims. Run `--fail-on-hand` to confirm zero manual files.

## Verify early

Run a **full-assembly convergence sweep** with `verify --out work` across all recovered assemblies (including middleware) after tool upgrades, middleware recovery and each major milestone. Use `work/src` or add `--assemblies DLL_DIR` for compiled candidates. Repeat `--assembly-alias ExampleMiddleware=Game.Middleware` for renamed or merged dependencies. Review findings under policy `cpp2cs.m4.21`; do not carry over an older baseline. After closing `HIGH` items, triage the sharpened `MEDIUM CALLEE_MISSING` queue (devirtualized base/interface calls, trailing optional-parameter overloads and Unity 6 `Internal_*` math/struct wrappers are already reconciled).

Use `--type NAME` or `--type-prefix PREFIX` for fast iterations. Add `--check-extra-game-calls` to investigate fabricated calls. Report the exact scope, passed count and open items. Only a clean, whole-selection source run publishes `work/verified`. For baselines and report fields see [data contracts](REFERENCE.md#version-1-data-contracts).

**Silent-bug checklist** — compare each suspect body to its native slice:

- `UNITY_OBJECT_NULL_COALESCING`: compare each `??`, `??=` and `?.` with the native test on the same receiver. Check nullable keys even when native code also uses a raw pointer. Use Unity equality or its bool conversion where native code tests object lifetime. Preserve a native null trap rather than adding a fallback.
- `CTOR_MISSING_INIT`: check `.ctor` and `.cctor`, including non-serialized collections, arrays and nonzero defaults. Check the owning instance, not a new child.
- `RETURN_VALUE_IGNORED`: follow both arms of each bool or integer status check. Restore the branch, not just the call.
- Inspect the paired `MoveNext()` types for async and iterator methods. Review unpaired overloads manually. For `CONST_FLOAT_MISSING`, compare the native scalar load with the candidate literal or readonly initializer.
- `FIELD_MISSING`: check the parameter and backing field for inlined getter chains. Follow non-`this` writes through field loads and getters. A read is not a write. Check the receiver and setter.
- `BRANCH_POLARITY_MISMATCH`: compare boolean getter and field guards (`!flag && cond` vs `flag || cond`, `if (flag)` vs `if (!flag)`) against their native short-circuit outcome and guarded landmark.
- `COMPARE_DIRECTION_MISMATCH`: check relational (`<`/`<=` vs `>`/`>=`) and equality (`==` vs `!=`) numeric comparisons on matched constants or fields against their guarded landmark or boolean outcome.
- `ARITHMETIC_OP_MISMATCH`: check uniquely matched numeric expressions for flipped `+` vs `-` (after signed-constant normalization) or `*` vs `/` (after reciprocal normalization).
- For `Cull Front`, compare triangle winding, axis signs and negative scales. Render both sides on the target GPU.

## Check reachability

Run `cpp2cs check-reachability --dll-dir Managed --project repaired-project --game-assemblies GameCore --json gate.json --tsv gate.tsv`. Include compiled game and middleware implementations, not declaration DLLs. Supply the original native pair for automatic `[native-intentional]` classification.

**Require `--project` to catch asset-mounted middleware.** Without it, label the result DLL-only. A prefab can invoke `Awake` or `OnDestroy` with no C# caller. Follow `asset:Assets/...` to the exact scene, prefab or serialized asset. Check inherited callbacks and persistent listeners.

Require zero `game_reachable_unrecovered`. The `[editor/test-framework]` label does not change the gate. Follow each shortest game path to the first broken body. Review `native_intentional` separately. With both native files, check `[third-party-defensive]` paths on stdout for JIT-only code and stripped package enumerators. For `foreach` and `using`, check the work on the return path, not the `finally` cleanup. Inspect `third_party_uncalled_roots` for engine, reflection and asset entry points. Use `--strict-third-party` to block on both defensive throws and uncalled stubs. See [gate scope and reports](REFERENCE.md#zero-stub-gate). A scene-only ledger cannot replace this gate.

## Silent-Degradation Recovery Playbook

1. **Shader fidelity.** Run the [shader gate](#shader-recovery-verification-gate) even after a clean Metal or Vulkan build. Check Unity 6 YAML reads when RDEF is stripped, ISGN vertex color, pixel discard and `.mat` keyword coverage.
2. **Middleware decoders.** Inventory every serialized discriminant and enum value present in FSM, dialogue and save data. Map each value to its recovered decoder `switch` case. Exercise the branch. Require 100% coverage of observed values and zero silent defaults.
3. **Data-driven audio shims.** [Decode bank tables](REFERENCE.md#data-driven-audio-and-middleware-shims) into a generic multi-track mixer. Do not infer behavior from event names. Verify event loops beyond the sample boundary, Timeline audio playback, explicit non-spatial 2D routing and dedicated `AudioListener` ownership. Change parameters during playback. Confirm attenuation and filtering respond.
4. **AssetRipper metadata drift.** Run `audit-assets`. Check Linear LUT, normal and mask importers for `sRGBTexture: 0`. Compare AnimationClip `m_LoopTime`, Light `m_RenderingLayerMask`, TagManager SortingLayers and the Physics2DSettings CollisionMatrix with the original settings. [Triage the three automated checks](REFERENCE.md#metadata-drift).

## Assets and shaders

Start with the [Non-Code Visual/Audio/Engine Parity Checklist](REFERENCE.md#non-code-visualaudioengine-parity-checklist). After reconstructing shaders, run the [required shader gate](#shader-recovery-verification-gate).

- **Lift shaders first:** Run `cpp2cs inspect-shaders --in PATH --disasm --out shaders.json`, then `cpp2cs lift-shader --dxbc shaders.json --shader ExampleWind --all-programs --out variants`. Use the named HLSL instead of approximating the math. Resolve each raw binding and `UNLIFTED` line. See [program selection and integration](REFERENCE.md#lift-dxbc-to-hlsl).
- **Vertex displacement and custom surfaces:** Trace `used` uniforms from RDEF or YAML plus disassembly, especially `_Global*` weather and time inputs. Check ISGN `usedMask` before choosing `uv.y` or `v.color` as a mask.
- **Repair exports:** Follow [asset repair and audit](REFERENCE.md#asset-repair-and-audit). Preview changes with `--dry-run`. If one DLL GUID covers several scripts, remap exact `(fromGuid, fromFileId)` pairs with `--guid-remap`. Never remap that DLL by GUID alone.
- **Audit:** Follow [before opening scenes](REFERENCE.md#before-opening-scenes-in-unity-editor). Run `audit-assets --project DIR --report -`. Add `--portability` before WebGL, mobile or multi-locale ports (checks `CULTURE_DEPENDENT_PARSE`, `UNITY_TEARDOWN_UNGUARDED_SINGLETON`, `UNITY_EVENT_SUBSCRIPTION_UNBALANCED`, `PHYSICS2D_BARE_EDGE_SEAMS` and `TMP_CJK_MISSING_GLYPHS`). Review [2D Cross-Platform Box2D & Localization Hardening](REFERENCE.md#2d-cross-platform-box2d-and-localization-hardening). Preview `repair-assets --raw DIR --original PLAYER --restore-compression --dry-run --report preview.json` before staging.

## Shader Recovery Verification Gate

**Required after shader recovery.** Zero Metal or Vulkan compile errors do not prove visual fidelity. Run `cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json`, then `cpp2cs verify-shaders --project repaired-project --dxbc shaders.json`. Add `--json FILE` or `--tsv FILE` outside the project. Without `--dxbc`, report source-only coverage.

Compare `matchedDxbc` with the expected source count. Review each distinct program group in `matchedGroups`. Review stage coverage. An incomplete URP `Blit.hlsl` vertex entry does not suppress checks on a complete local fragment. For instanced VFX, inspect nested includes, instancing guards and vertex or geometry buffer reads.

For hand-translated HLSL, add `--check-constants` with `--dxbc`. Trace each `SHADER_CONST_MISMATCH` to the original operand. It is MEDIUM, or HIGH with `--strict`.

Check all ten default rules. Require zero HIGH findings: `SHADER_LINEAR_CONTRAST_MIDPOINT` (Linear contrast uses 0.21763764, not 0.5), `SHADER_MISSING_DISCARD`, `SHADER_EXTRA_DISCARD`, `SHADER_VFX_BUFFER_MISSING`, `SHADER_UNUSED_DXBC_TEXTURE`, `SHADER_UNUSED_DXBC_UNIFORM`, `SHADER_VERTEX_INPUT_MISMATCH`, `SHADER_MISSING_FORWARD_PLUS`. Review MEDIUM findings: `SHADER_PREMULTIPLY_ALPHA_MISSING`, `SHADER_UNDECLARED_MATERIAL_KEYWORD`. Exit 2 blocks on HIGH or, with `--strict`, any finding. Otherwise the check exits 0. [Triage each code](REFERENCE.md#shader-recovery-verification-gate), check DXBC matches and incomplete passes, then compare output on the target GPU.

## Runtime and release

Pair static parity with [headless walkability sweeps](REFERENCE.md#headless-behavior-and-walkability) in every scene. Drive virtual `InputSystem` devices through real bindings. Require movement and objective changes, not just teleport success or zero exceptions. Audit the progression graph for blocked transitions and unreachable objectives. Repeat after major repairs. Keep editor drivers in `Assets/Editor/`. Before shipping, complete the [Final Pre-Gold-Master Red-Team Checklist](REFERENCE.md#final-pre-gold-master-red-team-checklist). Inspect Release `Managed/` with an IL reader or Cecil and require zero test code. Follow [runtime checks and packaging boundary](REFERENCE.md#post-parity-verification).

Handle each exit: **0** contract met; **1** fix inputs or setup; **2** keep the files and triage findings; **3** stop and report the tool, I/O or provider failure.
