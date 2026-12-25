# cpp2cs reference

## Source provenance

Use one header on line 1. Keep `// cpp2cs: Example.dll!0x02000002 | method=lift-t0 | tool=0.30.0` for a Tier 0 lift. Use `scaffold` for declarations and `lift-t1` for offline Tier 1. Keep `// cpp2cs: shader!ExampleWind | method=lift-shader | tool=0.30.0` above shader metadata when no GUID is available. Preserve the actual tool version. Add optional fields such as `| upstream=ExampleMiddleware`. Put `// mod: <concise reason>` above intentional deviations only. A recovery correction is not a mod.

```sh
cpp2cs provenance --in work/src --in stages --out manifests/provenance.tsv --json manifests/provenance.json --fail-on-missing
```

Select only recovered roots. The scanner reads `.cs`, `.hlsl`, `.cginc`, `.shader` and `.compute`. It skips `bin`, `obj`, `.git`, `Library` and `Temp`. Read the Risk Heatmap by method and tool version. Check older outputs and review each mod. Fix missing or malformed headers from evidence. Regenerate the TSV from the headers. Never hand-edit the ledger.

**Minimize `hand-*` (Blast-Radius Burn-Down).** Filter `provenance.tsv` by method and prioritize by runtime blast radius: (1) runtime middleware core, (2) character controller and combat input, (3) save/load and audio managers. Sweep each priority tier with `cpp2cs verify` (checking `BRANCH_POLARITY_MISMATCH`, `COMPARE_DIRECTION_MISMATCH` and `ARITHMETIC_OP_MISMATCH` alongside call, field and literal parity). Trace each `hand-slice` to its native body and retry `lift`. Replace each `hand-shader` approximation with `lift-shader` output. Replace each `hand-shim` guess with a decoder driven by the original binary tables. Verify each replacement before changing its label. Add `--fail-on-hand` to enforce zero manual files. Either enabled gate returns 2 when it finds a match.

## Closed-source runtime middleware contract gate

Hand-recovered runtime engines (FSM schedulers, 2D sprite animators, audio shims and expression evaluators) carry high blast radius. Do not accept compile-only shims.

1. **Native-slice contract audit.** Slice every scheduler tick, transition dispatch, event hook and expression evaluator entry point. Verify state order, re-entrancy, null handling and locale-invariant parsing (`CultureInfo.InvariantCulture`).
2. **Fast standalone offline unit tests (`< 1s`).** Build a small host-runnable test harness outside Unity Editor that exercises state transitions, loop boundaries, animation frame events, parameter routing and expression evaluation. Run it after every edit and require sub-second green execution before Unity integration.

## Shader inspection

Run `cpp2cs inspect-shaders --in PATH [--shader NAME] [--disasm] [--out FILE]`. Filter by a case-insensitive name substring. Keep the output outside the input. Omit `--out` for stdout. Use `.json` for a `shaders` array.

- **Inputs:** Run `cpp2cs inspect-shaders --in PATH --disasm` on both class-48 Shader and class-72 ComputeShader YAML. Pass one file with any suffix or scan a directory for `.shader`, `.compute` and shader `.asset` files. Match each compute program to its kernel and variant by block number.
- **Duplicate names or GUIDs:** Compare subshader tags, pass states and non-modifiable texture bindings. Compare compiled programs and YAML keyword sets before merging. Two shaders with the same name can differ by an `INSTANCING_ON` variant.
- **DXBC:** Block offsets refer to the compressed blob. Program offsets refer to the decoded block. Check each program's buffer names, byte offsets, sizes, types, resource slots and semantic masks. When Unity 6 strips `RDEF`, `--disasm` matches `m_ParsedForm` names and offsets to each program’s SHEX or SHDR reads. Check the pass name table, subprogram blob index and common parameters if a binding is missing. Hex words preserve unsupported instructions. No DXBC does not imply an empty shader.
- **Vertex displacement and custom surfaces:** Compare `buffers[].variables[].used` (RDEF or a YAML register read) with the active code. Regenerate older reports that lack `used`. Check `inputs[].usedMask` (ISGN) for each vertex variant. A nonzero `mask` alone does not prove a read. Trace the instructions to distinguish `uv.y` from `v.color`.

For example, `m_Index: 16` in a buffer bound at slot 2 maps to `cb2[1]`. A declaration of `cb2[5]` does not prove a read. Check the actual selected lanes. For YAML textures and buffers, trace `bindings[].used` to a sample, gather or load on the matching `tN`. Without disassembly, these declarations do not establish use. Treat unsupported instructions and dynamic indices as gaps, not proof of absence.

## Lift DXBC to HLSL

**Use the compiled math first.** Run `cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json`. Then choose the scope:

- **One stage:** `cpp2cs lift-shader --dxbc shaders.json --shader ExampleCutout --stage ps --out fragment.hlsl`. Omit `--out` for stdout. Select `vs`, `ps` or `cs`. Match a GUID or name without case. An exact match wins. Narrow an ambiguous substring or add `--all`.
- **One variant:** Use `--program 2` for the third entry in that shader's original `programs` array. The stage filter does not renumber entries.
- **Compare variants:** `cpp2cs lift-shader --dxbc shaders.json --all --all-programs --out variants`. Use a directory for multiple results. Without a program option, inspect the cleanest program per stage first. This choice does not identify the active material variant.

Compare program indices, keywords when present, and pass states. Follow each packed semantic through the register swizzles. Check scalar lanes, matrix rows and texture slots against RDEF or the recovered YAML bindings. Resolve raw `cb0[42]` reads against the target pipeline. Review structured buffer strides and every `// UNLIFTED:` instruction. Supply pipeline texture macros and restore pass state, property names and GUIDs. Compile each required variant before the shader gate.

## Shader Recovery Verification Gate

After each reconstruction, check the ten default rules. Run `cpp2cs verify-shaders --project DIR [--dxbc FILE] [--check-constants] [--json FILE] [--tsv FILE] [--strict]`. **Zero Metal or Vulkan compile errors do not prove visual fidelity.**

```sh
cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json
cpp2cs verify-shaders --project repaired-project --dxbc shaders.json --json findings.json --tsv findings.tsv
```

Use the root containing `Assets/`. Keep the two optional reports outside it. Without `--dxbc`, label the run source-only. Check `matchedDxbc` against the intended scope and resolve `incompletePasses` before signing off. The checker matches unique GUIDs or exact names. Check `matchedGroups` for distinct program sets. Duplicate names can have more than one group. Trace forwarded texture arguments through includes and macros. Constant checks ignore integer opcodes and proven dead lanes. Inspection lists programs separately from passes. Review mixed variants manually. Check unresolved includes, external helpers and `UsePass` in the target project.

Read `incompletePasses` as a coverage warning, not a count of skipped passes. If the package supplies `Vert` in URP `Blit.hlsl`, check the local `Frag` results for discard, premultiplication and pixel reads. Do not infer vertex coverage from those results. For instanced VFX, follow multiline entry points, macro aliases, nested includes and both `INSTANCING_ON` and `PROCEDURAL_INSTANCING_ON` branches. Missing-resource checks need a complete, nonempty stage group across passes. Inspect empty stages, generated surface shaders and unavailable includes manually.

