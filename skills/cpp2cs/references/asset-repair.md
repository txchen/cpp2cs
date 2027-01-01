# Repair exports and audit player metadata, importers or portability

## Asset repair and audit

`repair-assets` and `audit-assets` work on IL2CPP recoveries, Mono games and standalone Unity projects. They do not require native IL2CPP binaries or Unity Editor.

For a read-only audit, skip step 1. Use `cpp2cs audit-assets --project DIR --report -` or `--json`. Parse stdout as one AssetReport on exit 0 or 2. Do not combine stdout with `--write-manifest`. Add `--original DIR` for [retail migration](#retail-migration) and texture format checks. Add `--portability` before WebGL, Android or iOS work.

1. Run `cpp2cs repair-assets --raw raw-project --out repaired-project --code work/src --identity-map work/script-identity-map.json --original player-data [--guid-remap remaps.json] --report repairs.json`. Select a new or empty output directory. Pass `--dry-run` (omitting `--out`) to preview every repair in `--report repairs.json` without copying or modifying project files. Use source from the same recovery as the map. Omit the code options to keep existing scripts. Omit the original directory to skip Sprite padding, HDR EXR decoding, TMP atlas reconstruction, ResourceManager path restoration and MonoBehaviour field restoration.
2. Run `cpp2cs audit-assets --project repaired-project [--original player-data] [--built-data built-player-data] [--package-cache DIR] [--shim-dir Assets/Shims] [--addressables-spec spec.json] [--write-manifest manifest.json | --verify-manifest manifest.json] --report audit.json`. Keep the audit report outside the project. Pass `--package-cache DIR` to index external UPM package `.asmdef`, `.cs.meta` and `.dll.meta` files when `Library/PackageCache` is absent. On exit 2, use each item's project-relative path to locate the finding.
3. Triage the remaining items. For missing scripts, check source, DLL and installed package metadata. For dummy shaders, prioritize by material reference count. Start with the [DXBC lift](shaders.md#lift-dxbc-to-hlsl) when compiled programs are available. Preserve its metadata GUID and property names. Test the result in the target renderer and repeat the audit.

### Before opening scenes in Unity Editor

- Before rebuilding SpriteAtlas packables, check `m_PackedSprites` in the retail CAB and the original `m_SpritePackerMode`. If the atlases are empty and no code handles `SpriteAtlasManager.atlasRequested`, keep the original mode. Do not combine `SpriteAtlasV2Build` with `includeInBuild=false`.
- Check `Awake`, `OnEnable` and `Update` on `[ExecuteAlways]` and `[ExecuteInEditMode]` components. For IL2CPP, [inspect slices and bindings](offline-lift.md#il2cpp-recovery-pitfalls-checklist) before replacing throwing placeholders.
- For Unity 6, run the [static gates](unity-6-gates.md) on the staged project. Repeat the import and build checks after each repair.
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
| [URP 2D migration](unity-6-gates.md#urp-2d-migration) | `URP_FREEFORM_TESSELLATION_DISABLED`, `URP_LIGHT2D_FALLOFF_OFFSET_IGNORED`, `URP_POINT_LIGHT_COOKIE_MIGRATION_LOSS`, `URP_RENDERER_FEATURE_UNBOUND` |
| [Retail migration](#retail-migration) | `MONOSCRIPT_EXECUTION_ORDER_DRIFT`, `TMP_FONT_FACEINFO_DRIFT`, `QUALITY_PIPELINE_ASSET_DRIFT`, `MATERIAL_SHADER_KEYWORD_DRIFT` |
| [Metadata drift](#metadata-drift) | `SPRITE_OUTLINE_CLIPPED`, `PREFAB_UNCONSUMED_PACKAGE_FIELD`, `LUT_INVALID_IMPORT_SETTINGS`, `TEXTURE_LINEAR_MARKED_SRGB`, `RENDERING_LAYER_MASK_ZERO` |

### Retail migration

Run `cpp2cs audit-assets --project DIR --original PLAYER_DATA --require-original-coverage --report audit.json`. Use the same player build and matching package sources. Check [original coverage](#check-original-coverage) before triage.

- `MONOSCRIPT_EXECUTION_ORDER_DRIFT`: Compare the signed order in the matching source metadata. For absent metadata, check removed scripts and DLL replacements before restoring an order.
- `TMP_FONT_FACEINFO_DRIFT`: Check the named face and each changed metric. Test line breaks and baselines with the actual font size. A valid atlas does not prove correct layout.
- `QUALITY_PIPELINE_ASSET_DRIFT`: Check every enabled tier on the player platform. Follow the reported pipeline to its actual HDR setting, renderer list and default slot. Keep platform-specific tiers separate.
- `MATERIAL_SHADER_KEYWORD_DRIFT`: Check the shader and include pragmas for each enabled keyword. Compare texture slots with the original material. The keyword check also runs without `--original`.

Review unsupported layouts and ambiguous matches separately. The stripped layout checks target Unity 2020.3, TMP 1.1.0 and URP asset version 6. Check binary pipelines, binary renderers and shader variants with missing includes manually. Rerun the audit after repairs.

### Metadata drift

- **HIGH `SPRITE_OUTLINE_CLIPPED`:** A tight `.png.meta` outline misses a pixel center with alpha above 8/255. Check the union of all polygons inside the sprite rect. A bounding box can touch all four edges and still miss pixels. Use the reported bottom-left PNG coordinates. Restore the outline or use a full rect where appropriate. Keep IDs, pivot and physics shapes intact.
- **HIGH `PREFAB_UNCONSUMED_PACKAGE_FIELD`:** A prefab or scene sets a field that the installed package MonoBehaviour cannot deserialize. Compare the original component with the package source before resaving in Unity. Restore the behavior or migrate the binding. Do not just delete the key. The check needs a unique script GUID and a resolved source hierarchy in `Packages`, `Library/PackageCache` or `--package-cache DIR`. A built-in GUID or DLL alone does not provide field coverage.
- **HIGH `LUT_INVALID_IMPORT_SETTINGS`:** Follow the ColorLookup reference to its Texture2D. Set `textureType`, `sRGBTexture`, `enableMipMap` and `textureCompression` to zero. Check default and active platform settings.
- **MEDIUM `TEXTURE_LINEAR_MARKED_SRGB`:** In Linear projects, inspect `_BumpMap`, `_NormalMap`, `_Mask`, `_AlphaMask`, `_BleedMask`, `_RoughTex`, `_MetallicGlossMap`, `_OcclusionMap`, `_Distortion_Map` and `_Noise*`. Disable sRGB for data. Check for shared color bindings before changing a texture.
- **MEDIUM `RENDERING_LAYER_MASK_ZERO`:** Find the active Light in the scene or prefab. Restore the intended rendering layer bits. Confirm that the light reaches the expected renderers.

Review clip loops, sorting layers and the collision matrix manually. A clean audit does not cover those settings.

### Triage notes

- **Compression:** Check uncompressed RGB24/RGBA32 against the original player. A large image alone is not repair evidence. Run `repair-assets --raw DIR --original PLAYER --restore-compression --dry-run --report preview.json`. Review each proposed change. Replace `--dry-run` with `--out NEW_DIR` to stage, then audit again. The tool needs a unique matching Texture2D name and dimensions. It skips point-filtered, readable, normal, sprite, known UI and font textures. Inspect the built format on each platform.
- **Block alignment:** Check both dimensions before using DXT, BC or Crunch. A non-multiple of four can force RGBA32. Do not resize a packed sheet without updating its UVs. The tool does not change pixels.
- **Rendering:** The pixel-art check requires a small image (both sides at most 512). Check the prefab or scene material binding for a UI shader finding. Shader names alone do not prove UI use.
- **Portability:** Review the reported player lines. Pass `CultureInfo.InvariantCulture` to `float`/`double`/`decimal` `Parse` and `TryParse` (`CULTURE_DEPENDENT_PARSE`) so comma-decimal locales do not crash. Review `UNITY_TEARDOWN_UNGUARDED_SINGLETON` with the [quit checklist](unity-6-gates.md#quit-lifecycle). Pair external, singleton and InputAction `+=` subscriptions in `MonoBehaviour` classes with a matching `-=` across the class and its partial files (`UNITY_EVENT_SUBSCRIPTION_UNBALANCED`). An inherited teardown can remove the handler. Call the base callback if you override it. Replace unsupported threading and synchronous StreamingAssets URL reads. Guard missing input devices. Guard every call to a private helper if the helper has no guard. Check `RemoveAllListeners()` or delegate clears on the same event in teardown. Check resolution changes and assumptions about physical asset directories. The scan processes separate player branches, not Editor or standalone branches. It cannot resolve all aliases, project defines or runtime guards.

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

- **Runtime `AddComponent` animation receivers:** `audit-assets` suppresses `ANIM_EVENT_MISSING_RECEIVER` when project C# scripts attach a compatible receiver via `AddComponent` (or a generic wrapper around `AddComponent`). Remaining items indicate a missing method name or an incompatible parameter signature.
- **Missing `Library/PackageCache`:** `audit-assets` recognizes built-in script GUIDs for `com.unity.ugui` and `com.unity.textmeshpro` when the project declares those packages. For other packages, point `--package-cache` to a project's `Library/PackageCache` after Unity resolves its dependencies, or to a symlink-free package directory with `package.json`. Avoid Editor directories that contain symlinks. The audit resolves the `--package-cache` path. It rejects any symlink or other reparse point it encounters during the scan, before it filters packages by dependency. Within the project, `Packages`, `Library` and `Library/PackageCache` must not be symlinks.
- **Stale material properties:** Switching a material away from a shader such as `Standard` leaves unused entries in `m_SavedProperties`. When the active shader body is complete, `MATERIAL_SHADER_PROP_MISSING` reports only undeclared properties that the shader code or bracketed render state actually references. When body evidence is incomplete (for example, an unresolved `#include` or `UsePass`), it falls back to reporting undeclared saved properties without proving use.
- **Intentional shim field omissions:** `SHIM_FIELD_UNREAD` flags serialized YAML fields that a replacement shim script never reads. Confirm whether the omission is intentional (for example, editor-only or unsupported middleware telemetry) before adding fields back.

## Check original coverage

For an audit with `--original`, inspect `originalCoverage`. The audit reads bundle nodes in bounded slices. It counts skipped top-level fields without retaining a diagnostic per field. Review unsupported and failed containers, truncated MonoBehaviour fields and skipped ambiguous matches. Add `--require-original-coverage` to require a decoded container and no fatal container error. A decoded container does not prove every object was read.
