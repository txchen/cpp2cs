# cpp2cs

**Unity assets and shaders:** For Mono, standalone Unity projects or asset-only work, use [`inspect-shaders`](#inspect-serialized-shaders), [`lift-shader`](#lift-dxbc-to-hlsl), [`verify-shaders`](#shader-recovery-verification-gate), [`repair-assets` or `audit-assets`](skills/cpp2cs/references/asset-repair.md#asset-repair-and-audit). No IL2CPP inputs are required. Skip `inspect`, `dummy`, `scaffold`, `lift`, `slice`, `apply` and `verify`.

**IL2CPP code recovery:** cpp2cs reads a Windows x86-64 PE or Linux x86-64 ELF image and its matching `global-metadata.dat`. It recovers C# source and managed assemblies without executing the image. **Verified** means the selected scope compiled against its references, every required body was accounted for, and the enabled parity checks and native evidence requirements passed.

[![Release](https://img.shields.io/github/v/release/txchen/cpp2cs)](https://github.com/txchen/cpp2cs/releases)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com/download)
[![Hosts: macOS and Linux](https://img.shields.io/badge/hosts-macOS%20%7C%20Linux-blue)](#install)
[![License: MITNC-1.0](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](LICENSE)
[![declauded](https://raw.githubusercontent.com/delip/declauded/main/declauded.svg)](https://github.com/delip/declauded)

## Highlights

- Read Windows PE64 and Linux ELF64 SysV images with IL2CPP metadata (v27–v31, v39 and v108), native EH landing pads (including PE64 MSVC FH4 try/catch metadata) and P/Invoke evidence directly. Emit declaration DLLs with `dummy` without Cpp2IL or Unity Editor.
- [Compare native and managed results](#compare-method-behavior) with optional Unicorn 2 emulation. Use only trusted candidates. The managed code runs in-process.
- Compare CIL against native evidence with 90 reporting codes (including `CALL_ORIGIN_SWAP`, `BRANCH_POLARITY_MISMATCH`, `COMPARE_DIRECTION_MISMATCH` and `ARITHMETIC_OP_MISMATCH` for reversed origins, inverted boolean guards, flipped numeric comparisons and `+`/`-` or `*`/`/` operator flips). Scope iterative checks with `verify --type` or `--type-prefix`. Query scene-rooted stub frontiers (`inspect --project`) and SDK coupling closures (`inspect --coupling`).
- Run `lift --tier 1` offline to recover Tier-0 bodies and small Win64 branches and switches. Add `--fill-stubs` to change only exact placeholders. Each new body must compile, match its CIL proof and pass the parity and evidence checks.
- Reuse a logged-in `codex`, `claude` or `pi` CLI, select one with `auto`, or use local `ollama`. No additional API key is needed. Submit your own edits with `apply`.
- Stage and repair an AssetRipper export with `repair-assets` (including BC6H/HDR OpenEXR decoding, TMP atlas PNG reconstruction, ResourceManager path restoration, MonoBehaviour field restoration and `--guid-remap`). Audit scripts, shaders, sprites, audio, shims and snapshot manifests with `audit-assets`.

## Install

### Standalone binary

Prebuilt binaries and CI target **macOS Arm64 (`osx-arm64`)** and **Linux x64 (`linux-x64`)**. Both analyze Windows AMD64 PE and Linux AMD64 ELF images. The standalone binary needs no .NET SDK.

Download your `.tar.gz` and `SHA256SUMS.txt` from the same [release](https://github.com/txchen/cpp2cs/releases). Check the archive before extraction:

```sh
# Set rid=linux-x64 on Linux.
rid=osx-arm64
archive="cpp2cs-v0.47.0-$rid.tar.gz"
awk -v file="$archive" '$2 == file' SHA256SUMS.txt | shasum -a 256 -c - && tar -xzf "$archive"
```

On Linux, use `sha256sum -c -` in place of `shasum -a 256 -c -`. Install `Cpp2Cs` on your `PATH` as `cpp2cs`. Run `cpp2cs --version` and check for `0.47.0`.

### .NET 11 global tool

Download the release `.nupkg` into `packages/` and check its SHA-256 against the release manifest. With the .NET 11 SDK, run:

```sh
dotnet tool install --global Cpp2Cs --version 0.47.0 --source ./packages
```

### Agent skill

```sh
npx skills add txchen/cpp2cs
```

Install the CLI separately. The skill guides recovery and report triage.

### Build from source

On other platforms you can try a source build with the .NET 11 SDK. These hosts are outside the CI matrix.

```sh
dotnet build Cpp2Cs.slnx -c Release
dotnet test Cpp2Cs.slnx -c Release --no-build
dotnet run --project src/Cpp2Cs -c Release --no-build -- --help
```

## End-to-end workflow

Work outside the checkout. Put `GameAssembly.dll` and `global-metadata.dat` in the current directory. Use the exact target image name from `inspect` in place of `Assembly-CSharp.dll`. cpp2cs accepts [recognized layouts](docs/architecture.md#file-layout) with metadata headers 27–31, 39 (Unity 6.3) and 108 (Unity 6.6). Use the binary and metadata from the same build. For v108, `inspect` checks the compact index widths against both native registrations.

**1. Generate dummy DLLs for AssetRipper.**

```sh
cpp2cs inspect --binary GameAssembly.dll --metadata global-metadata.dat
cpp2cs dummy --binary GameAssembly.dll --metadata global-metadata.dat --out declarations
```

Use the declaration DLLs with AssetRipper and export to `raw-project/`. Keep its `.meta` files. Dummy DLLs contain declarations, not recovered behavior. For v27 and v27.1, `dummy`, `scaffold` and `lift` can use the native pair alone. These layouts do not encode custom attribute values. The dummy omits them. Supply matching external declarations with `--dummy` to verify those attributes. Do not mix core libraries from different builds.

**2. Scaffold and lift C# source.**

```sh
cpp2cs scaffold --binary GameAssembly.dll --metadata global-metadata.dat --assembly Assembly-CSharp.dll --dummy declarations --out work --script-identity-map
cpp2cs lift --binary GameAssembly.dll --metadata global-metadata.dat --assembly Assembly-CSharp.dll --dummy declarations --out work --tier 1
```

Read `work/needs-review.json` on exit 2. Use `slice` to inspect an open method and `apply` to check an edit. On a partially recovered workspace (including split `partial class` files), run `lift --tier 1 --fill-stubs` to replace only exact `NotImplementedException` placeholders without touching recovered methods. Tier 0 also checks scaled integer arguments and two-field integer expressions. It recovers constant field defaults in straight-line parameterless constructors, even when the compiler removes the `System.Object` call. A compiling stub is not a recovered body.

**3. Repair and stage the Unity project.**

```sh
cpp2cs repair-assets --raw raw-project --out repaired-project --code work/src \
  --identity-map work/script-identity-map.json --original player-data --report repairs.json
```

Use a new or empty output directory separate from all inputs. To keep existing scripts, omit `--code` and `--identity-map`. If several scripts share one DLL GUID, use `--guid-remap` with an exact `(fromGuid, fromFileId)` pair per script. Never remap that DLL by GUID alone.

Script remapping includes Timeline `.playable` files. If you replace a serialized shader with `.shader` or `.compute` source, keep its GUID. Use `--dry-run --report preview.json` instead of `--out` to preview reference changes from type 2 to type 3.

Omit `--original` if you lack the original player data. For `SPRITE_PADDING`, the recursive scan selects only `.assets` and `.bundle` files. It reads Unity serialized files (format 22) directly or inside UnityFS bundles. The player metadata reader also checks extensionless files by header.

Both readers support uncompressed, LZ4 and LZ4HC UnityFS data, not LZMA. For packed UI sprites, [use a scratch copy of the player data](skills/cpp2cs/references/asset-repair.md#original-player-data) as `--original`. Rename supported extensionless `StreamingAssets` bundles to end in `.bundle`. Keep only one copy of each bundle in the scan tree. Duplicate entries can prevent a unique texture match.

For LZMA bundles, use Unity `WebExtract` first. Give the serialized `CAB-*` files an `.assets` suffix under `--original` to recover padding or metadata.

To check texture compression before staging, run:

```sh
cpp2cs audit-assets --project raw-project --original player-data --report -
cpp2cs repair-assets --raw raw-project --original player-data --restore-compression --dry-run --report preview.json
```

Check for RGB24/RGBA32 expansion and DXT, BC or Crunch fallback on dimensions not divisible by four. Review the preview before adding `--restore-compression` to step 3. Only matching serialized texture evidence can enable compression. The tool does not resize images.

**4. Audit the assets and verify code parity.**

```sh
cpp2cs audit-assets --project repaired-project --original player-data --report -
cpp2cs verify --binary GameAssembly.dll --metadata global-metadata.dat --assembly Assembly-CSharp.dll --dummy declarations --out work
```

Use `--report -` or `--json` for one JSON report on stdout without file writes. Exit 2 means findings. Use `--report audit.json` to save it instead. Before porting to WebGL, Android, iOS or non-English locales, add `--portability` to check player scripts for culture-dependent floating-point parsing (`CULTURE_DEPENDENT_PARSE`), unguarded singleton teardown dereferences (`UNITY_TEARDOWN_UNGUARDED_SINGLETON`), unbalanced `MonoBehaviour` event subscriptions (`UNITY_EVENT_SUBSCRIPTION_UNBALANCED`), threading, file access, device and display assumptions.

Check each result separately. Omit `--original` here too if unavailable. During iterative recovery, add repeatable `--type NAME` or `--type-prefix PREFIX` on `verify` to check only selected types and their nested children without publishing `verified/`. Add `--check-extra-game-calls` (or `"extraGameCalls": true` in parity config) to flag fabricated non-getter same-assembly calls with bounded two-level inline checks. For `DUMMY_SHADER_PRESENT`, lift the original DXBC with `lift-shader` when available, preserve its GUID and repeat the audit. Only a clean, whole-scope source verification publishes matching source and DLLs in `work/verified/`.

Check these import and lighting findings before testing scenes:

| Audit code | What to check |
|---|---|
| `URP_FREEFORM_TESSELLATION_DISABLED` | HIGH: Check 2D Common and the runtime assembly's `USING_2DCOMMON` definition. Freeform lights need a filled interior. |
| `URP_LIGHT2D_FALLOFF_OFFSET_IGNORED` | HIGH: Restore the nonzero horizontal or vertical offset in the mesh or light shader. |
| `URP_POINT_LIGHT_COOKIE_MIGRATION_LOSS` | HIGH: Preserve the Point light's sprite when the package upgrades legacy data. |
| `URP_RENDERER_FEATURE_UNBOUND` | HIGH: Restore the renderer feature or its script. MEDIUM: Resolve shader or material GUIDs on active features. |
| `MONOSCRIPT_EXECUTION_ORDER_DRIFT` | HIGH: Restore each changed script order. Check missing nonzero orders separately. |
| `TMP_FONT_FACEINFO_DRIFT` | HIGH or MEDIUM: Compare the runtime face metrics, not the atlas dimensions. |
| `QUALITY_PIPELINE_ASSET_DRIFT` | HIGH: Check the platform tier, HDR flag, default renderer and renderer slots. |
| `MATERIAL_SHADER_KEYWORD_DRIFT` | MEDIUM: Restore missing shader variants or changed material texture bindings. |
| `LUT_INVALID_IMPORT_SETTINGS` | HIGH: A URP ColorLookup texture needs `sRGBTexture`, `enableMipMap`, `textureCompression` and `textureType` set to zero. |
| `TEXTURE_LINEAR_MARKED_SRGB` | MEDIUM: In a Linear project, disable sRGB for data textures bound to normal, mask, noise and other non-color slots. Check shared color uses first. |
| `RENDERING_LAYER_MASK_ZERO` | MEDIUM: An active scene or prefab Light has an explicit zero mask. Restore the intended rendering layers. |

Use `--original` with the matching player data for execution orders, TMP metrics, pipeline settings and material textures. Enabled material keywords are checked without player data. Review [migration evidence and limits](skills/cpp2cs/references/asset-repair.md#retail-migration) before changing the project.

Run these [URP 2D migration checks](skills/cpp2cs/references/unity-6-gates.md#urp-2d-migration) before Unity resaves the project. Supply the matching package sources in `Packages`, `Library/PackageCache` or with `--package-cache DIR`. The audit cannot infer a custom upgrade path from a version number.

See the [silent-degradation recovery playbook](skills/cpp2cs/references/middleware.md#silent-degradation-recovery-playbook) for decoder, audio and project settings checks.

`SHADER_PROPERTY_TYPE_MISMATCH` means a ShaderLab property and a program declaration disagree on texture, scalar or vector storage. Check local includes as well as the shader.

### Inspect an open method

```sh
cpp2cs slice --binary GameAssembly.dll --metadata global-metadata.dat --method 'Sample.dll!0x06000001' --pseudo --context
```

Use `--pseudo` for a pseudo-C view, not compilable source. Follow each RVA. Check `native(...)`, unknowns and raw guard paths before editing. For a recognized `MoveNext`, follow the dispatch, state phases, shared blocks and handlers. Do not infer execution order from the layout.

Use `--context` alone or with `--pseudo`. It adds field offsets, typed enum values, resolved direct callee signatures, available defaults and generated family links. Repeat `--method` or use `--methods-file FILE --compact --out DIR` for a batch. Model repair uses the compact combined view. Neither view grants verification.

`slice` shows the NaN path of scalar float branches. It also shows absolute values when all mask lanes match. Check the order of minimum and maximum operands. A NaN can change the result. For signed flags, preserve a nonzero test. A negative value is not positive.

Use `verify --only-assemblies Sample,Tools` instead of repeated `--assembly` for a fixed workspace selection. Check `metadataImages` for the full input list. With [`--scope-trims FILE`](skills/cpp2cs/references/reachability.md#scope-trims), match original signatures or owners. Check `scopeTrimsSha256` and `coverage.scope_trimmed`. Review the rule and findings in each item's `scopeTrimmed`. Trims do not grant proof or clear open obligations. Write baselines without trims.

Policy `cpp2cs.m4.32`: Match sibling reads (`FIELD_IDENTITY_MISMATCH`) and stores on guarded exits (`GUARDED_FIELD_WRITE_MISMATCH`). Check comparator signs, inclusive and exclusive integer and floating-point bounds and indexed equality (`COMPARE_DIRECTION_MISMATCH`). Compare normalized arithmetic at matched uses (`ARITHMETIC_OP_MISMATCH`). The verifier also compares proven receiver and argument paths (`VALUE_ORIGIN_PATH_MISMATCH`), guards at matched effects (`PREDICATE_EFFECT_MISMATCH`), sorting and insertion order (`COLLECTION_ORDER_MISMATCH`), and iterator exits and null fallbacks (`CONTROL_EXIT_MISMATCH`). On Win64, compare nonzero thresholds and unary negation at matched effects. Check lost or inverted call-result guards, opposite unit-step traversals and nonempty string literals in aligned argument slots (`CALL_STRING_ARG_MISMATCH`). Check call order and field writes on straight-line and guarded paths (`EFFECT_ORDER_MISMATCH`). Pair callbacks by parent or paired state machine, registration slot and delegate signature only when the match is unique in both directions. Uncertain paths stay open.

On Win64, the verifier follows mask tests to effects and early returns. It checks literal arguments and reversed elements in fresh object arrays. For calls on opposite truth arms, it checks for swapped receivers and literal payloads.

The verifier checks encoded scaffold members, explicit interface slots and callback creation order. It rejects ambiguous pairs. It checks ordered argument reversals (`CALL_ORIGIN_SWAP`), null replaced by an object and dropped variable factors inside expressions.

On Win64, check the same guarded exit for different Boolean or small integer constants (`RETURN_CONST_MISMATCH`). Check a continuation only when it reaches a matched call. Compare append with constant insertion positions on the same list and item. Check comparator operands, subtraction and dominant signs. Replay local argument paths through loops and branches to compare string keys, numeric literals, fields and getters.

The verifier checks inherited stores, boolean exit sets, scalar scales and stack arguments, field guards and UI effects. It matches explicit property storage, inlined getters, numbered delegate caches, constant loads, lambda literals, single-character replacements and graduated URP types. It retains `META_SERIALIZED_FIELD_ORDER` (HIGH). It checks the relative declaration order of shared Unity-serializable instance fields on MonoBehaviour, ScriptableObject and `[Serializable]` types. Normalization revision 12 changes the policy hash. Verification keeps pending native evidence open after expression matches. It also checks inlined field reads, literals on conditional paths and inherited calls. It matches raw Unity null checks by receiver and site. Review unmatched receivers, dropped Unity operators and nullable dictionary keys. Rebuild older baselines after review.

`verify` checks constant arguments from `lea` and reports missing calls at repeated sites when it can prove the count. It checks simple inlined field helpers against the receiver and access direction. It checks all compared IDs per field, skips unimplemented overloads and recognizes Unity 6 `AwaitableAsyncMethodBuilder.Start` inlining. It follows trivial getter chains and recognizes static and inherited backing storage. It excludes integer constant construction from arithmetic comparisons. It sharpens `MEDIUM CALLEE_MISSING` by reconciling devirtualized base/interface calls, trailing optional-parameter overloads and Unity 6 `Internal_*` math/struct wrappers.

`verify` pairs async and iterator `MoveNext()` bodies even when the compiler changes the `d__` number. Check both type names in the finding. Review ambiguous overloads manually. `CONST_FLOAT_MISSING` reports a missing non-trivial scalar literal. Check the native load against `ldc.r4` or a direct `static readonly float` initializer.

For integer calls, `verify` compares a direct value with the same value plus or minus one. It checks aligned `int` arguments and `Int32.ToString` receivers. It skips loops and unknown sources.

`audit-assets` flags direct construction of MonoBehaviour and ScriptableObject subclasses, engine access in finalizers, dangling Localization shared data, bare 2-point `EdgeCollider2D` seam clusters (`PHYSICS2D_BARE_EDGE_SEAMS`) and missing non-ASCII glyphs in static TMP font atlases (`TMP_CJK_MISSING_GLYPHS`). It checks PCM and float WAV frames and sample loops. Supply original shader YAML or importer metadata under `--original` to check for lost non-modifiable textures.

Recover middleware decoders and shims before large gameplay batches. Run whole-assembly `verify` after upgrades and major milestones. For a rename or merge, repeat `--assembly-alias ExampleMiddleware=Game.Middleware` with each original name and its final name. Supply final dependencies through `--reference` for source or `--assemblies` for DLLs. Select the original image with `--assembly`.

Review raw Unity object null tests (`UNITY_OBJECT_NULL_COALESCING`), discarded status checks (`RETURN_VALUE_IGNORED`), lost constructor defaults (`CTOR_MISSING_INIT`) and writes through other objects (`FIELD_MISSING`). The verifier matches known Unity static values to their getters, not to arbitrary values of the same type.

### Audit individual findings

Start a new `reviews.json` with `{"version":1,"entries":[]}`. Add `--ledger reviews.json` to `verify` or `check-method`. Inspect `ledger-report.json` and the evidence in `needs-review.json`. Record only findings you reviewed.

```sh
cpp2cs ledger record --ledger reviews.json --from work --token 0x06000001 \
  --fingerprint "$fingerprint" --status intentional-port --reason "Use the platform save API."
cpp2cs ledger validate --ledger reviews.json
cpp2cs ledger prune --ledger reviews.json --from work
```

Run `verify` again after recording decisions. A completed audit exits 2 for new fingerprints or changed method IL. Add `--fail-on-expired` to block on resolved findings too. Pruning keeps unscanned entries. **Audit success does not prove parity** or authorize publication. Omit `--ledger` for the original proof gate. See [statuses and reviewed TSV](skills/cpp2cs/references/parity.md#audit-fingerprints).

### Preview method edits

Start one read-only session for a recovery workspace:

```sh
cpp2cs check-method --stdio --binary GameAssembly.dll --metadata global-metadata.dat --assembly Sample.dll --reference refs --in work/src
```

Send one JSON object per line. Read one reply before sending the next request.

```jsonl
{"id":1,"op":"slice","method":"Sample.dll!0x06000001"}
{"id":2,"op":"check","method":"Sample.dll!0x06000001","files":{"Sample.dll/Counter.cs":"public static class Counter { public static int Read() => 1; }"}}
{"id":3,"op":"reload","paths":["Sample.dll/Counter.cs"]}
{"id":4,"op":"check","methods":["Sample.dll!0x06000001","Sample.dll!0x06000002"]}
{"id":5,"op":"quit"}
```

`files` replaces full files for one check. Use `paths` on a check to preview disk edits instead. Only `reload` changes the session baseline. Restart for new native inputs, references or options. For one check, replace `--stdio` with `--method KEY`.

Check `compiled`, then `parityClean`, then `verified`. No HIGH finding does not prove a method. Read the [protocol and evidence limits](docs/architecture.md#method-check-session). Save accepted edits separately or use `apply`. Run full `verify` on the saved source.

### Compare method behavior

**Use only trusted DLLs, sources and dependencies, even for classification.** `verify-dynamic` executes candidate managed code in-process. The instruction limit applies to the native emulator only. A managed loop can hang the CLI. This command does not publish verified output or replace `verify`.

Use Win64 PE, AArch64 ELF or thin or universal arm64 Mach-O with matching metadata. Start with `--classify-only`. It can compile and load assemblies but does not invoke the candidate. Then install Unicorn 2 separately (`brew install unicorn` on macOS) and run the comparison:

```sh
cpp2cs verify-dynamic --binary image --metadata global-metadata.dat --assemblies work/build --assembly Sample.dll --classify-only
cpp2cs verify-dynamic --binary image --metadata global-metadata.dat --assemblies work/build \
  --method 'Sample.dll!0x06000001' --cases 100 --seed 1 --require-coverage --json dynamic.json
```

Use `--in work/src` instead of `--assemblies work/build` to compile sources in memory. Repeat `--reference DIR` and `--dummy DIR` for the target compiler inputs. Set `--unicorn PATH` or `CPP2CS_UNICORN_LIBRARY` if the system loader cannot find the shared library. Other commands and `--classify-only` do not load it.

Compare static and instance methods with bounded calls. Test scalars, enums, blittable structs, plain objects up to three levels deep, strings, vectors and zero-based rectangular arrays of rank 2 or 3. Check the return value and changes to receivers, by-reference values, objects and arrays. A void method needs observable state. A path such as `arg[0][1,2]` identifies the first differing element.

The emulator reads file-backed constants and follows a virtual call only when the receiver and slot identify one concrete target. It models named initialization, allocation, string and scalar math helpers. It skips mutable globals, unresolved calls, engine ICalls and unsupported layouts. On Mach-O it selects the arm64 slice and decodes supported chained rebases.

Each method gets boundary inputs followed by seeded random inputs. The default limit is 100,000 native instructions per case. Float comparison treats NaNs as equal and ignores the sign of zero. Struct padding does not affect the result. Set `--float-ulp` or `--float-epsilon` to allow a difference. The [report](docs/architecture.md#dynamic-differential-verification) includes skip reasons and a reduced counterexample for each mismatch. Exit 2 means a mismatch, execution failure or coverage gap with `--require-coverage`.

### Source provenance

`scaffold`, `lift` and `lift-shader` write one provenance comment on line 1, not one per method. C# uses the image name and native TypeDef token. HLSL uses the shader GUID or name. For example, these are the first lines of two different files:

```text
// cpp2cs: Example.dll!0x02000002 | method=lift-t1 | tool=0.36.0
// cpp2cs: shader!ExampleWind | method=lift-shader | tool=0.36.0
```

Follow the [provenance specification](docs/provenance.md). Mark manual or different methods with `// cpp2cs-method:` and evidence. Mark adaptations with `// mod: <category> - <why>`. Mark reduced behavior with `// fallback:` and open gaps with `// unverified:`. Regenerate the ledger from source:

```sh
cpp2cs provenance --in work/src --in stages --out manifests/provenance.tsv --json manifests/provenance.json --methods-out manifests/methods.tsv --fail-on-missing
```

Use the Risk Heatmap to prioritize review. A tested hand-slice can be more reliable than a draft. Use `--fail-on-hand` only for scopes that forbid manual files or methods. Either enabled provenance gate returns 2 on a match.

### Cross-assembly zero-stub gate

```sh
cpp2cs check-reachability --dll-dir Managed --project repaired-project --game-assemblies GameCore \
  --binary GameAssembly.dll --metadata global-metadata.dat --json gate.json --tsv gate.tsv
```

Use compiled implementations, not dummy DLLs. Omit both native files for an IL-only scan. Repeat `--game-assemblies` or separate names with commas. The default is `Assembly-CSharp`. The gate searches from **all** game methods, not just scene bindings. Follow shortest paths across direct calls, delegates, virtual methods and interfaces.

**Use `--project` for the release gate.** Unity can call a middleware component without a managed caller. Supply the project root with text scenes, prefabs, `.asset` and `.playable` files and script metadata under `Assets/`. The gate adds callbacks, constructors and virtual methods on mounted types and their loaded base types. It also follows resolved UnityEvent listeners. A path such as `asset:Assets/Effects/Example.prefab => ExampleMiddleware.dll!ExampleExplosion::Awake()->System.Void` identifies the mount. Omit `--project` for the original DLL-only scan.

- `game_reachable_unrecovered`: exit 2. Recover these bodies first.
- `native_intentional`: every effective native exit raises the matching `NotImplementedException`, `NotSupportedException` or `PlatformNotSupportedException`, or the native throw is conditional and the managed body also implements a normal return path. Construction alone is not enough.
- `native_conditional_throw`: exit 2 for a reachable stub that lacks the implemented return path. Review the normal path or incomplete exit evidence.
- `third_party_uncalled_roots`: no game path. Check the secondary root path, if any. Add `--strict-third-party` to fail on these sites too.

Use [`--scope-trims FILE`](skills/cpp2cs/references/reachability.md#scope-trims) for declared exclusions. The `scope_trimmed` section keeps the original bucket, rule and path. Other reachable stubs still block. With or without a manifest, `--strict-third-party` also blocks untrimmed uncalled stubs. JSON records the manifest hash in `input.scopeTrimsSha256`. TSV lists reachability items and trimmed rows only.

Add `--zero-nie` for exit 2 on `NotImplementedException` throws, including subclasses, even in trimmed and uncalled methods. It checks all project and third-party assemblies, not just `--game-assemblies`. It skips assembly names `mscorlib`, `netstandard`, `System`, `System.*`, `Mono.*`, `UnityEngine`, `UnityEngine.*`, `Unity.*`, `UnityEditor` and `UnityEditor.*`. All DLLs remain in the reachability graph. JSON lists unsupported guards separately.

The `[editor/test-framework]` label identifies Editor and test targets on stdout. It never exempts a reachable stub.

With both native files, the gate prints `[third-party-defensive]` for a reachable third-party method that has an implemented return path and a defensive throw but no match in native metadata. Check the path on stdout or in the JSON `third_party_defensive` array. These methods do not count as stubs or native evidence. The gate follows normal returns through `finally` regions in `foreach` and `using` statements. Cleanup alone does not count as an implementation. Game methods and simple guard returns do not qualify. The gate also recognizes specific stripped Unity package enumerators. For direct iterator factories, it narrows dispatch only when it can identify every returned type. Use `--strict-third-party` to count these defensive throws as reachable stubs. See the [return path rule](docs/architecture.md#managed-reachability).

Runtime initialization hooks in loaded middleware are blocking roots. Add `--roots-file FILE` for reflection or data-driven roots. Use one exact signature per line, such as `Library.dll!Events::Fire()->System.Void`. Check `unresolved_roots`, `ambiguous_listeners` and `missing_assembly_edges`. Compare input and DLL hashes before reusing a result.

A clean gate does not certify reflection, missing dependencies or runtime behavior. Start [scene and progression tests](skills/cpp2cs/references/runtime-qa.md#post-parity-verification) early. Audit Release assemblies separately for test code.

### Inspect serialized shaders

```sh
cpp2cs inspect-shaders --in raw-project/Assets --shader Example --disasm --out shaders.json
```

Pass serialized Shader (class 48) or ComputeShader (class 72) YAML, not ShaderLab or HLSL source. A directory scan checks `.shader`, `.compute` and shader `.asset` files recursively. For inline compute code, each block identifies the kernel and variant.

`--shader` matches a case-insensitive name substring. Omit `--out` for stdout. A `.json` suffix selects JSON.

Unity 6 can strip DXBC `RDEF`. With `--disasm`, inspection matches serialized YAML parameters to each program's constant register and resource reads. For example, byte offset 16 in buffer 2 maps to `cb2[1]`. A shared `UnityPerMaterial` declaration alone does not count. Reflection takes precedence when present. `verify-shaders` reads both forms automatically. Older reports still load. Regenerate them for missing `used` flags and stripped programs.

Before merging shaders with the same name, compare compiled programs and keyword sets. One shader can have an extra `INSTANCING_ON` variant.

### Lift DXBC to HLSL

**Start shader recovery with a mechanical lift.** Use the original register reads and constants instead of guessing channels or rewriting the math from a screenshot.

```sh
cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json
cpp2cs lift-shader --dxbc shaders.json --shader ExampleCutout --stage ps
cpp2cs lift-shader --dxbc shaders.json --shader ExampleWind --out stages
cpp2cs lift-shader --dxbc shaders.json --all --all-programs --out variants
```

Select a GUID or name (case-insensitive, exact before substring). Add `--all` to keep multiple matches. By default the command picks the program with the fewest unsupported instructions, then the fewest unmapped reads or bindings, per `vs`, `ps` or `cs` stage. Use `--program N` for a zero-based index in the shader's original `programs` array. One result goes to stdout or `--out FILE`. Use `--out DIR` for multiple results.

The HLSL uses signature masks, named uniforms, resource slots and the original literal precision. Review each `// UNLIFTED:` line, raw register and unknown stride. Supply the pipeline macros and ShaderLab pass state. Keep the GUID. The lift is a starting point, not proof of compilation or parity.

### Shader Recovery Verification Gate

**Required after shader recovery:** Zero Metal or Vulkan compile errors do not prove visual fidelity. Compare the reconstructed sources with the original inspection report. Then render representative materials on the target GPU.

```sh
cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json
cpp2cs verify-shaders --project repaired-project --dxbc shaders.json --json findings.json --tsv findings.tsv
```

Only `--project DIR` is required. Without `--dxbc FILE`, the check has no original resource or instruction evidence. Keep optional `--json FILE` and `--tsv FILE` outside the project. Exit **2** means at least one HIGH finding, or any finding with `--strict`. Otherwise the check exits **0**. Check the DXBC match count and incomplete passes before accepting a clean report. `matchedDxbc` counts source shaders. `matchedGroups` counts distinct retail program sets across those matches. Check each numbered group when a name repeats. The verifier follows texture arguments through helpers and macros. Constant checks skip integer operands and proven unused lanes.

The gate checks stages independently. A missing package vertex entry such as `Vert` in URP `Blit.hlsl` still counts as incomplete. A resolved local fragment can still report missing discard, premultiplication, texture samples and uniform reads. For instanced VFX, the gate follows nested local includes, entry aliases and possible instancing branches. Empty stages and generated surface programs do not establish missing reads.

| Finding | What to check |
|---|---|
| `SHADER_CONST_MISMATCH` | Opt in with `--dxbc shaders.json --check-constants`. Compare distinctive DXBC literals with reachable HLSL on complete stages. Review missing values against the instructions. MEDIUM by default, HIGH with `--strict`. |
| `SHADER_LINEAR_CONTRAST_MIDPOINT` | HIGH: Pixel DXBC uses ±0.21763764. Restore the Linear contrast midpoint on both sides of the multiply instead of 0.5. |
| `SHADER_MISSING_DISCARD` | HIGH: Restore clipping in the indicated fragment variant. If the gate cannot compare any pixel variant of an opaque AlphaTest forward pass, it checks the fragment for clipping. |
| `SHADER_EXTRA_DISCARD` | HIGH: Remove the extra `clip()` or `discard` from the indicated variant. The DXBC comparison requires a single pass and a resolved fragment. |
| `SHADER_VFX_BUFFER_MISSING` | HIGH: Restore vertex or geometry reads of structured or byte-address buffers. |
| `SHADER_UNUSED_DXBC_TEXTURE` | HIGH: Sample the bound texture. A property is not a sample. |
| `SHADER_UNUSED_DXBC_UNIFORM` | HIGH: Read each custom uniform marked as used by RDEF or by a matching YAML binding and DXBC read. A property or constant buffer declaration is not a read. |
| `SHADER_VERTEX_INPUT_MISMATCH` | HIGH: Check the displacement or tint mask. The pass consumes vertex color but no original `vs_5_0` signature reads it. |
| `SHADER_PREMULTIPLY_ALPHA_MISSING` | MEDIUM: Check RGB against output alpha for premultiplied blending. |
| `SHADER_MISSING_FORWARD_PLUS` | HIGH: Restore clustered light variants and the URP light loop. |
| `SHADER_UNDECLARED_MATERIAL_KEYWORD` | MEDIUM: Restore the material's shader variant declaration. |

## Coverage and triage

- Start with `inspect --summary [--json]` and the native pair. This inventory skips disassembly. Use full `inspect` for method keys.
- Add `--timings` to `inspect` (including `--summary --json`), `slice`, `lift`, `apply`, `check-method` or `verify` for a JSON line on stderr. Compare load, native extraction, Roslyn emit and parity times in milliseconds. The flag does not change stdout or saved reports.
- Add `lift --stats` to print a reason histogram and save `liftRejections` in `needs-review.json`. Offline, `selected = declaration_only + lifted bodies + sum(liftRejections)`. A lifted body can still need declaration review. Use `slice --methods-file FILE --compact --out DIR` to write one shorter slice per distinct key.
- Read `verify` coverage on stdout and in `needs-review.json`. Compare `candidateAssemblies` (SHA-256), `coverage` and `ruleComparisons`. A paired method can still be unresolved. See [coverage definitions](docs/architecture.md#recovery-coverage).
- Add `audit-assets --original DIR --require-original-coverage` to block if no container decoded or a fatal container error occurred. The audit reads bundle nodes in bounded slices. Check `originalCoverage` for unsupported formats, truncated fields and ambiguous matches.
- Add `--json FILE --require-coverage` to `lift-shader` or `verify-shaders` to report and block on incomplete coverage or `// UNLIFTED:` markers. Review compute shaders separately. These gates are opt-in.

## Command overview

| Command | Purpose |
|---|---|
| `inspect` | List native images and exact method keys. |
| `dummy` | Emit managed declaration DLLs. |
| `scaffold` | Generate C# declarations and an optional script identity map. |
| `lift` | Recover method bodies and record open items. |
| `slice` | Print the native evidence and draft for one or more methods (`--method` or `--methods-file`, optional `--out`). |
| `apply` | Check a candidate body or batch before accepting edits. |
| `check-method` | Preview method families on a fixed snapshot. Use `--stdio` for repeated checks. |
| `check-reachability` | Trace game methods and optional asset callbacks to throwing stubs across managed DLLs. |
| `verify` | Check source or supplied assemblies against native evidence. |
| `ledger` | Validate, record or prune individual parity decisions. |
| `verify-dynamic` | Compare returns and mutations against trusted managed code in-process. |
| `repair-assets` | Repair a separate copy of an exported project. |
| `inspect-shaders` | Inspect serialized shader state and embedded DXBC. |
| `lift-shader` | Lift inspected vertex, pixel or compute DXBC to named HLSL. |
| `provenance` | Scan source headers, method evidence and risk markers. Print a Risk Heatmap and export TSV or JSON. |
| `verify-shaders` | Compare reconstructed shaders with DXBC and material keywords. |
| `audit-assets` | Find static asset defects without changing the project. |

## AI & host-agent modes

| Mode | When to use it |
|---|---|
| `lift --tier 0` | Deterministic offline recovery with compile and parity self-verification. Add `--fill-stubs` on an existing workspace to fill only `NotImplementedException` stubs. No model or credentials. |
| `lift --tier 1` | Offline Tier 0 plus longer call sequences, guards, conditional returns, diamonds, lazy caches and switches on Win64. Use `lift --tier 1 --fill-stubs` to keep manual edits. No provider or cache. |
| `lift --tier 1 --chat-client auto` | Use the first installed CLI in order: `codex`, `claude`, `pi`. Select a name directly to require that CLI. |
| `lift --tier 1 --chat-client ollama --model ID` | Use a model on a local Ollama server. |
| `lift --tier 1 --chat-client openai --model ID` | Use a trusted OpenAI-compatible endpoint. Set `OPENAI_API_KEY` for remote calls. |
| `cpp2cs apply` | Supply a body with `--method KEY --candidate FILE`, or a batch with `--candidates FILE`. No provider call. |

On Win64, both offline tiers can recover `new T(...)` in a return, field assignment or call. They match the allocated object to one accessible constructor and preserve the order of effects. A saved value can separate a class load from an initialization check when the next static use triggers initialization of that exact type.

Both offline tiers recover empty static constructors. On Win64, they can recover reference setters and pre-base string or object defaults without a separate barrier call. The runtime exports must prove that the barrier is a plain store. A missing call alone is not evidence.

On Win64, both offline tiers can recognize the internal Unity 6 metadata resolver without an export. They check the tagged slots and the registers used after the guard. For v27–31, they also recognize a resolver that caches string literals. A cold null check can precede a tail call if the receiver and exception helper are proven. Static access can follow a class initializer that reloads the same class slot. Both tiers handle calls to constructed generic base constructors and user-defined conversions. Tier 1 can follow shared return blocks and additional MSVC jump tables. Check the lifted and reverted counts separately. Open obligations still block verification.

With `--chat-client`, Tier 1 runs Tier 0 and model repair for acyclic methods. Use `--tier 2 --chat-client SPEC` for loops and generated method families. Do not combine chat options with `--fill-stubs`. Authorize disclosure before sending code or native slices to a provider.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | The command produced its artifact or the selected checks passed. |
| 1 | Correct the invocation, inputs or setup. |
| 2 | Recovery is incomplete or a provenance, verification, reachability or asset check found defects. Keep the report. |
| 3 | A tool, I/O or provider failure stopped the command. |

[Architecture and CLI contract](docs/architecture.md) · [Agent workflow](skills/cpp2cs/SKILL.md) · [Report schemas and triage reference](skills/cpp2cs/REFERENCE.md)

## License

This project is licensed under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE) (`LicenseRef-MITNC-1.0`).