| Code | Action |
|---|---|
| `SHADER_CONST_MISMATCH` | Opt in with `--dxbc shaders.json --check-constants`. MEDIUM, or HIGH with `--strict`. Compare missing distinctive literals with the original `l(...)` operands. Check reachable includes on complete stages. Check arithmetic on numeric literals, including referenced constant arrays. The check folds parentheses, signs, `+`, `-`, `*` and `/`. |
| `SHADER_LINEAR_CONTRAST_MIDPOINT` | HIGH. Pixel DXBC uses ±0.21763764. In the reachable fragment, use `(rgb - 0.21763764) * _Contrast + 0.21763764`. The Linear midpoint is `0.5^2.2`. Check dark tones on the GPU. |
| `SHADER_MISSING_DISCARD` | HIGH. Restore `clip()` or `discard` for the indicated pixel variant. If the gate cannot compare any pixel variant of an opaque AlphaTest forward pass, it checks the fragment for clipping. |
| `SHADER_EXTRA_DISCARD` | HIGH. Check the extra `clip()` or `discard` under the reported keywords. Review multiple passes and unresolved guards manually. |
| `SHADER_VFX_BUFFER_MISSING` | HIGH. Restore structured and byte-address buffer reads before computing vertex positions. Check the live effect. |
| `SHADER_UNUSED_DXBC_TEXTURE` | HIGH. Trace each RDEF or YAML texture slot to a sample, gather or load. A ShaderLab property or sampler declaration is insufficient. |
| `SHADER_UNUSED_DXBC_UNIFORM` | HIGH. Trace each custom `used: true` variable into a reachable expression. Restore missing factors such as `_GlobalWindScale` and `_MinWind`. Declarations do not count. Ignore the ShaderGraph engine flag `_AlphaToMaskAvailable`. |
| `SHADER_VERTEX_INPUT_MISMATCH` | HIGH. Compare the mask source with every `vs_5_0` input signature. Check for a missing UV read before adding a vertex color stream. An unread copy into a shared varying does not count. |
| `SHADER_PREMULTIPLY_ALPHA_MISSING` | MEDIUM. For `Blend One OneMinusSrcAlpha`, compare output RGB and alpha. Check for an already premultiplied texture before adding a multiply. Unknown DXBC does not establish either convention. |
| `SHADER_MISSING_FORWARD_PLUS` | HIGH. For `m_RenderingMode: 2`, check `#pragma multi_compile _ _CLUSTER_LIGHT_LOOP`, `LIGHT_LOOP_BEGIN` and the original `_ADDITIONAL_LIGHTS` variants. Confirm the active renderer. |
| `SHADER_UNDECLARED_MATERIAL_KEYWORD` | MEDIUM. Follow `m_Shader` to the matching GUID. Compare `m_ValidKeywords` with `shader_feature*` and `multi_compile*` pragmas including local includes. Engine globals do not need per-material declarations. |

Exit **0** means no HIGH finding. Exit **2** means at least one HIGH finding or, with `--strict`, any finding. Read JSON `items` or TSV columns `code`, `severity`, `path`, `shader` and `detail`. Correct inputs on exit 1. Investigate tool or I/O failures on exit 3. Rerun after repairs and compare target GPU output.

## Non-Code Visual/Audio/Engine Parity Checklist

Run the [silent-degradation recovery playbook](SKILL.md#silent-degradation-recovery-playbook) before broad scene testing. Also check the following:

- Compare texture `WrapMode` on each axis, `sRGB` and `NormalMap` import settings. Test tiled UVs and lighting.
- Trace SpriteAtlas requests through `SpriteAtlasManager.atlasRequested`. Confirm that requested sprites load in the player.
- Change bus volume during playback. Compare sorting layer IDs and order. Test each interacting physics layer pair.
- Render localized text with TMP. Check missing glyphs and fallback fonts.

### Data-driven audio and middleware shims

Decode the binary bank or container tables. Check record counts, offsets, sizes and references. Join event IDs to tracks, clips, loop points, gain curves, routing and parameter ranges. Feed those records to one multi-track mixer. Event-name substrings are not routing rules. Report unknown records and missing IDs. Exercise every observed record type. Measure concurrent tracks, loop boundaries and gain changes while playing.

### Headless behavior and walkability

Run without graphics or a physical device. Add virtual keyboard or gamepad devices to the Unity Input System. Queue press, hold and release states through the real action maps. Advance input updates, gameplay and physics at fixed steps. Record the action values, displacement, grounded state, collisions and objective changes.

Sweep reachable routes from normal spawns through slopes, narrow passages, doors and scene transitions. Test blocked routes too. Fail on stalls, unintended crossings or missing state transitions. Log the input sequence and first failing step. Remove virtual devices after each test. Teleporting to a checkpoint can set up a test. It cannot prove that the player can reach it. A clean exception log is not a behavior check.

## Asset repair and audit

`repair-assets` and `audit-assets` work on IL2CPP recoveries, Mono games and standalone Unity projects. They do not require native IL2CPP binaries or Unity Editor.

For a read-only audit, skip step 1. Use `cpp2cs audit-assets --project DIR --report -` or `--json`. Parse stdout as one AssetReport on exit 0 or 2. Do not combine stdout with `--write-manifest`. Add `--original DIR` for texture format evidence. Add `--portability` before WebGL, Android or iOS work.

1. Run `cpp2cs repair-assets --raw raw-project --out repaired-project --code work/src --identity-map work/script-identity-map.json --original player-data [--guid-remap remaps.json] --report repairs.json`. Select a new or empty output directory. Pass `--dry-run` (omitting `--out`) to preview every repair in `--report repairs.json` without copying or modifying project files. Use source from the same recovery as the map. Omit the code options to keep existing scripts. Omit the original directory to skip Sprite padding, HDR EXR decoding, TMP atlas reconstruction, ResourceManager path restoration and MonoBehaviour field restoration.
2. Run `cpp2cs audit-assets --project repaired-project [--original player-data] [--built-data built-player-data] [--package-cache DIR] [--shim-dir Assets/Shims] [--addressables-spec spec.json] [--write-manifest manifest.json | --verify-manifest manifest.json] --report audit.json`. Keep the audit report outside the project. Pass `--package-cache DIR` to index external UPM package `.asmdef`, `.cs.meta` and `.dll.meta` files when `Library/PackageCache` is absent. On exit 2, use each item's project-relative path to locate the finding.
3. Triage the remaining items. For missing scripts, check source, DLL and installed package metadata. For dummy shaders, prioritize by material reference count. Start with the [DXBC lift](#lift-dxbc-to-hlsl) when compiled programs are available. Preserve its metadata GUID and property names. Test the result in the target renderer and repeat the audit.

### Before opening scenes in Unity Editor

- Before rebuilding SpriteAtlas packables, check `m_PackedSprites` in the retail CAB and the original `m_SpritePackerMode`. If the atlases are empty and no code handles `SpriteAtlasManager.atlasRequested`, keep the original mode. Do not combine `SpriteAtlasV2Build` with `includeInBuild=false`.
- Replace throwing lifecycle placeholders on `[ExecuteAlways]` and `[ExecuteInEditMode]` components. Check `Awake`, `OnEnable` and `Update` first. Keep temporary empty bodies in review.
- After merging or renaming middleware `.asmdef` files, rerun `cpp2cs audit-assets --project DIR`. For each `UNITY_EVENT_MISSING_ASSEMBLY`, restore the assembly or update the UnityEvent `m_TargetAssemblyTypeName` binding. Repeat until the finding clears.

### Original player data

`repair-assets --original DIR` and `audit-assets --original DIR` search recursively. Both readers accept Unity serialized files (format 22) directly or as serialized nodes in UnityFS AssetBundles. UnityFS directory and data blocks can use no compression, LZ4 or LZ4HC. Neither reader decodes LZMA.

- **Sprite padding (`SPRITE_PADDING` in repair, `SPRITE_ATLAS_PADDING_LOST` in audit):** Only `.assets` and `.bundle` files qualify, regardless of case. The reader matches each packed sprite by `m_RenderDataKey`. It skips extensionless bundles in `StreamingAssets`.
- **Player metadata:** The reader checks headers, including those of extensionless files. It skips `.resS`, `.resource`, `.dll`, `.so`, `.exe` and `.json` as containers. It reads `RuntimeInitializeOnLoads.json` separately.

For packed UI sprites, point `--original` to a scratch copy of the player data. Rename each supported extensionless UnityFS bundle to end in `.bundle`. Do not keep both names in the scan tree. The metadata reader counts both copies, so checks that require a unique texture match can fail.

For LZMA bundles, unpack the data with Unity `WebExtract`. Give the serialized `CAB-*` files an `.assets` suffix under `--original` for padding or metadata recovery.

### Repair and audit codes

| Repair code or action | Audit code |
|---|---|
| `SCRIPT_REMAP` | `UNRESOLVED_SCRIPT_GUID` (includes Timeline `.playable` files) |
| `SHADER_REFERENCE_TYPE` | Keep the original GUID on the replacement source. Check type 2 → 3 for `.shader` (4800000) and `.compute` (7200000). |
| Manual shader repair | `SHADER_PROPERTY_TYPE_MISMATCH` |
| `SPRITE_PADDING` | `SPRITE_ATLAS_PADDING_LOST` |
| `OGG_HEADER_CRC` | `AUDIO_OGG_CHANNEL_OR_CRC` |
| `AUDIO_QUALITY_META` | `AUDIO_META_QUALITY_ZERO` |
| `TMP_SDF_META` | `TMP_ATLAS_NOT_ALPHA8`, `TMP_ZERO_UNITS_PER_EM` |
| `PIXEL_ART_META` | `PIXEL_ART_LOSSY_COMPRESSION` |
| `TEXTURE_COMPRESSION_RESTORE` (opt-in) | `TEXTURE_UNCOMPRESSED_EXPANSION` |
| Manual alignment | `TEXTURE_BLOCK_MISALIGNED` |
| Player script review | `CULTURE_DEPENDENT_PARSE`, `UNITY_TEARDOWN_UNGUARDED_SINGLETON`, `UNITY_EVENT_SUBSCRIPTION_UNBALANCED`, `WEBGL_THREADING`, `WEBGL_STREAMING_ASSETS`, `TOUCH_DEVICE_NULL`, `DESKTOP_RESOLUTION`, `DESKTOP_ASSET_DIRECTORY` |
| `ALPHA_CUTOFF` | `SPRITE_MASK_CUTOFF_ONE` |
| `HDR_PROBE_EXR` | `HDR_CUBEMAP_CLIPPED_TO_UNORM` |
| `TMP_ATLAS_RESTORE` | `TMP_ATLAS_MISSING` |
| `RESOURCE_PATH_RESTORE` | `RESOURCE_PATH_MISPLACED` |
| `MONOBEHAVIOUR_FIELD_RESTORE` | `MONOBEHAVIOUR_FIELD_DROPPED` |
| `GUID_REMAP` | Match DLL scripts by `(fromGuid, fromFileId)`. A GUID-only rule also matches other file IDs. Set `toFileId` if the target ID changes. |
| Manual or agent triage | `DUMMY_SHADER_PRESENT`, `MATERIAL_SHADER_PROP_MISSING`, `TILE_EMPTY_SPRITE`, `SHADER_FIND_MISSING`, `SHADER_RUNTIME_KEYWORD_STRIPPED`, `MATERIAL_ALPHATEST_CUTOFF_ONE`, `SHADER_DOUBLE_VERTEX_COLOR`, `SHADER_SPRITE_MISSING_RENDERER_COLOR`, `SHADER_UI_MISSING_PER_RENDERER_DATA` |
| Manual or agent triage | `ANIM_EVENT_MISSING_RECEIVER`, `UNITY_EVENT_BROKEN_BINDING`, `UNITY_EVENT_MISSING_ASSEMBLY`, `CONTROLLER_BROKEN_REF`, `ADDRESSABLE_GUID_MISSING`, `QUALITY_STANDALONE_MISMATCH`, `RUNTIME_INIT_ON_LOAD_MISSING` |
| Manual or agent triage | `SPINE_PMA_ALPHA_IS_TRANSPARENCY`, `TEXTURE3D_ZERO_FLIPBOOK`, `WAV_INVALID_HEADER`, `SHIM_SCRIPT_AMBIGUOUS`, `SHIM_FIELD_UNREAD`, `CLIP_TRANSITION_EARLY_END`, `MANIFEST_FILE_MISSING`, `MANIFEST_HASH_MISMATCH`, `MANIFEST_UNEXPECTED_FILE` |
| Manual or agent triage | `UNITY_OBJECT_NEW`, `UNITY_FINALIZER_API`, `SHADER_NON_MODIFIABLE_TEXTURE_MISSING`, `LOCALIZATION_SHARED_DATA_MISSING`, `PHYSICS2D_BARE_EDGE_SEAMS`, `TMP_CJK_MISSING_GLYPHS` |

### Metadata drift

- **HIGH `LUT_INVALID_IMPORT_SETTINGS`:** Follow the ColorLookup reference to its Texture2D. Set `textureType`, `sRGBTexture`, `enableMipMap` and `textureCompression` to zero. Check default and active platform settings.
- **MEDIUM `TEXTURE_LINEAR_MARKED_SRGB`:** In Linear projects, inspect `_BumpMap`, `_NormalMap`, `_Mask`, `_AlphaMask`, `_BleedMask`, `_RoughTex`, `_MetallicGlossMap`, `_OcclusionMap`, `_Distortion_Map` and `_Noise*`. Disable sRGB for data. Check for shared color bindings before changing a texture.
- **MEDIUM `RENDERING_LAYER_MASK_ZERO`:** Find the active Light in the scene or prefab. Restore the intended rendering layer bits. Confirm that the light reaches the expected renderers.

Review clip loops, sorting layers and the collision matrix manually. A clean audit does not cover those settings.

### Triage notes

- **Compression:** Check uncompressed RGB24/RGBA32 against the original player. A large image alone is not repair evidence. Run `repair-assets --raw DIR --original PLAYER --restore-compression --dry-run --report preview.json`. Review each proposed change. Replace `--dry-run` with `--out NEW_DIR` to stage, then audit again. The tool needs a unique matching Texture2D name and dimensions. It skips point-filtered, readable, normal, sprite, known UI and font textures. Inspect the built format on each platform.
- **Block alignment:** Check both dimensions before using DXT, BC or Crunch. A non-multiple of four can force RGBA32. Do not resize a packed sheet without updating its UVs. The tool does not change pixels.
- **Rendering:** The pixel-art check requires a small image (both sides at most 512). Check the prefab or scene material binding for a UI shader finding. Shader names alone do not prove UI use.
- **Portability:** Review the reported player lines. Pass `CultureInfo.InvariantCulture` to `float`/`double`/`decimal` `Parse` and `TryParse` (`CULTURE_DEPENDENT_PARSE`) so comma-decimal locales do not crash. Guard static singleton dereferences in `OnDisable`, `OnDestroy` and `OnApplicationQuit` with a null or existence check or `?.` (`UNITY_TEARDOWN_UNGUARDED_SINGLETON`). Pair external, singleton and InputAction `+=` subscriptions in `MonoBehaviour` classes with a matching `-=` across the class and its partial files (`UNITY_EVENT_SUBSCRIPTION_UNBALANCED`). An inherited teardown can remove the handler. Call the base callback if you override it. Replace unsupported threading and synchronous StreamingAssets URL reads. Guard missing input devices. Guard every call to a private helper if the helper has no guard. Check `RemoveAllListeners()` or delegate clears on the same event in teardown. Check resolution changes and assumptions about physical asset directories. The scan processes separate player branches, not Editor or standalone branches. It cannot resolve all aliases, project defines or runtime guards.

### 2D cross-platform Box2D and localization hardening

When porting 2D Unity builds from Windows x64 to arm64 or WebGL (Wasm), audit three Box2D hazards and static TMP glyph atlases:

1. **`distance == 0` contact ties.** Box2D shape casts can return multiple zero-distance hits in different orders across CPU FMA and SIMD implementations. Break `distance == 0` ties deterministically by normal alignment or collider order instead of trusting array slot 0.
2. **`Mathf.Sign(0)` polarity.** `Mathf.Sign(0f)` returns `+1f`, not `0f`. Guard zero horizontal velocity or zero input explicitly before multiplying by `Mathf.Sign`, or a resting body drifts across platforms.
3. **Bare 2-point `EdgeCollider2D` endpoint caps (`PHYSICS2D_BARE_EDGE_SEAMS`).** A 2-point `EdgeCollider2D` with `m_UseAdjacentStartPoint: 0` and `m_UseAdjacentEndPoint: 0` exposes sharp internal caps at floor seams that can snag sliding capsules on arm64/Wasm. Prefer adjacent ghost vertices, merged chains, or a guarded ankle micro-step.
4. **5-invariant ankle micro-step pattern.** When adding a seam micro-step to a 2D character controller, enforce all five invariants: (a) trigger only while grounded with horizontal intent and a low ankle hit, (b) cap step height to a small seam threshold (never climb walls), (c) verify head clearance above the raised capsule before stepping, (d) require solid ground support under the stepped position, and (e) reject the micro-step on trigger-only or one-way non-blocking contacts.
5. **TMP CJK dynamic fallback verification (`TMP_CJK_MISSING_GLYPHS`).** When `audit-assets` reports missing non-ASCII codepoints for a locale, verify that a dynamic fallback `TMP_FontAsset` (`m_AtlasPopulationMode: 1`) has a live `m_SourceFontFile` reference in `Assets/`, is registered in the active font fallback chain (or `TMP_Settings` default fallbacks), and renders every missing sample codepoint on the target player.
- **Unity object lifetime:** Replace direct construction of MonoBehaviour or ScriptableObject subclasses with `AddComponent` or `CreateInstance`. Move engine calls from finalizers to main-thread cleanup.
- **Shared data:** Check that each Localization `m_SharedData` GUID identifies one live project asset. Restore its matching metadata.
- **Shader property types:** Match texture properties to samplers or texture macros, scalar properties to scalars, and Color or Vector to vectors. Check declarations in CG and HLSL programs and local `.hlsl` and `.cginc` includes.
- **Shader textures:** Supply original `.shader` and `.shader.meta` files under `--original`. Preserve each non-modifiable property and texture reference.
- **WAV:** For PCM and IEEE float, check complete frames and `smpl` bounds: `start < end <= dataBytes / blockAlign`.

- **`audit-assets` vs `repair-assets`:** `audit-assets` is strictly read-only and exits 2 when findings exist. `repair-assets` stages a copy and fixes supported defects (exiting 0). `repair-assets --dry-run` checks the exact repair pipeline without copying or modifying files. With `--original`, `audit-assets` also reports `TMP_ATLAS_MISSING`, `RESOURCE_PATH_MISPLACED` and `MONOBEHAVIOUR_FIELD_DROPPED`.
- **Runtime `AddComponent` animation receivers:** `audit-assets` suppresses `ANIM_EVENT_MISSING_RECEIVER` when project C# scripts attach a compatible receiver via `AddComponent` (or a generic wrapper around `AddComponent`). Remaining items indicate a missing method name or an incompatible parameter signature.
- **Missing `Library/PackageCache`:** `audit-assets` recognizes built-in script GUIDs for `com.unity.ugui` and `com.unity.textmeshpro` when the project declares those packages. For other packages, point `--package-cache` to a project's `Library/PackageCache` after Unity resolves its dependencies, or to a symlink-free package directory with `package.json`. Avoid Editor directories that contain symlinks. The audit resolves the `--package-cache` path. It rejects any symlink or other reparse point it encounters during the scan, before it filters packages by dependency. Within the project, `Packages`, `Library` and `Library/PackageCache` must not be symlinks.
- **Stale material properties:** Switching a material away from a shader such as `Standard` leaves unused entries in `m_SavedProperties`. When the active shader body is complete, `MATERIAL_SHADER_PROP_MISSING` reports only undeclared properties that the shader code or bracketed render state actually references. When body evidence is incomplete (for example, an unresolved `#include` or `UsePass`), it falls back to reporting undeclared saved properties without proving use.
- **Intentional shim field omissions:** `SHIM_FIELD_UNREAD` flags serialized YAML fields that a replacement shim script never reads. Confirm whether the omission is intentional (for example, editor-only or unsupported middleware telemetry) before adding fields back.

## Offline recovery and incremental stub filling

`lift --tier 0 --out DIR` and `lift --tier 1 --out DIR` run offline without a model. Every lifted body must compile cleanly with Roslyn and pass all enabled parity checks with zero findings on that method; any body that fails either check is automatically reverted to its throwing placeholder.

For a Unity 6 build without an exported metadata initializer, check the draft before treating a cold call as application code. On Win64, cpp2cs can identify the internal tagged-slot resolver. It keeps the guard open if it cannot prove the helper, the slots or the register widths on every continuation path. Keep any unresolved initialization call in review.

Supported Tier-0 shapes include:
- Scalar, 8-bit boolean, float/double zero, enum, string and `null` constant returns.
- Unchecked Int32 returns from a proven `lea` on register arguments or two ordered instance field reads combined by addition, subtraction, multiplication or bitwise operations. Unknown registers and ambiguous fields stay open.
- Empty void methods (`ret` or `ret 0`, excluding methods with `out` parameters).
- Straight-line constructors with direct or tail-call `base(...)` / `this(...)` chaining, shadow-space saves, field defaults and GC write-barrier stores (for a custom parameterless base, use field initializers only when one instance constructor owns the defaults). A parameterless constructor can recover Boolean, integer, float, double, enum and string defaults even if the compiler removes the `System.Object` call.
- Instance and static field getters, single/multi-field setters (including MSVC GC write barriers), negated boolean getters and single-block field comparisons (preserving signed/unsigned semantics, raw null checks via `is null`/`is not null` for overloaded equality types and NaN-safe float comparisons).
- Compiler-generated event `add_`/`remove_` CAS loops (`Delegate.Combine`/`Delegate.Remove` with a proven `lock cmpxchg` helper), emitted as field-like events when both accessors prove on the same-named backing field, or as explicit `Interlocked.CompareExchange` loops for distinct backing fields.
- Straight-line 1–3 call forwarders (ordinary methods, properties, events, conversion operators and tail calls) with proven `[null-trap]` receiver dereference guards.

Tier 1 first runs Tier 0. On Win64 it can also recover longer call chains and bounded acyclic control flow. This includes shared return blocks and MSVC jump tables with a copied or sign-extended index. The summary reports early returns (`T1a`), short-circuit and conditional returns (`T1b`), diamonds (`T1c`), lazy caches (`T1d`) and switches (`T1e`). The structured pass accepts up to six branches, 32 blocks, 160 instructions and 12 non-barrier calls. Check `needs-review.json` for unresolved helpers, unsupported effects and failed proofs. Both tiers compare the emitted CIL with the deterministic proof and require all native evidence to be accounted for.

On an existing partially recovered workspace, run `lift --tier 1 --fill-stubs --out DIR` or `lift --tier 0 --fill-stubs --out DIR` (optionally with `--assembly` and parity switches such as `--check-extra-game-calls`). `--fill-stubs` loads all `.cs` files in each target assembly's source directory (including split `partial class` files), replaces only exact `throw new NotImplementedException();` placeholders (and auto-property `{ _ = field; throw new NotImplementedException(); }` stubs) via Roslyn syntax-tree rewriting, preserves all recovered bodies, comments, `using` directives and formatting, and automatically reverts any newly filled method that causes a compile error or parity finding.

## Zero-stub gate

```sh
cpp2cs check-reachability --dll-dir Managed --project repaired-project --game-assemblies GameCore,GameUI \
  --binary GameAssembly.dll --metadata global-metadata.dat --json gate.json --tsv gate.tsv
```

**Use `--project` for release checks.** Point it at the root containing `Assets/`. Keep text scenes, prefabs, `.asset` files, `.cs.meta`, `.dll.meta` and assembly definitions. Check the source namespace and the nearest `.asmdef`. For DLL scripts, match both the GUID and the script file ID. The gate adds constructors, callbacks and virtual methods through the loaded base chain. It also follows resolved persistent UnityEvent targets. Without the project a live middleware callback can appear uncalled. Check binary assets and ambiguous targets in PlayMode.

Scan one directory of managed implementations. Repeat `--game-assemblies` or separate names with commas. The default is `Assembly-CSharp`. Supply both native files or neither. Without them, no site is exempt. A direct iterator factory can narrow interface dispatch. An unknown parameter still selects all compatible implementations. JSON v1 contains `schemaVersion`, `counts` and `items`. Each item and TSV row contains `bucket`, `method` and `path`.

| Bucket | Action |
|---|---|
| `game_reachable_unrecovered` | Exit 2. Repair the stub and recompile. The shortest witness starts at a game method or `asset:Assets/...` and can cross DLLs, delegate targets and virtual or interface calls. |
| `native_intentional` | Informational, including in strict mode. The matching native method constructs or raises the same exception. An untyped throw is insufficient. |
| `third_party_uncalled_roots` | No path from the selected game DLLs or resolved asset roots. Review the shortest path from a constructor, callback, runtime initializer or virtual root. An empty path means no known root. Add `--strict-third-party` for exit 2 on this bucket. |

The `[editor/test-framework]` stdout label never changes the gate. Check stdout for `[third-party-defensive]`. With both native files, the default scan excludes these paths from JSON and TSV. The method must be reachable, outside the game assemblies and absent from native metadata. A missing entry pointer does not prove absence. Check stripped UI and TextMeshPro enumerators against the [package rule](../../docs/architecture.md#managed-reachability). For other methods, the gate requires a direct throw and a normal return. Look for a call, object construction, field access, array length read or calculation after the last conditional branch. Two distinct literal returns also qualify. A bare guard return does not qualify. The gate follows `leave` and `leave.s` across `finally` regions. It counts work in the loop body, not the final `MoveNext()` check or cleanup. Each handler must have a path to `endfinally`. A `NotImplementedException` in a handler prevents the exemption. So do `catch`, filter and fault regions. Confirm the supported cases at runtime. Use `--strict-third-party` to report these paths as `game_reachable_unrecovered`.

The gate replaces a scene-only count. It cannot see all reflection, dynamically loaded code or serialized callbacks. Include all dependencies and test those paths at runtime. The native exemption applies only to this gate, not to `verify` publication.

## Scoped verification and slice idioms

Start with a **full-assembly convergence sweep** across every recovered game and middleware assembly. Select each original image with `--assembly NAME`. Use `--assembly-alias ExampleMiddleware=Game.Middleware --assembly-alias ExampleTools=Game.Middleware` for a merge. Supply the final DLLs in `--assemblies DIR` or add their directory as `--reference DIR` for source. Use direct original-to-final mappings, not chains. Recheck baselines when the map or policy changes. Under policy `cpp2cs.m4.21`, clear all `HIGH` findings first and then inspect the sharpened `MEDIUM CALLEE_MISSING` queue; devirtualized base/interface calls, trailing optional-parameter overloads and Unity 6 `Internal_*` struct/math wrappers are already normalized.

Field type checks ignore assembly qualifications. Use the owner and field in the expected value to inspect the declaration. Check static storage and each getter receiver before accepting an inlined access.

Compare the native and candidate `MoveNext()` type names in each finding. A changed `d__` ordinal alone is not a defect. Check the declaring type and owner signature before you assign an ambiguous overload.

For `verify --assemblies`, try the target references first. The verifier can supply a `netstandard` facade for 2.0 and 2.1. Check `compile` entries even if other assemblies have findings. Fix the proof diagnostics and rerun before you write a baseline.

For Unity value inlining, compare the exact getter. Vector2 and Vector3 support zero and one. Vector3 also supports up, right and forward. Check Quaternion and Matrix4x4 identity and Color white, black and clear. A different value is not interchangeable.

Follow `MoveNext` state dispatch instead of RVA order. A continuation can precede its setup. Preserve virtual calls, exception landing pads and writes before a trap. A speculative guard can route a null into an unrelated else arm. Compare an old float value before mutating its field if the native code does so.

During iterative recovery, repeat or combine `--type NAME` and `--type-prefix PREFIX` on `verify`. An exact metadata type name also selects its nested `+` types. Type filters are mutually exclusive with `--method` and `--write-baseline`, and disable `DIR/verified/` publication.

`slice` folds common IL2CPP v31 idioms before rendering: MSVC write-barrier field writes (`add`/`lea` + store + mark), aliased direct `BaseType::.ctor()` calls, runtime helper labels (`il2cpp_metadata_init`, `il2cpp_object_new`, `il2cpp_array_new`, `il2cpp_raise_exception`), and a `state_dispatch` header for `MoveNext()` state machines.

Read `[NaN -> taken]` and `[NaN -> fallthrough]` before you invert a branch. Preserve the order of `Mathf.Min` and `Mathf.Max` operands. Check `Mathf.Abs` and `Math.Abs` against the scalar width. Do not change a signed mask test from `!= 0` to `> 0`.

For `CALL_SMALL_INT_ARG_MISMATCH`, compare the value that reaches the call, including the receiver of `Int32.ToString`. Follow `inc`, `dec`, `add`, `sub` and `lea`. Do not infer a missing offset from loop arithmetic. For a call argument mismatch, check the base, index and displacement of each `lea`. For a call count deficit, check each site and each cleanup region. Keep repeated calls even if they have the same target. For `CALLEE_MISSING` and `EXTRA_CRITICAL_CALL`, check both levels of small same-assembly helpers. Cycles stop expansion. The optional extra call check can match a simple inlined field helper on the same receiver. Put primary declarations in `Type.cs` and partial declarations in `Type.Part.cs`. The compiler reads the primary file first.

## Model repair

Match native null handling faithfully when lifting from `slice` drafts. Treat `[null-trap]` branches as compiler-generated null dereference checks, not business logic. Do not invent speculative `!= null &&` guards inside `if (...) ... else ...` conditions that route `null` into the `else` branch, and do not add silent `?.` or default fallbacks in setters or constructors that allow partial collection mutation. Preserve what happens on null, including any writes before the return or throw.

A host agent can run `apply --method KEY --out DIR --candidate FILE` with the same inputs and policy as `verify`. Submit one block, a matching method declaration, or its matching enclosing type with only the selected method. A single C# fence is allowed. Exit 2 leaves source and assemblies unchanged. Read `needs-review.json` before another attempt. Run full `verify` after success.

For batch input, replace `--method` and `--candidate` with `--candidates FILE`. Use this JSON shape:

```json
{"schemaVersion":1,"items":[{"method":"Sample.dll!0x06000001","code":"{ return 1; }"}]}
```

A failed item does not undo accepted siblings. Check `needs-review.json` after exit 2. Verify the complete assembly set after editing.

For model repair at tier 1 or 2, omit `--fill-stubs`. Tier 1 with a provider runs Tier 0 followed by acyclic model repair. Tier 2 requires a provider. Use `--chat-client auto` to select codex, claude or pi on PATH, in that order. Select the name directly to require one CLI. Omit `--model` for its configured default. For a loopback Ollama server, use `--chat-client ollama --model ID`. Set `OLLAMA_HOST` to change the default port 11434.

Use `--tier 1` or `--tier 2` with `--chat-client openai --model ID`. Set `OPENAI_API_KEY` for remote calls. It is optional on loopback. `OPENAI_BASE_URL` defaults to `https://api.openai.com/v1`. Use HTTPS for remote services. Confirm permission to send declarations and native slices before calling a provider.

For a trusted local provider, pass `--chat-client 'ASSEMBLY_PATH#FULL_TYPE'`. Supply sibling DLLs beside the adapter. Share the host's Microsoft.Extensions.AI.Abstractions contract. Expose `public static IChatClient Create()`. Honor the model in chat options. Return a complete candidate with `ChatFinishReason.Stop`. To distinguish generation settings in the cache, expose `public static string SettingsFingerprint()`. Return a stable nonempty string without secrets. The default is `provider-default`.

Use `--attempts 2` (default) or `--attempts 3` for the total calls per body. Keep the SQLite response cache private. Set `--cache FILE` to change its location from `DIR/cache.sqlite`.

## Version 1 data contracts

Each root requires integer `schemaVersion: 1`. Use only the listed fields. Keys must be unique. `T[]` means an ordered array. `?` permits null. A hash has 64 lowercase SHA-256 hex digits. A method KEY combines the exact image name and MethodDef token, for example `Sample.dll!0x06000001`. A native site is an RVA such as `0x00001234`. Recovery report paths are relative to the workspace.

| File and record | Required fields and constraints |
|---|---|
| AssetReport (`--report FILE` or audit stdout) | `schemaVersion`, `command: string` (exact verb), `counts: AssetCount[]`, `items: AssetItem[]`. Empty arrays indicate no repairs or findings. |
| AssetCount | `code: string`, `count: integer` (number of items with this code). Sort by code. |
| AssetItem | `path: string` (project-relative with slash separators), `code: string`, `detail: string`. Sort by code, path and detail in ordinal order. |
| `script-identity-map.json` root | `schemaVersion`, `scripts: Script[]`. One entry per source-declared script type with proven script base ancestry. No generated closures. |
| Script | `assembly: string` (image name), `namespace: string` (empty for global), `typeName: string` (metadata name, nested names joined by `+`), `deterministicGuid: string` (32 lowercase hex digits), `fileId11500000: integer` (exactly 11500000). |
| `parity-config.json` root | `schemaVersion`. Optional fields `includeDebug: bool`, `checkFloatMultiplicity: bool` and `extraGameCalls: bool` default false. `stringCalls`, `criticalCalls`, `logCalls`, `debugMethods`, `vectorConsumers` and `shimAssemblies` are optional string arrays defaulting to empty. |
| `parity-baseline.json` root | `schemaVersion`, `input: Input`, `policyHash: hash`, `findings: BaselineEntry[]`. |
| Input | `binarySha256: hash`, `metadataSha256: hash`, `referencesSha256: hash`. The last hash covers role, assembly identity and content digest for all reference and dummy inputs in ordinal order. |
| BaselineEntry | `method: string` (KEY or image-scoped TypeDef token for a type finding), `code: string` (catalog ID), `fingerprint: hash`, optional `reason: string`. Each fingerprint occurs once. |
| `guid-remap.json` root | `schemaVersion: 1`, `remaps: Remap[]`. Each remap requires 32-hex `fromGuid` and `toGuid`, plus optional `fromFileId: long?` and `toFileId: long?`. Keys `(fromGuid, fromFileId)` must be unique. |
| `asset-manifest.json` root | `schemaVersion: 1`, `files: ManifestEntry[]` sorted ordinally by `path`. Each entry requires slash-separated `path`, non-negative `size`, and 64-hex lowercase `sha256`. |
| `needs-review.json` root | `schemaVersion`, `input: Input`, `policyHash: hash`, `scope: string` (`all`, `assemblies:` plus sorted comma-separated escaped image names, `types:` / `type-prefixes:` for scoped type checks, or KEY; append `;method:KEY` for a method within selected images), `checked: integer`, `passed: integer`, `items: Review[]`. Counts are distinct selected native MethodDefs, including generated and declaration-only methods. `checked` includes abstentions. |
| Review | `method: string` (scoped token as above), `reason: string` (`draft`, `unknown`, `unpaired`, `compile` or `parity`), `attempts: integer` (0–3), `draft: string?`, `diagnostics: string[]` (compiler IDs and messages), `findings: Finding[]`, `unresolved: string[]` (specific obligations). One entry per failing subject. |
| Finding | `code: string`, `severity: string` (`HIGH`, `MEDIUM` or `LOW`), `site: string?` (native RVA), `expected: string`, `actual: string`, `fingerprint: hash`, `baselined: bool`. |

Derive the script GUID from the first 16 bytes of SHA-256 over the UTF-8 strings `cpp2cs.script.v1`, assembly, namespace and typeName joined by NUL. Reject duplicate GUIDs for distinct tuples. This creates a stable exporter identity independent of temporary paths, native addresses and member tokens. The file ID is the external script object convention. Consumers own asset bindings.

Use exact signatures from `inspect` for config selectors: `Image.dll!Namespace.Type::Method(ParamType,...)->ReturnType`. Keep generic arity and by-ref markers. Use exact image names for `shimAssemblies`. A selector enables a check. It cannot supply missing evidence.

Repeat `--assembly NAME` to select exact image names on inspect, scaffold, lift, apply and verify. Use native method tokens even when a dummy DLL uses a different row order. A proven primitive leaf or abstract interface declaration counts as passed in batch and method-only checks. An open type item can still block publication even when all methods pass. Subtract `passed` from `checked` for the number of open methods. The item count also includes type items. Only complete source verification without `--method`, `--type` or `--type-prefix` can publish the selected assemblies. Missing references come from the other metadata images. Use `dummy --out DIR` to write declaration DLLs outside the workspace. Repeat `--assembly NAME` to limit dummy output. Dummy method bodies are placeholders, not recovered implementations. The `dummy` command stops if an image needs custom attribute values stored in native code (pre-v29). For recovery of that image, use a supplied `--dummy` directory.

Use `verify --write-baseline FILE` with a fresh destination outside the workspace. The command writes a baseline only after a complete whole-scope comparison. Every remaining item must be a parity finding with zero unresolved obligations. Use `verify --baseline FILE` to compare findings for the same input and policy. Compare fingerprints rather than RVAs. Known findings still block verified publication.

## Parity catalog

The tables list 80 codes. H, M and L mean HIGH, MEDIUM and LOW. Debug methods normally report LOW severity. Set `includeDebug` to keep ordinary severity. A low severity does not close a finding.

| Metadata | Severity | Report when |
|---|---|---|
| `META_ENUM_VALUE` | H | An enum member is missing or has a different underlying integer. |
| `META_FIELD_TYPE` | H | A declared field is absent or its CLR signature differs. |
| `META_SERIALIZABLE` | H | A non-enum type loses Serializable. |
| `META_SERIALIZE_FIELD` | H | A field loses SerializeField or SerializeReference. |
| `META_ODIN_SERIALIZE` | H | A field or property loses Sirenix.Serialization.OdinSerializeAttribute. |
| `META_FORMERLY_SERIALIZED` | L | A former serialized name is missing from the field's attributes. |
| `META_METHOD_OVERRIDE_MISMATCH` | H/M | A reused base slot becomes a new slot (H), or an open virtual becomes sealed/nonvirtual (M). |

| Fields and writes | Severity | Report when |
|---|---|---|
| `CTOR_MISSING_INIT` | H | A constructor omits a nonzero default or allocation on the entry receiver or its own static field. |
| `FIELD_MISSING` | H/M | A proven user field access vanishes. This includes a missing write through a resolved getter result or field load. H for multiple fields, a stub of at most 20 IL bytes, or a lifecycle/guard field. |
| `FIELD_WRITE_MISSING` | H | A non-constructor bounded native method writes a user field (direct, RMW, coalesced or write-barrier store) and candidate CIL never writes it. |
| `FIELD_RMW_SIGN_MISMATCH` | H | A bounded non-opaque method applies a unique numeric read-modify-write direction (+= vs -=) to a field on native and the strictly opposite unique direction in candidate CIL. |
| `FIELD_MULTIPLICITY_MISMATCH` | H | Repeated foreign component/object dereferences collapse to one with no explained local reuse. |
| `BOOL_FIELD_WRITE_MISMATCH` | H | A bool store flips or a required true initializer disappears. |
| `INT_FIELD_WRITE_MISMATCH` | H | A determined integer/enum field store changes after width/sign normalization. |
| `FLOAT_FIELD_WRITE_MISMATCH` | H | A determined float store differs by more than 0.001 or a required nonzero initializer disappears. |
| `INLINED_FOREIGN_FIELD_READ_MISSING` | H | A field chain used as the receiver of a getter is replaced by another receiver. |
| `FLOAT_ZERO_GUARD_MISSING` | H/M | A proven field-versus-zero float guard is absent. H when it controls an observable effect, M for other proven guards. |
| `FLOAT_THRESHOLD_COMPARE_MISSING` | H | A pre-write non-trivial float or double threshold comparison on a mutated field disappears or moves after the write. |
| `FIELD_ID_COMPARE_MISSING` | H | An expected ID from 2 through 0x0FFFFFFF is absent from all comparisons on that typed field. |

| Literals and math | Severity | Report when |
|---|---|---|
| `CONST_STRING_MISSING` | H | A functional literal is missing after classifying all proven sinks. |
| `LOG_STRING_MISSING` | L | A diagnostic-only literal, exception message or caller-path literal is missing. |
| `CONST_FLOAT_MISSING` | M | Trace the missing scalar to `ldc.r4` or a direct readonly field initializer for `Single`. Allow relative error 0.0001. Skip common scales and masks. |
| `CONST_FLOAT_MULTIPLICITY` | M | An opted-in compact math body uses a proven non-trivial literal fewer times. |
| `VECTOR_COMPONENT_MISMATCH` | H | A getter's single proven vector component differs. |
| `VECTOR_AXIS_COMPARE_MISMATCH` | H | Tracked Vector2/Vector3 axis comparisons swap components (.x/.y/.z) on the same source pair or strictly invert canonical comparison polarity on a single-comparison return or guard. |
| `DIV_OP_MISSING` | H | Native scalar division lacks matching float division, operator division or equivalent reciprocal multiply. |
| `ARITH_SIGN_MISMATCH` | H | Pure add becomes pure subtract or conversely in a compact method (up to 120 native operations and 80 IL instructions, no neg/rem). |
| `ARITHMETIC_OP_MISMATCH` | H | A uniquely matched numeric expression flips `+` vs `-` (after signed-constant normalization) or `*` vs `/` (after reciprocal normalization). |
| `ARRAY_INDEX_OFFSET_MISMATCH` | H | Recovered CIL applies a constant +/-1 offset to an argument or field before indexing an array while native indexes directly, or vice versa. |
| `EDGE_GUARD_MISSING` | H | A pre-mutation snapshot guarding a transition/event is compared after mutation or the guard disappears. |

| Calls, delegates and ABI slots | Severity | Report when |
|---|---|---|
| `CALLEE_MISSING` | H/M | A direct, spec, interface or virtual call disappears after inlining checks. Unity 6 `AwaitableAsyncMethodBuilder::Start` can supply the affinity setter and current thread getter. H for critical effects, stubs or a proven call count deficit. M for other omissions. |
| `EXTRA_CRITICAL_CALL` | H | A bounded native body with resolved callees has no counterpart to a fabricated base call, critical mutation, or opted-in same-assembly game call. |
| `OVERLOAD_PARITY` | H | An implemented overload lacks fields or calls found in another implementation. Throwing placeholders do not count. |
| `DELEGATE_MISSING` | H | A bound MethodInfo target has no matching ldftn/ldvirtftn target or proved wrapper lambda. |
| `DELEGATE_INVOKE_MISSING` | H | A bounded native body invokes a proven delegate/event field (`method_ptr`/`invoke_impl` indirect call or tail jump) and candidate CIL never invokes that delegate field directly or through a called helper. |
| `DELEGATE_ORDER_MISMATCH` | H | Delegate registrations swap straight-line order or change the key-to-target binding. |
| `GENERIC_COMP_MISMATCH` | H | A closed generic component call uses a different proven type argument. |
| `UNITY_LIFECYCLE_OVERLOAD_MISMATCH` | H | A component lookup scope, parenting overload/default, or instantiate-with-parent overload changes. |
| `BUTTON_LISTENER_MISSING` | H | Lifecycle/event hookup omits an add-accessor, listener target or associated UI field. |
| `BOOL_ARG_INVERSION` | H | A proven literal on a register-passed bool parameter flips at an aligned call. |
| `STACK_BOOL_ARG_MISMATCH` | H | A bool in Win64 physical position 4 or later differs, including omitted optional arguments, or candidate passes `UnityEngine.Object::op_Implicit` where native passes a literal bool constant. |
| `CALL_INT_ID_MISSING` | H | A proven integer/enum ID from 100 through 0x0FFFFFFF disappears from its call slot. |
| `ENUM_ARG_MISMATCH` | H | A small enum (0–99) differs at a typed, aligned call site. |
| `CALL_SMALL_INT_ARG_MISMATCH` | H | A small integer, typed dictionary key or unit offset differs at its aligned call site. |
| `CALL_STRING_ARG_MISMATCH` | H | A selected string-taking API receives a different literal in the same formal slot. |
| `CALL_FLOAT_ARG_MISMATCH` | H | A proven scalar literal in a register, stack slot or complete CFG join differs at a matched call. |
| `DROPPED_NULL_REF_ARG` | H | Candidate CIL passes ldnull for a non-string, non-array reference parameter at an aligned call where native passes a proven non-null reference or delegate. |
| `COLLECTION_ADD_LITERAL_MISMATCH` | H | Complete constant List<T>.Add or HashSet<T>.Add integer/enum literal sets differ between native (including tail-merged multi-predecessor immediates) and candidate CIL. |
| `TAIL_MERGE_CALL_ARG_MISMATCH` | H | Native tail-merged call passes multiple distinct integer/enum immediates across incoming predecessors while candidate CIL passes a complete constant set missing one or more of them. |

| Control flow, returns and extent | Severity | Report when |
|---|---|---|
| `ORDER_MISMATCH` | H | A state write moves across a clear/reset effect. |
| `AWAIT_PHASE_ORDER_MISMATCH` | H | A unique non-infrastructure call or hoisted `<>4__this` user field write moves across an async `await` or iterator `yield` phase boundary in `MoveNext()`. |
| `BOOL_RETURN_MISMATCH` | H | A bool return or activation/enabled value flips, or a constant bool stub replaces substantial branching/calls (at least 20 native operations). |
| `CONST_INT_RETURN_MISMATCH` | H | A normalized integer/enum return differs, or a constant stub replaces substantial logic at the same threshold. |
| `CONST_FLOAT_RETURN_MISMATCH` | H | A load-and-return constant float/double getter emits a different typed value. |
| `BRANCH_INT_RETURN_MISMATCH` | H | Reachable integer/enum literal returns differ in an acyclic multi-exit method. |
| `TAIL_MERGE_RETURN_MISMATCH` | H | Native integer/enum constant returns across single or tail-merged ret epilogues differ from the candidate CIL constant return set. |
| `GUARD_RETURN_CONSTANT_SWAP` | H | A single-site boolean guard call selects the same two distinct integer/enum constants on native and candidate CIL with inverted branch polarity. |
| `UNITY_OBJECT_NULL_COALESCING` | H/M | A raw Unity null check lacks matching native evidence or supplies a nullable key. Review uncertain pointer matches at MEDIUM. |
| `RETURN_VALUE_IGNORED` | H | Native code branches on a bool or integer status. CIL pops the result of the same unique call. |
| `DISCARDED_QUERY_RETURN` | H | A single-site non-void query call (`Is*`/`Has*`/`Can*`/`Get*`, or `System.Boolean`-returning `Try*`) is immediately popped in candidate CIL while native consumes `AL`/`EAX`/`RAX`. |
| `SWITCH_INT_RETURN_MISSING` | H | A proven jump-table return immediate of at least 2 is absent from CIL return values. |
| `BITMASK_SWITCH_MISMATCH` | H | A decoded bitmask case of at least 2 disappears from the equivalent CIL dispatch. |
| `SWITCH_CASE_ID_MISSING` | H | A chain of at least four compare/jump case IDs of at least 100 loses a case. |
| `SWITCH_FIELD_WRITE_MISMATCH` | H | An isolated integer switch case writes a different set of instance fields than native, catching swapped sibling fields. |
| `BOOL_SHORTCIRCUIT_INVERSION` | H | Two non-negated bool calls change between conjunction and disjunction. |
| `BOOL_GUARD_POLARITY_MISMATCH` | H | A proved constant early exit flips ahead of a computed bool tail. |
| `BRANCH_CALL_POLARITY_MISMATCH` | H | A unique predicate controls a unique observable call on the opposite truth arm. |
| `BRANCH_POLARITY_MISMATCH` | H | A unique boolean getter or field guard reaches a uniquely matched downstream landmark or short-circuit boolean outcome on the opposite polarity. |
| `COMPARE_DIRECTION_MISMATCH` | H | A uniquely matched numeric comparison flips relational direction (`<` / `<=` vs `>` / `>=`) or equality polarity (`==` vs `!=`) reaching a uniquely matched downstream landmark or boolean outcome. |
| `NULL_ELSE_FALLTHROUGH` | H | Native traps on a null dereference while candidate CIL guards with `!= null &&` and falls through into a side-effecting else arm. |
| `NUMERIC_CMP_OP_MISMATCH` | H | Relational strictness, signedness or the NaN outcome changes. A scalar minimum or maximum reverses its operands. |
| `TEST_BITAND_VS_CMP_MISMATCH` | H | A boolean bit test becomes an equality comparison. A signed mask test changes from nonzero to positive. |
| `RECURSIVE_OPERATOR_CYCLE` | H | Equality/inequality operators recurse for a null, identical or distinct reference pair. Trace call cycles with symbolic reference identities. |
| `CATCH_HANDLER_MISMATCH` | H | A decoded PE64 FH4 managed catch handler is omitted in candidate CIL, catches a mismatched exception type, or drops a proven call inside the catch handler or exclusive continuation. |
| `TRUNCATED_CALLEE_MISSING` | H | A known managed call in an owned fragment of a partial body is absent. |
| `ISIL_TRUNCATED_SIZE_GAP` | H | A partial native body occupies at least 600 owned bytes and at least 20 times the emitted IL size. Count discontiguous bytes once. |
| `TRUNCATED_STRING_MISSING` | H | A proven functional literal from fragment scanning is missing. |
| `TRUNCATED_FLOAT_MISSING` | M | A proven scalar RIP-relative literal from fragment scanning is missing. |

| Middleware replacements | Severity | Report when |
|---|---|---|
| `SHIM_METHOD_MISSING` | H | A selected replacement assembly loses an original method reached by native calls or an engine lifecycle callback. |
| `SHIM_UNITY_API_MISSING` | H | Its original observable engine side effect is absent from the replacement's resolved call closure through depth 4. |

Shim checks compare selected original image identities to managed candidates supplied for those images. Reachability starts from managed/native calls and public lifecycle signatures. It needs no scenes, project files or editor API.

## Final Pre-Gold-Master Red-Team Checklist

Record the tested build, coverage and failures for each step. Repeat failed cases after repair.

1. **Asset-mounted reachability.** Run the [zero-stub gate](#zero-stub-gate) with `--project` and all implementation DLLs. Require zero `game_reachable_unrecovered`. Review every native exemption.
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
