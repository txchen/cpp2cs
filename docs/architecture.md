# cpp2cs architecture

cpp2cs maps a Windows AMD64 PE or Linux AMD64 ELF IL2CPP image and its matching `global-metadata.dat` to C# source, managed assemblies and a record of the evidence each body satisfies. The tool analyzes files without executing the native image or recovered assemblies. The reader supports PE32+ x86-64 (including MSVC FH4 `__CxxFrameHandler4` try/catch decoding), Linux ELF64 SysV x86-64 (with `.eh_frame`/LSDA landing pads and SysV ABI lowering), and metadata versions 27–31, 39 (Unity 6.3) and 108 (Unity 6.6). Android ELF AArch64 and iOS Mach-O arm64 are planned future targets. The prebuilt CLI and CI target macOS Arm64 (`osx-arm64`) and Linux x64 (`linux-x64`). Other hosts can try a source build with the .NET 11 SDK; CI does not test them.

**Verified** means the selected scope compiled against the declared references, all required bodies were accounted for, the enabled parity checks passed and every required native contract fact was discharged. This is an evidence-based claim about a particular input, configuration and output. Compilation alone establishes syntax, types and accessibility. Missing evidence, an unsupported instruction with observable effects, an unpaired required body or an opaque exception region leaves the body in review. Behavioral equivalence for arbitrary machine code is beyond this verifier.

## Projects and dependencies

`Cpp2Cs.slnx` builds the executable `src/Cpp2Cs`, the xUnit suite `tests/Cpp2Cs.Tests` and a test-only `tests/PublishedAdapter` DLL. The packaging test loads this adapter from a standalone executable and uses only synthetic fixtures. The executable also packs as a local tool. Directories below describe ownership inside the executable. No service, plugin host process or per-pass project is required.

| Directory | Responsibility and reason |
|---|---|
| `Cli` | Parse the ten verbs, resolve inputs, scope and result codes. One invocation owns one workspace operation. |
| `Assets` | Stage an exported Unity project, repair supported export defects and audit asset references. This module does not require the native pair or Unity Editor. |
| `Binary` | Read mapped image sections, registrations, metadata and physical method extents. An RVA alone cannot name a managed overload. |
| `Lift` | Decode instructions, construct the control-flow graph (CFG), bind ABI arguments and derive typed evidence. Retain evidence for drafts and verification. |
| `Codegen` | Build declarations and deterministic bodies, render drafts and manage Roslyn snapshots. Compilable signatures and proven bodies have different lifecycles. |
| `Parity` | Decode emitted CIL, pair bodies, apply the checks below and report coverage. Aggregating siblings alone can conceal a swapped implementation. |
| `Ai` | Adapt an explicitly supplied chat client, cache responses and repair one candidate at a time. Offline commands never initialize this component. |

| Dependency | Use and constraint |
|---|---|
| .NET 11 BCL | `MemoryMappedFile` and `PEReader` for bounded image views. `System.Reflection.Metadata` for dummy/reference tables and emitted CIL. `System.Text.Json` and SHA-256 for reports and keys. |
| `Tomlyn` | Read Codex settings as TOML. Copy only model and provider connection fields into a temporary home. |
| `Iced` | Structured AMD64 operands, register widths, RIP-relative addressing, SSE and flags. Text disassembly loses these distinctions. |
| `Microsoft.CodeAnalysis.CSharp` | Syntax-aware scaffolds, immutable incremental compilations and in-memory emission. |
| `Microsoft.Extensions.AI.Abstractions` | The `Microsoft.Extensions.AI.IChatClient` contract. Providers supply their own SDK and credentials. |
| `Microsoft.Data.Sqlite` | Transactional content-addressed cache shared by model-assisted runs. Use the bundled native SQLite dependency in distribution checks. |
| `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio` (tests only) | Run fast fixture tests through `dotnet test`. |

Target `net11.0` and RyuJIT. Publish each supported host RID with `dotnet publish src/Cpp2Cs -c Release -r <rid> --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`. The last setting bundles native SQLite for runtime extraction. Leave trimming and `PublishAot` disabled so in-memory Roslyn and Iced on arm64 run under the JIT. For the SDK-based local tool, pack with `PackAsTool=true`, command `cpp2cs` and a framework-dependent `net11.0` target. The recovery target's reference set determines the emitted assemblies' API surface independently of the CLI runtime.

`dummy` writes ECMA-335 declarations without running native code. Recovery uses the same emitter for missing references and declarations. Each image refers to its peers by assembly identity. This permits cycles without compiling C# reference stubs. When the linker stripped a C# compiler contract, the compiler can use a separate reference view. For example, that view supplies the layout attribute constructor and the getter of a writable attribute property. Do not add those members to dummy output or treat them as native evidence. Native recovery does not require Cpp2IL, a Unity installation, assets or YAML.

## CLI contract

`B` below expands to required `--binary FILE --metadata FILE`. `R` means optional repeatable `--reference DIR` and `--dummy DIR`. The former supplies compiler references, the latter supplies original declarations and tokens. Index DLLs immediately inside each directory by assembly identity. Conflicting contents for one identity within a role are an input error. Prefer recovered dependencies for compilation, then the corresponding reference metadata. Never satisfy a target assembly's own declarations by referencing its dummy as itself. When the native pair supplies all needed declarations, dummy inputs are optional. Diagnose any missing signature, attribute evidence or reference needed by the requested operation. Never substitute host implementation DLLs implicitly.

| Invocation | Behavior |
|---|---|
| `inspect B R [--assembly NAME]... [--project DIR [--out DIR]] [--coupling PREFIX]...` | Print format (`PE32+ AMD64` or `ELF64 AMD64 SysV`), metadata layout, image names, registration evidence, method keys, RVAs and extent/alias status as ordered text on stdout. An assembly name exactly selects a metadata image name including its extension. Supply `--project DIR` (and optional `--out DIR`) to append a deterministic scene-rooted stub `Frontier:` section. Repeat `--coupling PREFIX` to append a `Coupling:` section with assemblies, direct methods and reverse-BFS caller closure. |
| `scaffold B R [--assembly NAME]... --out DIR [--script-identity-map]` | Emit all recoverable declarations into `src/` under DIR and compile them against R. Record input digests and unresolved bodies in `needs-review.json`. Optionally export `script-identity-map.json`. An unresolved concrete body receives an explicit throwing placeholder. |
| `slice B R [--method KEY]... [--methods-file FILE] [--out DIR]` | Print annotated pseudo-C# drafts with signature, ordered blocks, edges, calls, constants, source RVAs, decoded PE64 FH4 try/catch blocks, folded runtime helpers and unknowns. Render a `state_dispatch` header for `MoveNext()` state machines, fold MSVC write-barrier field writes (`add`/`lea` + store + mark) and resolve aliased direct `BaseType::.ctor()` calls. For a generic MethodDef without a direct native pointer, resolve its shared-generic specialization (preferring `<System.Object>`) via `MethodSpec` and annotate the resolved signature and RVA. Generated children appear under the parent with separate body keys. Batch mode loads the binary and metadata once. |
| `dummy B [--assembly NAME]... --out DIR` | Emit every selected image in memory before writing the first DLL. Add `.dll` to an extensionless image name. Do not overwrite existing files. Convert unresolved external P/Invokes to declaration stubs (matching `scaffold`) and record them in `unresolved-pinvokes.json` and stdout. |
| `apply B R [--assembly NAME]... --out DIR (--method KEY [--candidate FILE] or --candidates FILE) [--config FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]` | Read one replacement from a file or standard input, or read the version 1 candidate list. Check each method family on the current assembly snapshot. Retain passing edits and record rejected edits in the review report. Run full source verification to publish. |
| `lift B R [--assembly NAME]... --out DIR [--method KEY] [--tier 0\|1\|2] [--fill-stubs] [--config FILE] [--chat-client SPEC] [--model ID] [--cache FILE] [--attempts 2\|3] [--script-identity-map] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]` | Scaffold on first use, run deterministic emitters with compile and parity self-verification, then optionally attempt harder methods. With `--tier 0 --fill-stubs` or `--tier 1 --fill-stubs` on an existing workspace, rewrite only exact `NotImplementedException` placeholders across all `.cs` files (preserving manual edits, formatting and multi-file `partial class` splits) and revert any newly filled method that causes a compile error or parity finding. Emit compilable source, drafts, working assemblies and `needs-review.json`. A method selection includes its generated children. |
| `verify B R [--assembly NAME]... --out DIR [--method KEY \| --type NAME... \| --type-prefix PREFIX...] [--assemblies DIR] [--config FILE] [--baseline FILE] [--write-baseline FILE] [--include-debug] [--check-float-multiplicity] [--check-extra-game-calls]` | Compile `DIR/src` or read candidate DLLs from `--assemblies`, then compare emitted metadata and CIL to B and original declarations. Repeat `--type NAME` or `--type-prefix PREFIX` to verify selected types and their nested types without publishing `verified/`. Write `needs-review.json` and print coverage/finding counts. Baseline creation is explicit. |
| `inspect-shaders --in PATH [--shader NAME] [--disasm] [--out FILE]` | Read serialized Shader (class 48) or ComputeShader (class 72) YAML. Scan directories for `.shader`, `.compute` and shader `.asset` files. Report state, texture references, LZ4 block ranges and DXBC programs. Each inline compute block identifies its kernel and variant. Select JSON by output suffix. |
| `repair-assets --raw DIR (--out DIR \| --dry-run) [--original DIR] [--identity-map FILE] [--code DIR] [--guid-remap FILE] [--restore-compression] [--report FILE]` | Copy the export to a separate, new or empty directory, or simulate all repairs in place without writing project files when `--dry-run` is set. Use APFS clones when available. Read the optional original player data for Sprite padding, HDR EXR decoding, TMP atlas reconstruction, ResourceManager paths and MonoBehaviour fields. Use recovered source and its identity map for script references, and `--guid-remap FILE` for config-driven YAML GUID migration. |
| `audit-assets --project DIR [--original DIR] [--built-data DIR] [--package-cache DIR] [--shim-dir DIR]... [--addressables-spec FILE] [--write-manifest FILE \| --verify-manifest FILE] [--portability] [--report FILE \| --report - \| --json]` | Check Assets and ProjectSettings without changing them. Supply `--package-cache DIR` to index external UPM packages when `Library/PackageCache` is absent. Exit 2 for findings, 0 for none, 1 for invalid input and 3 for I/O failure. |

### Asset reports

`repair-assets` and `audit-assets` write a closed v1 JSON object with four required members. `schemaVersion` is the integer 1. `command` is the exact verb. `counts` is an array of objects with `code` (string) and `count` (positive integer). `items` is an array of objects with `path` (project-relative, slash-separated string), `code` (string) and `detail` (string). Each count is the number of items with that code. Sort by code, then path, then detail in ordinal order. An empty result has two empty arrays. Write the report outside all input trees. For an audit, `--report -` and `--json` each write only the JSON object to stdout. Neither permits `--write-manifest`. A repair report inside the output cannot replace a project file. Keep inputs still while the command runs. The asset verbs reject links inside scanned trees.

| Repair code | Audit code |
|---|---|
| SCRIPT_REMAP | UNRESOLVED_SCRIPT_GUID |
| SHADER_REFERENCE_TYPE | No separate audit code |
| No automatic repair | SHADER_PROPERTY_TYPE_MISMATCH |
| SPRITE_PADDING | SPRITE_ATLAS_PADDING_LOST |
| OGG_HEADER_CRC | AUDIO_OGG_CHANNEL_OR_CRC |
| AUDIO_QUALITY_META | AUDIO_META_QUALITY_ZERO |
| TMP_SDF_META | TMP_ATLAS_NOT_ALPHA8, TMP_ZERO_UNITS_PER_EM |
| PIXEL_ART_META | PIXEL_ART_LOSSY_COMPRESSION |
| TEXTURE_COMPRESSION_RESTORE | TEXTURE_UNCOMPRESSED_EXPANSION |
| No automatic repair | TEXTURE_BLOCK_MISALIGNED, WEBGL_THREADING, WEBGL_STREAMING_ASSETS, TOUCH_DEVICE_NULL, DESKTOP_RESOLUTION, DESKTOP_ASSET_DIRECTORY |
| ALPHA_CUTOFF | SPRITE_MASK_CUTOFF_ONE |
| HDR_PROBE_EXR | HDR_CUBEMAP_CLIPPED_TO_UNORM |
| TMP_ATLAS_RESTORE | TMP_ATLAS_MISSING |
| RESOURCE_PATH_RESTORE | RESOURCE_PATH_MISPLACED |
| MONOBEHAVIOUR_FIELD_RESTORE | MONOBEHAVIOUR_FIELD_DROPPED |
| GUID_REMAP | No separate audit code |
| No automatic repair | UNITY_OBJECT_NEW, UNITY_FINALIZER_API, SHADER_NON_MODIFIABLE_TEXTURE_MISSING, LOCALIZATION_SHARED_DATA_MISSING |
| No automatic repair | DUMMY_SHADER_PRESENT, MATERIAL_SHADER_PROP_MISSING, TILE_EMPTY_SPRITE, SHADER_FIND_MISSING, SHADER_RUNTIME_KEYWORD_STRIPPED, MATERIAL_ALPHATEST_CUTOFF_ONE, SHADER_DOUBLE_VERTEX_COLOR, SHADER_SPRITE_MISSING_RENDERER_COLOR, SHADER_UI_MISSING_PER_RENDERER_DATA |
| No automatic repair | ANIM_EVENT_MISSING_RECEIVER, UNITY_EVENT_BROKEN_BINDING, UNITY_EVENT_MISSING_ASSEMBLY, CONTROLLER_BROKEN_REF, ADDRESSABLE_GUID_MISSING, QUALITY_STANDALONE_MISMATCH, RUNTIME_INIT_ON_LOAD_MISSING |
| No automatic repair | SPINE_PMA_ALPHA_IS_TRANSPARENCY, TEXTURE3D_ZERO_FLIPBOOK, WAV_INVALID_HEADER, SHIM_SCRIPT_AMBIGUOUS, SHIM_FIELD_UNREAD, CLIP_TRANSITION_EARLY_END, MANIFEST_FILE_MISSING, MANIFEST_HASH_MISMATCH, MANIFEST_UNEXPECTED_FILE |

Use PNG and TGA dimensions. Limit the point-filter heuristic to 512 pixels per side. Check active platform settings for DXT, BC or Crunch dimensions not divisible by four. Flag uncompressed color art when the original used block compression or when no source matches and the image has at least 1,048,576 pixels. Exclude known UI and font textures, sprites, normal maps, readable textures and data lookups from the expansion rule. Follow scene and prefab UI bindings through material GUIDs to shader GUIDs for the PerRendererData check.

`--restore-compression` requires `--original`. Match one exported image and one serialized Texture2D by name and dimensions. Require an aligned 8-bit color PNG and non-point filtering. Restore automatic compression in default settings for DXT1 or DXT5 sources. In active Standalone overrides, restore DXT1 for RGB only, DXT5 or BC7. Leave other platforms and image bytes unchanged.

`--portability` parses separate WebGL, Android and iOS script trees with Roslyn. Exclude Editor folders. Check threading and StreamingAssets reads on WebGL, device dereferences on mobile, and desktop assumptions on all three. Report each site once. The scan does not load project assemblies.

The Sprite reader supports the v22 SerializedFile Sprite layout and uncompressed or LZ4 UnityFS blocks. It reads standalone metadata and Sprite objects by file offset. It skips resource nodes in bundles and decompresses only blocks needed by serialized nodes. Individual metadata and object slices, serialized bundle nodes and decoded blocks have a 512 MiB limit. A repair requires a matching render data key. Ogg repair checks the CRC on the Vorbis identification page. It changes a mono channel byte only when the setup packet and available CRC evidence establish a replacement count. If the setup excludes mono but permits several counts, the audit reports the file and repair leaves it unchanged. The tool does not transcode audio.

Match script GUID and file ID pairs in Timeline `.playable` files as in scenes and prefabs. For `.mat`, `.vfx`, `.prefab`, `.unity` and `.asset` references, change only the type digit from 2 to 3 when a unique GUID identifies shader source. Require file ID 4800000 for `.shader` or 7200000 for `.compute`. Use the same YAML mapping parser for preview and repair.

The script audit resolves external type 3 references against project metadata and installed scripts in `Packages` and `Library/PackageCache`. Package lookup skips directories whose names start with `.` or end with `~`. Package files are not audit targets.

The asset audit is static. It does not compile shaders, run scripts or prove rendering or audio parity. It has no effect on the source verification report.

Audit mode checks the CRC of every Ogg page, validates the three Vorbis header packets, and requires an end page for each logical stream. It supports sequential chains and buffers only the current header packet. The WAV audit checks RIFF chunk bounds, format fields and the data chunk. For PCM and float it checks frame alignment and sampler loop bounds. It supports PCM, IEEE float, A-law, mu-law, Microsoft ADPCM, IMA ADPCM, MPEG, and MP3.

The Addressables check runs when the project contains an Addressables group asset or when you supply `--addressables-spec`. It resolves each `m_AssetGUID` against existing project assets and the GUIDs in the specification. Supply a JSON array of 32-digit hexadecimal GUIDs or an object with a `guids` array. An object can also supply `groups[].entries[]` with `guid`, `disk_guid`, or an `orig_guids` array.

Compare ShaderLab `Properties` with global declarations in each CG or HLSL program and its resolved includes. Search relative to the including file, then the project root. Report only known texture, scalar or vector category conflicts. Ignore local variables and missing declarations.

The shader audit checks keyword declarations in each program and follows resolved includes. A program with an unresolved include has incomplete evidence. Animation event checks use scene or prefab bindings when they can resolve them. Listener checks leave unresolved types and base classes open. Independently check UnityEvent `m_TargetAssemblyTypeName` in scenes, prefabs and `.asset` files against project and package assembly definitions, managed DLLs and standard runtime assemblies.

`KEY` is the exact image name followed by `!` and the native metadata MethodDef token written as `0x` plus eight uppercase hex digits, e.g. `Sample.dll!0x06000001`. A token is scoped to its image and original build. Generic instantiations and generated children retain subsidiary identities internally. Scope selection never merges overloads by simple name. Repeat `--assembly NAME` on dummy, inspect, scaffold, lift, apply or verify to select exact metadata image names. Omit it to select all images. Keep supplied compiler references. For each target, follow its assembly references and their dependencies. Include the core library. Use supplied DLLs before synthesizing missing metadata. Do not synthesize unrelated images. Use the same image selection throughout a workspace. Omit `--method` to cover every method in those images. References alone are outside that scope. `--help` works globally and per verb, with no input requirements. Unknown options and conflicting selectors are errors. Diagnostics go to stderr.

Tier 0 is the default. Tier 0 and Tier 1 without chat options run offline. With `--chat-client`, Tier 1 starts with Tier 0 and sends eligible acyclic methods to the provider. Tier 2 requires a provider. Do not use `--fill-stubs` with chat options. Select `auto`, `codex`, `claude` or `pi` to use an installed CLI. Auto checks PATH in the order codex, claude, pi. Without `--model`, use the CLI default and record `cli-default` in the cache key. CLI calls use a temporary working directory and a five-minute timeout. Codex receives a temporary home with its login and selected model connection. Preserve the selected provider's endpoint, query parameters and headers. Reject unsupported provider settings. Use a private profile and disable skill instructions and skill search. Do not copy instructions, tools or MCP servers. Hold the login lock until any refreshed credentials replace the original login file. If the original login changes concurrently, leave it unchanged. Keep only the refreshed credential in an owner-only `auth-recovery-*.json` file in `CODEX_HOME`. Interrupting repair stops its active provider groups. Check cancellation before committing the final report and publication, not after committing success. Select `ollama --model ID` for a loopback server. Set `OLLAMA_HOST` to override `http://127.0.0.1:11434`. The other selectors are `openai` and `ASSEMBLY_PATH#FULL_TYPE`. Both require `--model`. The built-in `openai` client uses the chat completions API. Set `OPENAI_API_KEY` for remote calls. The key is optional on loopback. Set `OPENAI_BASE_URL` to select a different service (default `https://api.openai.com/v1`). Use HTTPS except for HTTP on `localhost`, `127.0.0.1` or `[::1]`. The assembly selector loads an explicitly selected trusted local provider type with a public static parameterless `Create()` returning `IChatClient`. Resolve provider dependencies alongside the adapter and share the CLI's abstractions assembly. A factory with configurable generation settings can also expose `public static string SettingsFingerprint()`. Return a stable, nonempty identifier for the effective settings, including temperature when configurable. Do not include secrets. The host reads it once per repair session and includes it in the response key. Without the hook, the host uses `provider-default`. Use the model ID in chat options and obtain credentials through the provider environment. Never put keys in selectors, cache keys or reports. `--attempts` counts total provider calls per body, default 2, maximum 3. `--cache` defaults to `DIR/cache.sqlite`. Reject chat-only options at tier 0. `--include-debug` keeps ordinary rule severities for diagnostic methods. Float multiplicity is opt-in. The same two switches have config equivalents for lift and verify. CLI switches enable a config setting.

The workspace belongs outside the public checkout. `src/<image>/` holds one file per top-level type with nested types inside it. Use reversible escaping of filesystem-reserved characters and a TypeDef-token suffix on a name collision. `drafts/<image>/<token>.txt` holds complex pseudo-C#. `build/` holds working DLLs which may include placeholders. `verified/` holds the source snapshot and DLLs from the same full successful source verification. Reuse an output directory only with the same binary and metadata digests, reset prior verified status before changing source, and stage replacement outputs before publishing them. On repeated scaffold or lift, create missing files only, except for replacing scaffold placeholders or prior accepted method bodies whose generated text still matches. `accepted-bodies.json` stores body digests in declaration order for each relative source path from the last lift. Verification does not adopt edits. A scoped lift checks ownership of its selected bodies and family placeholders. It keeps the prior ownership digests of unrelated bodies, even if their source has changed. An empty digest means that the tool has no ownership record for that body. A `removed-local:DIGEST` entry records the accepted local-function text for a replaced scaffold slot. For an older `removed-local` entry, check the owner digest before replacement. Removing that local function by hand does not shift the ownership records for later methods. Diagnose an edit conflict before touching a user-modified body. Verify can read edited source. Publish the verified directory only for whole-scope, fully covered, baseline-independent success. Count a proven scalar, empty or integer leaf independently of unrelated methods in batch and method-only checks. Check the primitive signature, declaring class, method flags, attributes and absence of a type initializer. For an abstract method on a flat interface, check the declaration, slot and absence of a body. For a property accessor, check the property signature and both accessor associations. For an independent field body, check storage order, signatures, offsets and attributes. Match named types by enclosing type and assembly identity rather than row number. Compare generic arguments recursively. Compare array rank, dimension sizes and lower bounds. For inline values, require a resolved definition and layout evidence; a matching type name alone is insufficient. Use native attribute data for a single parameterless marker. A dummy may omit it, but the candidate must retain the same constructor and empty payload. A difference in BeforeFieldInit does not change a type initializer when none exists. Keep incomplete assembly-wide declaration or activation checks as type review items. A local certificate cannot by itself publish the assembly. Checking supplied DLLs verifies only those bytes and cannot certify nearby source. A narrowed run reports its scope and leaves no full-run approval for changed bytes.

| Exit | Meaning |
|---:|---|
| 0 | Requested inspection, scaffold or slice produced its promised artifact, or the selected lift, apply or verify scope passed all required checks. A draft can be a successful slice. |
| 1 | Invocation, input or setup error, including unsupported layout, ambiguous required registration, missing reference or incompatible adapter. |
| 2 | Recovery or verification incomplete. Includes compilation diagnostics in a candidate, open obligations, remaining findings and exhausted repairs. Reports and working outputs are retained. |
| 3 | Tool, I/O or provider failure prevented completion. Never publish verified output from this run. |

## Version 1 data contracts

All five JSON roots are objects with required integer `schemaVersion` equal to 1. Tables define closed record schemas. Reject unknown fields, duplicate keys, invalid enum values and unsupported versions. `T[]` is an ordered array, `?` permits JSON null, `hash` is lowercase 64-digit SHA-256 hex. UTF-8 strings use ordinal comparison. Output order is image, token, code and site as applicable. Paths in a report are relative to its workspace. A native site uses an uppercase eight-digit RVA prefixed with `0x`. Array order in a behavioral witness (e.g. delegate order) is significant.

| File and record | Required fields and constraints |
|---|---|
| Candidate list (`--candidates FILE`) | `schemaVersion`, `items: Candidate[]` (at least one). Each method key occurs once. |
| Candidate | `method: string` (KEY), `code: string` (replacement body or declaration). |
| `script-identity-map.json` root | `schemaVersion`, `scripts: Script[]`. One entry per source-declared script type with proven script base ancestry. No generated closures. |
| Script | `assembly: string` (image name), `namespace: string` (empty for global), `typeName: string` (metadata name, nested names joined by `+`), `deterministicGuid: string` (32 lowercase hex digits), `fileId11500000: integer` (exactly 11500000). |
| `parity-config.json` root | `schemaVersion`. Optional fields `includeDebug: bool`, `checkFloatMultiplicity: bool` and `extraGameCalls: bool` default false. `stringCalls`, `criticalCalls`, `logCalls`, `debugMethods`, `vectorConsumers` and `shimAssemblies` are optional string arrays defaulting to empty. |
| `parity-baseline.json` root | `schemaVersion`, `input: Input`, `policyHash: hash`, `findings: BaselineEntry[]`. |
| Input | `binarySha256: hash`, `metadataSha256: hash`, `referencesSha256: hash`. The last hash covers role, assembly identity and content digest for all reference and dummy inputs in ordinal order. |
| BaselineEntry | `method: string` (KEY or image-scoped TypeDef token for a type finding), `code: string` (catalog ID), `fingerprint: hash`, and optional `reason: string?`. Each fingerprint occurs once. A reason string must contain a non-whitespace character. Triage matches the method, code, and fingerprint. |
| `needs-review.json` root | `schemaVersion`, `input: Input`, `policyHash: hash`, `scope: string` (`all`, `assemblies:` plus sorted comma-separated escaped image names, or KEY; append `;method:KEY` for a method within selected images), `checked: integer`, `passed: integer`, `items: Review[]`. Counts are distinct selected native MethodDefs, including generated and declaration-only methods. `checked` includes abstentions. |
| Review | `method: string` (scoped token as above), `reason: string` (`draft`, `unknown`, `unpaired`, `compile` or `parity`), `attempts: integer` (0–3), `draft: string?`, `diagnostics: string[]` (compiler IDs and messages), `findings: Finding[]`, `unresolved: string[]` (specific obligations). One entry per failing subject. |
| Finding | `code: string`, `severity: string` (`HIGH`, `MEDIUM` or `LOW`), `site: string?` (native RVA), `expected: string`, `actual: string`, `fingerprint: hash`, `baselined: bool`. |

Derive the script GUID from the first 16 bytes of SHA-256 over the UTF-8 strings `cpp2cs.script.v1`, assembly, namespace and typeName joined by NUL. Reject duplicate GUIDs for distinct tuples. This creates a stable exporter identity independent of temporary paths, native addresses and member tokens. The file ID is the external script object convention. Consumers own asset bindings.

Selectors in config are exact canonical managed signatures of the form `Image.dll!Namespace.Type::Method(ParamType,...)->ReturnType`, including generic arity and by-ref markers as displayed by `inspect`. `shimAssemblies` holds exact image names. Apply default string-call checks to methods with one string formal, and config selectors to proven string slots on additional methods. Critical mutations come from a proven same-method base call or known public engine mutation signatures plus `criticalCalls`. Infer log sinks from public diagnostic signatures, debug code from public callbacks and vector lanes from typed getter results. Extend these with `logCalls`, `debugMethods` or `vectorConsumers` only when requested. Identify runtime helpers from local instruction/dataflow evidence. No built-in application name lists, name regexes or fallback helper addresses. A selector enables analysis and cannot supply missing ABI evidence.

Use SHA-256 over canonical UTF-8 JSON tuples (compact, fixed field order, sorted sets) for composite hashes. `policyHash` covers tool/rule revision, resolved config and effective switches. Fingerprint the subject, code, stable semantic site (callee/slot/predicate arm or field), normalized expected and actual facts. Drop RVAs, IL offsets, temporary paths and generated ordinals from fingerprint detail. Keep meaningful counts, signs, widths and order. Compare baselines only for matching input and policy, label matching findings as known, and report new and resolved counts for the selected scope. Baselines support triage. Known findings still appear in review and block verified publication. Write baselines only after a complete whole-scope comparison, including a completed comparison with parity findings.

### SQLite model-response cache

One table `responses`, schema revision `PRAGMA user_version = 1`. Columns are `key BLOB PRIMARY KEY NOT NULL CHECK(length(key)=32)` and `response TEXT NOT NULL`, both required. The value is the raw candidate text for the exact request. Hash a canonical tuple of tool/IR/rules/prompt revisions, Input, effective policy, native method identity and slice digest, declaration/reference context, provider adapter digest, model and generation settings, and the **ordered full request** (including previous candidate and repair evidence). Changes to a dependency, prompt or model miss the cache. Hash the selected adapter bytes and sibling DLLs regardless of extension case. Include public provider metadata (name, endpoint without credentials or query, default model) when available. Unversioned deployment aliases share keys until another key input changes. Supply a versioned model ID to distinguish revisions.

Look up before each call, perform network work outside transactions, then insert-or-ignore the complete response in one short transaction and use the stored winner. A single SQLite writer and short reads suffice. Require a nonempty response with `ChatFinishReason.Stop`. Truncated, filtered, incomplete, failed or cancelled requests leave no row. Close the provider before publishing verified output. Every hit goes through compilation and parity again. The database contains recovered text and stays in the user's workspace.

## Binary and metadata reader

Keep three platform seams. `IBinaryImage` maps a virtual address or RVA to bounded file-backed bytes and permissions, resolves relocated pointers, and supplies owned executable fragments. `INativeDisassembler` decodes at an address into typed operations with input/output widths, flag effects and successor targets. `IAbiLowering` binds a native call/return to a managed signature, receiver, hidden arguments and result location. The CFG builder consumes normalized operations and edges. The emitter and parity engine consume managed identities and contract facts. ELF segment mapping and relocations, ARM64 instructions and SysV/AAPCS64 argument classification belong behind the corresponding seams. PE unwind ownership stays in the PE reader.

### File layout

Use a read-only mapping for each native file. Keep its lifetime longer than any borrowed span. `Il2CppMetadataReader` targets roughly 400 lines for table views and index access. Registration discovery, CIL, and instruction analysis have separate owners. Read little-endian integers at explicit offsets. Check multiply/add overflow, byte extents, row divisibility, index ranges and string bounds before slicing. This matters when two plausible strides divide a table or a pointer lands in a zero-filled section tail.

`global-metadata.dat` begins with `0xFAB11BAF` at 0 and a 32-bit version at 4. For v27–v31, the prefix starting at 8 comprises **60 little-endian uint32 words**, i.e. 30 offset/byte-size pairs. Treat this as a prefix. Use the selected layout and the first payload offset to bound the actual header. Sizes are bytes. Do not assume the entire header is 248 bytes. These offsets address the first word of each pair.

| Table | Header offset | Row or lookup |
|---|---:|---|
| String literals / literal data | `0x08` / `0x10` | 8-byte rows (length, data index) and a byte blob |
| Metadata strings | `0x18` | NUL-terminated UTF-8 within the heap |
| Methods | `0x30` | 32 bytes for v27–29 layout, 36 for v31 layout |
| Parameters / generic parameters | `0x58` / `0x68` | 12 / 16 bytes |
| Vtable methods | `0x90` | 4-byte encoded entries. Use each type's vtable start/count. |
| Type definitions / images | `0xA0` / `0xA8` | 88 / 40 bytes |

For a v27–v31 method row of stride `s`, name index, declaring type and return type are the first three int32 fields. Read parameter start at `s-20`, generic container at `s-16`, token at `s-12` and four uint16 values (flags, implementation flags, slot, parameter count) at `s-8`. This preserves the v31 extra word ahead of the tail. Validate token kind/RID, owning type's method interval, parameter ranges, image/type runs and heap names together. Allow defined negative sentinels for absent indexes. Validate type starts/counts in the same way. A version family selects candidate layouts. Subversions can share a header integer. Use structurally unique candidates for minor variants, including any intermediate version in range. Return an unsupported-layout diagnostic on no match or ambiguity. The brief establishes the 27/29/31 layouts and provides no independent 28/30 stride specification. The release gate requires evidence for every layout advertised.

#### Metadata v39

The 380-byte header contains 31 triples of 32-bit values after the magic and version: offset, byte size and count. The sections follow the v31 order. Allow padding between sections. For each fixed-stride table, require `size == count * stride`. The string heaps count strings, not bytes.

Type definition, generic container and parameter indexes use the count of the corresponding table. Use one byte through 255 rows, two through 65,535 and four above that. All bits set means −1. Infer the runtime type index width from all tables that use it. Check the result against the registered runtime type count. If all these tables are empty, the width is unknown.

- String literal rows contain 4-byte offsets. Subtract adjacent offsets to get each byte length. The last offset marks the end of the blob.
- Method rows use 20 bytes plus one index of each width. Read the return parameter token after the return type. Clear the native `0x8000` bit in the implementation flags.
- Type definitions omit `elementTypeIndex`. For enums, `parentIndex` gives the underlying type. Use the core library's `System.Enum` as the base. For other types, the element is the type itself. Nested type indexes still use four bytes.
- In the type bitfield, bit 11 selects default class size. Bits 12–15 give the specified packing code. Bit 16 marks a by-ref-like type.
- Image rows use 32 bytes plus two type definition indexes. Assembly rows use 68 bytes. A module token at offset 8 moves the reference range to offset 12 and the assembly name data to offset 20.

#### Metadata v108

Unity 6.6 uses a 500-byte header with 41 offset, byte size and count triples. Section 20 holds inline array lengths. It moves the old sections 20–30 to 21–31. Images, assemblies, attribute data and attribute ranges are now sections 21, 22, 25 and 26. The reader maps these sections back to their v39 table numbers when it reads the header.

Use the v39 width and sentinel rules for 17 index types. Derive 13 widths from section counts. Both interface starts use the interface offset count, not the interface count. The default value data count is a byte count. The generic method index uses the sum of the three method spec counts. The adjustor thunk index uses the count of section 36.

Infer the runtime type and generic instance widths from all rows that use them. Check both against the metadata registration. Check the possible method pointer and invoker width pairs against sections 35–37. The pair can be ambiguous when section 37 is empty. Decode function rows only after the code registration supplies both counts.

- Type rows use compact starts except for the four-byte vtable start. Nested and exported type entries remain four bytes. Bit 17 marks an inline array. Packing and default size use the v39 bits.
- A generic container stores a four-byte owner, a two-byte argument count, a one-byte method flag and a compact generic parameter start. Property and event accessors use the method index width.
- An image row uses 44 bytes plus three type definition indexes and one method index. The method index gives the entry point. The last type definition index gives the static constructor start.
- Sections 32–34 form one method spec array. They supply class arguments only, method arguments only, then both. Sections 35 and 36 store generic functions without and with adjustor thunks.
- Sections 37–40 store invoker indexes, 12-byte RGCTX ranges, five-byte RGCTX values and static constructor type indexes. Each RGCTX value has a one-byte kind and four bytes of data.

### Registration discovery without symbols

For v108, the 112-byte metadata registration starts 48 bytes before the field offset count. Its seven count and pointer pairs identify generic classes, generic instances, runtime types, field offsets, type sizes, metadata usages and always-initialized usages. Store the type size table pointer at offset 72. The older layouts store it at offset 104.

The v108 code registration is 136 bytes. Relative to the module count, read the generic method pointer count at −104, the adjustor thunk pointer at −88 and the invoker count at −80. Validate each spec, function, invoker and thunk index. Size the thunk array from the highest referenced index. The 88-byte module retains the same name and method pointer prefix. Use the module and alias rules in steps 2 and 5 below.

For v27–v31 and v39:

1. For each aligned type-count hit in readable `.rdata` or `.data`, view 14 uint64 words at `hit - 0x50`. Words 10 and 12 must both equal the TypeDef count (field-offset and type-size tables in the candidate prefix). Validate each of the seven count/pointer pairs against mapped section extents and its table element size. Permit a null table only for zero count. Words 2/3 give generic instantiations, 4/5 generic method functions, 6/7 types and 8/9 method specs. Validate sampled or referenced rows against the metadata indexes before accepting a unique MetadataRegistration. An address within the preferred image-base range alone proves nothing.
2. Find an aligned 64-bit image count in those sections. At `hit+8` dereference the module pointer array. Each module begins with name pointer, method pointer count and method pointer array. Require bounded terminated DLL names matching the metadata images and valid arrays for their counts. Match by image identity. For an ordinary MethodDef use `(token & 0x00FFFFFF)-1` in its module array. A zero pointer can represent a declaration, generic sharing or missing code. Use flags and registration evidence to distinguish them.
3. Decode generic method function rows as signed spec index and function index, then invoker index (12 bytes) with an optional adjustor-thunk index (16 bytes). Trailing `-1` thunk indexes in consecutive candidate rows or coherent monotonic thunk runs support the 16-byte layout. Validate both interpretations across the table, index domains and referenced function entries. Trailing bytes and plausible first rows alone cannot choose a stride.
4. Relative to the **codeGenModulesCount hit**, probe the count/pointer pair at **`-88` and `-104` bytes**. Let `highest` be the maximum referenced nonnegative function index. Require `0 <= highest < count <= 2,000,000`, a readable `8*count` byte array and executable targets for used entries. A small, valid-looking interop array often fails the highest-index test. Choose a unique validated combination of registration, row stride and table. Report ambiguous candidates. With zero referenced entries no generic target is required or inferred.
5. Store a set of managed identities per address. Generic function rows connect a spec to a shared function. A call site's decoded MethodInfo supplies the instantiation. Never select the first address alias to establish a closed generic argument.

### Usage slots and runtime types

For a referenced eight-byte global slot accept the pre-initialization encoding only when `raw >> 32 == 0` and `(raw & 1) == 1`. Compute `kind = (raw >> 29) & 7` and `index = (raw & 0x1FFFFFFE) >> 1`.

For v108, normalize usage kinds before resolving slots, vtable entries and attribute constructors. Kind 1 stays 1. Raw kinds 2–6 map to 3–7. Raw 0 and 7 are invalid. Unity removed the separate type handle kind. The table uses the normalized kinds.

| Kind | Resolution |
|---|---|
| 3, MethodDef | Index the method definition table and resolve declaring type, image, signature and token. |
| 5, StringLiteral | For v27–v31, read the length and data offset at `8*index`. For v39 and v108, read the two adjacent offsets at `4*index`. Decode exactly that many bytes from the literal blob as UTF-8, including any embedded NUL. |
| 6, MethodSpec | For v108, use the combined method spec array. For earlier layouts, at registration table row `12*index` read three int32 values (method definition, class instantiation, method instantiation). An absent instantiation uses the negative sentinel. For each present instantiation dereference its entry in `genericInsts`, read argc at 0 and the type-pointer array at +8. Recursively resolve class/value type (0x12/0x11), generic instance (0x15), arrays (including SZARRAY 0x1D) and VAR/MVAR (0x13/0x1E). Preserve generic argument order. |

Bound recursive type walks by visited descriptors. Record unrecognized kind, invalid index or unresolved type as unknown at its use site. Never reinterpret an initialized pointer as an encoded string.

### Native method extents and exception evidence

Read the PE exception directory (`.pdata`) as 12-byte triples of uint32 BeginRVA, EndRVA and UnwindRVA. Validate half-open executable ranges. Accept AMD64 UNWIND_INFO versions 1 and 2. Version 2 includes epilog descriptors in the unwind-code slot count. In UNWIND_INFO the flags are the first byte shifted right three bits. If `flags & 4` (`UNW_FLAG_CHAININFO`), skip the header and aligned unwind-code array at `4 + 2*((CountOfCodes+1) & ~1)` to read the embedded parent triple. Follow parents to the root, detecting cycles and invalid ranges. Keep the root and each discontiguous child as separate half-open intervals. Decoding the min-to-max envelope would absorb other functions.

Index entry addresses from all images for boundaries and call targets. Trace only requested methods in the selected images and queried runtime exports. Reuse the physical trace when methods share an entry. Keep method signatures and contracts separate. Start from the registered method entry. For overloads or generated siblings with a partial disassembly, require its actual branch targets to land in the candidate's owned intervals and corroborate with the entry/identity. A target in the interior of a unique fragment can distinguish siblings. Shared addresses keep their aliases. Leaf functions may have no unwind record. Decode reachable instructions from entry only within executable bounds, stopping at proven returns/tail calls or another known entry. Unknown boundaries leave an incomplete extent.

Unwind chains establish physical ownership. For Windows PE64 images, `PeUnwind` decodes `__C_specific_handler` scope tables and MSVC FH4 (`__CxxFrameHandler4`) `FuncInfo4` tables (`IPtoStateMap4`, `TryBlockMap4` and `HandlerMap4`). `slice` traces each catch funclet to resolve managed `TypeInfo*` catch filter types, bare `catch` (`System.Object`), continuation RVAs and proven catch-body calls while distinguishing IL2CPP `finally` rethrow lowerings. Other unknown handlers remain opaque and suppress forward-only facts across the handler.

## Enriched IR and Win64 lowering

For a Win64 P/Invoke wrapper, cpp2cs reads the stack arguments that the wrapper passes to the resolver in RCX. It validates the two StringViews and follows the resolver result to the indirect call or jump. The module name uses UTF-16 and the entry point uses a narrow string. A proven store or recognized storage helper establishes `SetLastError`. Track the saved error through the MSVC TLS vector or a `TlsGetValue` result. Match Windows imports by IAT slot, including a direct call to an import thunk. An incomplete path leaves that field unresolved.

`inspect` and `slice` display the recovered import. `scaffold` writes the corresponding `DllImport` declaration. A supplied declaration can fill a gap in native evidence. Conflicts are reported on the method key and block verification. `dummy` writes the `ImplMap` row and shares a `ModuleRef` row for imports with the same module name. For an unresolved external P/Invoke, `dummy` emits the declaration stub (matching `scaffold`) and records the method key in `unresolved-pinvokes.json` and stdout.

Decode with Iced from owned entry points. Split at branch targets, conditional fallthrough, dispatch arms and terminators. Link known tail calls as calls with no fallthrough. Propagate register families, memory origin (field chain, stack, literal or unknown), scalar width, XMM lanes, flags and SSA-like value identities over the CFG. At a join keep a single fact only when all incoming paths prove it, or retain explicitly arm-tagged alternatives. A call invalidates volatile registers and flags per ABI. Preserve RVAs and unknown effects. Render the same blocks and facts in `slice` and the model prompt.

**Switches.** For the MSVC image-relative form, find a 32-bit indexed load from readable `.rdata` at scale four and the dependent indirect jump within six instructions. Trace the image-base addition. Look back up to twelve instructions for a dominating unsigned range check and optional index subtraction/LEA giving the low case. Read `maxIndex+1` uint32 RVAs, group labels by validated target, and retain the out-of-range default. Only add edges to owned instruction boundaries. A table-like constant without a proved bound or base stays unresolved.

For a normalized positive base and 32-bit `test` mask from `0xFFFF0000` through `0xFFFFFFFE`, require 1–4 set bits in the 32-bit complement. With a proved zero/nonzero branch or setcc, enumerate all submasks (including zero) of that complement and add the base. Honor an adjacent proved single-value exclusion and the actual branch polarity. For `bt`, trace an immediate 64-bit mask, the index normalization, a dominating unsigned upper bound 1–63 and the carry-flag consumer. Take only set bits up to that bound and restore the base. Kill the match on clobbers. In both forms retain case-to-target associations, including default.

**Floats and lanes.** Derive width from opcode and operand. Read little-endian four bytes for `movss/addss` and eight for `movsd/addsd`. Preserve bits as well as interpreted values. A double 1.0 has a zero low dword. For a typed `Single` field, reinterpret a 32-bit immediate store as IEEE-754. For integer and enum fields apply declared sign and width. Split a proven packed pair into two 32-bit lanes only when the destination layout supports it. Track each `shufps` output from its immediate selector and operand provenance. In a returned 12-byte Vector3, a scalar load at 0 or 8 yields x or z. An eight-byte load at 0 followed by `shufps xmm0,xmm0,55h` broadcasts lane 1 (y). Ambiguous spills, clobbers or multiple components consumed invalidate the single-axis assertion.

**Call frames.** Classify IL2CPP's generated native function signature, including receiver and any trailing runtime MethodInfo argument. Win64 physical positions 0–3 use RCX, RDX, R8, R9 for integer/pointer values and XMM0–3 at the **same positions** for scalar floats. At the caller just before `call`, position `k >= 4` lives at `[rsp+0x20+8*(k-4)]`. On callee entry the return address adds 8 to that displacement. Normalize stack adjustments before binding a store. A normal instance receiver occupies slot 0. For an indirect aggregate return such as Vector3 or a 24-byte struct, the hidden buffer in RCX shifts the receiver and all explicit parameters one position right. The result address returns in RAX. A plain eligible eight-byte struct returns in RAX. Classify from concrete layout and signature. Unknown external layout makes dependent slots unknown.

For an integer `lea`, require a known integer for each base and index register. Apply the scale and displacement before truncation. Honor the address size and the destination width. Keep stack addresses and RIP-relative references separate. Only usage kind 5 supplies a string literal. Kind 2 supplies a type handle.

**Interface calls.** Build a zero-based table per declaring interface in ECMA TypeDef.MethodList order, counting non-static virtual methods and retaining overload signatures. Cross-check explicit implementations, inherited interface identity and metadata slots. Match an unregistered helper target with live slot/interface/receiver writes in the calling block. Ordinary invokers bind RCX=slot, RDX=interface type, R8=receiver, then managed args. For `sret` bind RCX=buffer, RDX=slot, R8=type, R9=receiver. Reject inconsistent receiver, layout, or slot range.

**Virtual calls.** A 64-bit VirtualInvokeData pair holds the function at +0 and MethodInfo at +8 with stride 16. Treat `0x138` as an observed candidate Il2CppClass vtable base. Calibrate from a known metadata slot and independently identified member load: `base = displacement - memberOffset - 16*knownSlot`. Require alignment and consistent witnesses before resolving unknown slots. Compute `slot = (displacement-base-memberOffset)/16` exactly. Run a forward must-analysis, joining receiver classes only to a proved common base and connecting switch arms by CFG edges. At direct-memory or register-indirect calls require the pointer, its same-owner/same-slot MethodInfo and compatible live receiver simultaneously. Use metadata slots and reference signatures, including overloads. Permit a reconstructed base-class table only along an interface-free chain with proven inherited slots. Otherwise abstain.

**Runtime evidence.** Resolve fields by native registration offset, storage kind and declaring type. Do not use a dummy row number as a native row number. A dummy field-offset annotation can confirm an instance offset but cannot override it. Do not resolve a zero instance offset on a reference type or open generic type.

Identify a write barrier from the exported store. If the export passes the field address and value to a store followed by a tail jump, that jump identifies the mark routine. A setter can store the value itself and forward the same address to that routine. Only accept an inline card mark when the exported path uses the same table and marking operation. An unanchored bitmap update is still a user memory write.

A flag test and a shared call identify an initialization candidate, not the effects of the helper. Retain the cold calls until the helper is proven. For a tagged-slot diamond with a known runtime metadata initializer, remove only the comparison and conditional jump. Preserve register saves between them. A decoded post-call `int3` or `ud2` completes that physical path, not its semantic proof. Keep an unidentified cold fault open. A leaf indirect tail needs a named destination outside its method; a stack adjustment alone does not establish one. A type-slot resolver can be internal. For a kind-2 tagged slot, prove the resolved fast path, the masked array index, the registered type table, and the store back to the input slot. A dispatch on tag bits with unchecked calls on its slow path is not this proof. A generic exception-raising export does not identify the exception type. An unsigned vector bounds guard must compare the same index and array used by the live access. Require a proven core-library index exception on the cold path. Check the dedicated throw target or the constructor inputs before projecting a cold null fault.

**Guards and aggregation.** Preserve the raw CFG. Mark a cold null-fault edge transparent only with a tested receiver and a dedicated non-returning runtime throw path. Project proven metadata and class initialization before binding call arguments. Check volatile registers and flags along all paths to the first call or return. A partial write cannot establish a full register. At a join, keep a register as possibly clobbered if any path leaves it so. Stop the analysis above 256 blocks. For class initialization, require a class slot, a zero test at offset 224 or 228, an optional preceding class flag test, the same class at the runtime helper and a common continuation. Retain intervening user instructions. For a null trap, check that the live path uses the tested pointer for the first dereference or as a bound call receiver. Keep the trap origin for null fallthrough checks. Keep user null checks, explicit cctors, calls and observable exceptions. Work on the projected CFG for user branch counts, arm alignment and delegate order.

**MethodContract.** For each MethodDef retain image, declaring type, generic arity, substituted signature, token, extent/fragment completeness and generated-owner relation. Extract typed reads/writes with receiver and order, calls and their argument-slot witnesses, generic arguments, indirect targets, literal bits/counts, predicates and truth arms, state transitions, delegate bindings, return facts, exception obligations and unresolved effects. Associate each fact with a block/site and proof status. A CIL contract uses the same vocabulary and IL offsets. A missing fact is actionable when the relevant side has enough evidence to establish absence. Unknown evidence is a coverage gap. Keep an owner aggregate for completeness alongside independent overload, `MoveNext`, `<>c`, display-class lambda and local-function bodies. A fact found in a sibling cannot satisfy a uniquely paired body.

## Scaffold and tiered code generation

For v29–v31, v39 and v108 metadata, read each attribute range in its image. Use the constructor index, typed fixed arguments and named fields or properties to write the ECMA-335 custom attribute. For earlier layouts with code-based attributes, require supplied declaration evidence.

In v108, decode each constructor as an `EncodedMethodIndex`. A MethodDef identifies a constructor directly. A MethodRef selects a method spec. For a generic attribute, emit a member reference on the constructed type and use its class arguments to decode values. An inherited named argument identifies its declaring type by runtime `TypeIndex`, not by type definition index. Check the base chain before using its member index.

Join native definitions with dummy ECMA-335 metadata by image, enclosing type chain, metadata name and member signature. Check token annotations when present. Reject ambiguous matches. Use the managed handle only to read that DLL. Keep native keys in the report and omit dummy annotations from source. Read base types, layout, constants, field order, attributes, ImplMap/PInvoke flags, property/event semantics, generic constraints, parameter modifiers and defaults. Derive virtual/override/abstract/sealed from Virtual/NewSlot/Final and the base declaration. Preserve enum values, delegate shapes, visibility and serialized field names. Escape reserved keywords and the restricted contextual type names `file`, `required`, `scoped` and `extension`. Leave ordinary type names unescaped so Unity can bind scripts. In accessors, distinguish an explicit `@field` from the implicit C# 14 backing field. Carry legal attributes from the declared reference set. Resolve inaccessible native-inlined private field accesses through an evidenced accessible member or leave the body in review. Roslyn must compile the complete declaration set for scaffold success.

Concrete unresolved bodies get a throwing placeholder tracked by original method key. Constructors need a legal initializer, out/ref signatures must compile, and extern/abstract members retain their declaration semantics. If required declaration data are unavailable, identify the missing evidence and fail the scaffold rather than inventing a base call or external API. For a throwing constructor stub with no accessible parameterless base constructor, emit a typed throwing base argument so the placeholder cannot execute a guessed base call. Placeholders compose a working assembly and can never discharge a body obligation, including on a later standalone verify. Check the emitted CIL and native contract again on every verify.

Apply the first **proved** Tier-0 shape below. Project out only proven runtime scaffolding. Eligibility depends on full coverage of observable operations and subsequent CIL parity.

| Class | Deterministic result |
|---|---|
| T0a | Abstract, interface declaration or extern without managed body. Require metadata flags/ImplMap. A missing RVA alone is insufficient. |
| T0b | Compiler-generated iterator/async/closure plumbing such as Dispose, Reset, SetStateMachine or closure constructor. Regenerate via the recovered parent, then pair and check the generated CIL. Until the parent compiles with the corresponding child, both remain pending. |
| T0c | A proved single constant return of a non-default scalar (including 8-bit boolean immediates), enum or literal, emitted at its exact type and width. This design assigns the unused T0c label to the constant-return capability. The census gave it no separate count. |
| T0d | A genuinely empty void body (`ret` or `ret 0` with no `out` parameters) or a proved default return (`0`, `0f`, `0d`, `false`, `null`) after transparent guards. Require the right return register/value, reachable exit and absence of other effects. |
| T0e | Typed instance and static field/backing-property getters and setters (all primitive widths, enums and references with verified GC write barriers), negated bool getters, and single-block proven field comparisons (preserving signed/unsigned semantics, raw null checks via `is null`/`is not null` for overloaded equality types, and NaN-safe float comparisons). Preserve accessor visibility, storage identity and layout. |
| T0f | Straight-line instance/static constructors with proven defaults, shadow-space saves, write-barrier stores and direct/tail-call `base(...)`/`this(...)` chaining with a parameterless base call for pre-`base` defaults. For a custom base, emit constants as field initializers only when one instance constructor owns them. Do not move these writes past the base call. Leave them open when filling stubs would require changing a field declaration. A parameterless class constructor can omit the native call to `System.Object::.ctor()`. Require typed constants on the entry receiver and a matching write barrier for each string literal. Reject unknown effects. Standard C# compiler-generated event `add_`/`remove_` CAS loops (`Delegate.Combine`/`Delegate.Remove` + `lock cmpxchg` helper) require the same backing address, replacement, comparand and returned reference on every retry. Explicit `Interlocked.CompareExchange` loops compare references with `System.Object.ReferenceEquals`. A string-to-delegate registration table qualifies only if all keys, targets, captures and order are resolved. Otherwise draft the whole table. |
| T0g | Zero user branches (excluding proven `[null-trap]` receiver dereference guards) and straight-line 1–3 call forwarders (ordinary methods, properties, events and tail calls) or multi-field setters. Compose typed expressions, calls and assignments in evaluation order. For an Int32 return, accept a single 32-bit LEA on known argument registers or two ordered Int32 field reads combined in EAX. Preserve the low 32 bits with `unchecked`. Abstain on any ambiguity, unsealed virtual or side-effecting reorder. |
| T0h | At most two user branches, at most 18 normalized operations, no back edge. Reconstruct a proven diamond, early return, short circuit or conditional expression with complete joins. |

Count operations in the projected typed IR before source rendering. The structural census of 60,043 methods estimated roughly **55%–73%** Tier-0 eligibility including declaration-only and regenerated methods. It did not measure this tool's verified-body rate. Report declarations, regenerated plumbing, verified concrete bodies and open drafts separately, with denominators. The offline output includes full compilable skeletons and enriched pseudo-C# for the rest.

Offline Tier 1 tries the Tier-0 emitters first. On Win64 it extends straight-line evaluation to six calls and 80 instructions. For structured methods, require a complete extent without an opaque handler. Limit the projected graph to 32 blocks, 160 instructions, 12 non-barrier calls and six user branches. Join all returns at a synthetic exit. Intersect successor post-dominator sets in reverse topological order. Use the nearest common post-dominator as the join. Reject cycles, cross-arm jumps and incomplete block coverage.

| Class | Offline Tier-1 result |
|---|---|
| T1a | Early returns, including guards that share a return epilogue. |
| T1b | Short-circuit or conditional value returns. |
| T1c | One-sided conditionals and two-sided diamonds. |
| T1d | A guarded cache write followed by a reference return. |
| T1e | A bounded table, bitmask or integer case chain. |

Evaluate each arm with a copy of the incoming registers and stack. Preserve field reads before effects. Require balanced saves and matching barriers. At joins, retain common values and assign different live values to typed locals in each arm. Keep raw reference comparisons separate from calls to overloaded equality operators. Preserve the unordered outcome of floating-point comparisons. Resolve generic method arguments from the selected native specialization.

Model-assisted Tier 2 includes loops, state machines and closures. For `MoveNext` slice state dispatch, current/awaiter storage, suspensions and captured receiver with the parent. Supply call and field identities for `<>c` callbacks. Generate source-level `yield`, `await` or lambdas in the owner when justified. Keep unresolved or unowned blocks visible in a draft and carry their evidence gaps into review.

## Compilation, comparison and repair

1. Build one deterministic `CSharpCompilation` snapshot per target assembly in dependency order. Reuse immutable reference metadata, parse/compilation options and one syntax tree per top-level type (plus any additional `.cs` files such as split `partial class` companions in the assembly's source directory during source-mode `verify` and offline `lift --fill-stubs`). Match each placeholder to the metadata signature, including parameter names and generic arity. Preserve comments. Regenerate only the selected declarations in a mixed partial file for expression checks. Report compilation errors in the proof assembly. Both offline tiers require a proved body for each changed method. Map compiler errors in the generated proof or source to the enclosing method. Remove the failing candidate and emit again. Compare typed local signatures and CIL instructions. A compile failure, parity finding, open evidence item or family obligation prevents acceptance. A matched scalar, empty body or exact CIL expression can discharge the corresponding native facts. Reject unresolved calls, memory accesses, incomplete extents, family obligations and parity findings. Keep a proved body when only assembly declaration checks remain. Report those checks and block publication. Repeat compilation and parity checks until the accepted set stops changing. Supply reference/dummy metadata for unresolved build-time dependency cycles and recheck the final signatures against the emitted peer assemblies. A failure to link blocks publication.
2. Decode native slices and obtain model responses concurrently at method granularity. Each assembly has one owner for accepting edits. Workers can check speculative snapshots independently. To accept an edit, apply it to the **current** type tree, recompile and verify affected methods and generated children. Recheck dependent callers/assemblies when the declaration or inlining evidence changed. Serializing acceptance avoids losing two edits to the same class. Use a fresh stream and reader per emission. For deterministic bulk lifts, propose edits in one snapshot per assembly, emit once and compare individual contracts. Retry failing groups separately so a broken candidate cannot discard successful siblings.
3. Replace the edited tree with `CSharpCompilation.ReplaceSyntaxTree`. `Emit` writes the entire candidate assembly to a `MemoryStream`. It does not emit a per-method PE patch. Rewind, open `PEReader`, get the `MetadataReader` and `GetMethodBody(rva)`, then decode signatures, locals, branches, exception sections, stack values and tokens via `ISignatureTypeProvider`. Never load candidate DLLs for execution. Retain the prior accepted snapshot after a failed candidate.
4. Match ordinary overloads by image, enclosing type, method name/arity, parameter types and ref modes, and return type. Resolve interfaces and explicit implementations from metadata. Pair generated bodies as below. Run the listed comparisons and verify obligations. A gate can succeed only when facts on all required paths are accounted for. Always compile and recheck the final whole published snapshot with its actual dependency DLLs.
5. On the first model request send only the selected declaration or generated family, permitted type/member signatures, enriched CFG slice, ABI/literal/slot witnesses, unknowns and required MethodContract facts. Request one replacement body or owner declaration. For a repair append the last candidate, exact Roslyn diagnostic IDs and local spans, or failed invariant IDs with expected/actual facts, native/IL sites and predicate arms. Keep the unresolved obligations in view. Request the smallest correction within the same scope. Never send the full binary, cache or unrelated source. Reject edits outside the selected declaration/family.
6. Stop on a passing comparison, unchanged candidate with identical failures, irreducible missing evidence, or exhaustion of 2–3 **total** calls. Cached attempts obey the same bound. Keep the last compilable accepted source or scaffold, save the unresolved draft and reasons in `needs-review.json`, and return exit 2. A final failed edit never replaces a working assembly. An unavailable provider is an operational failure.

### Inlining and generated bodies

Build a bounded **CIL-side evidence closure** so an inlined native helper can match the original CIL call. Include copied struct fields, constructor chains and restoration-private split helpers absent from the original metadata. Follow direct resolved callees through depth 3 with instruction limits 60, 45 and 35 at depths 1, 2 and 3. When the callee is absent from the native call evidence use 120, 90 and 75. Allow up to 160 for a same-type direct helper. Accessors have no instruction-count cap but retain the depth and visited-body limits. Resolve substitutions per call. A cycle ends expansion. Expanded evidence can explain a missing direct read or callee. To establish order or a branch-specific value, require a witness on that path. Preserve each site's original receiver and body. Middleware side-effect reachability has its own depth-4 check in the catalog.

For `MoveNext`, lambdas and local functions, group by enclosing type and original owner signature. Use state-machine attributes or structural ownership plus signatures. Retain individual bodies within that family.

1. Pair reciprocal unique exact non-accessor callee sets, then reciprocal unique distinguishing non-accessor callees. Remove each accepted pair from its family.
2. Repeatedly match remaining siblings on one-to-one distinguishing witnesses: callee, property (accessor and backing-field aliases), user field, functional string, non-trivial float rounded to four decimals for pairing only, local-function name or parameter count. Require compatible kind/signature and consistent witnesses. Ignore compiler ordinals. If candidates tie, abstain.
3. For still-unpaired siblings, compare sorted argument-literal bags per callee and slot only with equal site counts and complete literal proof at every site. A bag mismatch can report a defect. Individual certification still requires body pairing. Alias captured fields across renamed display classes only when enclosing owner, scope and captured field identify a unique match.

Parse the primary source file before its partial files. Sort paths by the stem without the final `.cs` extension. Use a one-to-one lambda pairing within `<>c` to map the ordinals in static `<>9__*` delegate fields. Keep the field signature check. Do not infer a mapping from field order.

### Comparison evidence in policy cpp2cs.m4.13

- Match each native field ID against all constants compared with that receiver, field and type in CIL. Include branch and value comparisons. Require unique sites for order checks.
- Exclude exact `NotImplementedException` placeholders from overload comparisons. Keep their body obligations open.
- A direct Unity 6 `AwaitableAsyncMethodBuilder::Start` call explains the inlined `UnityEngine.Awaitable::set_CompletionThreadAffinity` and `System.Threading.Thread::get_CurrentThread` calls.

- For a scalar float comparison, keep four outcomes: less, equal, greater and unordered. Align the operands and the two exits before comparing outcome masks. Show the unordered path in the draft. Render `andps` or `andpd` as an absolute value only if every lane clears only the sign bit. For a direct scalar return, preserve the operand order of `minss` and `maxss`.
- A signed bitwise AND can produce a negative value. Compare a nonzero test with a positive test only when the operands match and the sign bit can survive.
- For repeated effects, require distinct sites in an acyclic flow. Check unavoidable calls against the direct CIL count. Abstain on a loop or an unexplained helper. For separate decoded cleanup regions, require matching factories and a chain of dominating interface calls. An identical invoker, interface and slot can confirm a repeated target after a spill. This evidence does not resolve missing arguments or certify the exception regions.
- Compare aligned Int32 arguments and ToString receivers only for matching sources in acyclic flow. Track unit offsets through moves and stack spills.
- For the optional extra call check, follow direct same-assembly helpers through two levels. Stop at cycles. For missing calls, also accept up to two same-assembly tail forwarders. Require one direct jump per body and identical argument types and return type. Match a nonvirtual or sealed field helper to the receiver, field type and access direction. Use the exported static field offset for chains that start at a static field. Match an external engine getter to its backing read on the same receiver.
- For a constant vector or quaternion getter, compare bounded native instructions. Allow a different local initialization flag and a relocated guard branch. Require the same data and helper targets. A return type alone does not establish an alias.

### Parity catalog

The inventory describes 73 invariants and enumerates **74 distinct reporting codes**. Keep all 74 IDs. This design groups 73 as semantic or metadata checks and keeps `ISIL_TRUNCATED_SIZE_GAP` as a separate completeness diagnostic. Preserve its identifier in baseline files. H, M and L below mean HIGH, MEDIUM and LOW. Debug/Gizmo/validation callbacks downgrade to L unless `includeDebug` is enabled. Severity sets triage priority. Every unresolved finding remains visible.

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
| `FIELD_MISSING` | H/M | A proven user field access vanishes. H for multiple fields, a stub of at most 20 IL bytes, or a lifecycle/guard field. |
| `FIELD_WRITE_MISSING` | H | A non-constructor bounded native method writes a user field (direct, RMW, coalesced or write-barrier store) and candidate CIL never writes it. |
| `FIELD_RMW_SIGN_MISMATCH` | H | A bounded non-opaque method applies a unique numeric read-modify-write direction (+= vs -=) to a field on native and the strictly opposite unique direction in candidate CIL. |
| `FIELD_MULTIPLICITY_MISMATCH` | H | Repeated foreign component/object dereferences collapse to one with no explained local reuse. |
| `BOOL_FIELD_WRITE_MISMATCH` | H | A bool store flips or a required true initializer disappears. |
| `INT_FIELD_WRITE_MISMATCH` | H | A determined integer/enum field store changes after width/sign normalization. |
| `FLOAT_FIELD_WRITE_MISMATCH` | H | A determined float store differs by more than 0.001 or a required nonzero initializer disappears. |
| `INLINED_FOREIGN_FIELD_READ_MISSING` | H | A field chain used as the receiver of a getter is replaced by another receiver. |
| `FLOAT_ZERO_GUARD_MISSING` | H/M | A proven field-versus-zero float guard is absent. H when it controls an observable effect, M for other proven guards. |
| `FLOAT_THRESHOLD_COMPARE_MISSING` | H | A pre-write non-trivial float or double threshold comparison on a mutated field disappears or moves after the write. |
| `FIELD_ID_COMPARE_MISSING` | H | A typed enum or ID field comparison against 2 through 0x0FFFFFFF loses its field/value pair. |

| Literals and math | Severity | Report when |
|---|---|---|
| `CONST_STRING_MISSING` | H | A functional literal is missing after classifying all proven sinks. |
| `LOG_STRING_MISSING` | L | A diagnostic-only literal, exception message or caller-path literal is missing. |
| `CONST_FLOAT_MISSING` | M | A non-trivial scalar literal is missing after sign-use normalization and relative tolerance 0.0001. |
| `CONST_FLOAT_MULTIPLICITY` | M | An opted-in compact math body uses a proven non-trivial literal fewer times. |
| `VECTOR_COMPONENT_MISMATCH` | H | A getter's single proven vector component differs. |
| `VECTOR_AXIS_COMPARE_MISMATCH` | H | Tracked Vector2/Vector3 axis comparisons swap components (.x/.y/.z) on the same source pair or strictly invert canonical comparison polarity on a single-comparison return or guard. |
| `DIV_OP_MISSING` | H | Native scalar division lacks matching float division, operator division or equivalent reciprocal multiply. |
| `ARITH_SIGN_MISMATCH` | H | Pure add becomes pure subtract or conversely in a compact method (up to 120 native operations and 80 IL instructions, no neg/rem). |
| `ARRAY_INDEX_OFFSET_MISMATCH` | H | Recovered CIL applies a constant +/-1 offset to an argument or field before indexing an array while native indexes directly, or vice versa. |
| `EDGE_GUARD_MISSING` | H | A pre-mutation snapshot guarding a transition/event is compared after mutation or the guard disappears. |

| Calls, delegates and ABI slots | Severity | Report when |
|---|---|---|
| `CALLEE_MISSING` | H/M | A direct, spec, interface or virtual call disappears after inlining checks. H for critical effects, stubs or a proven call count deficit. M for other omissions. |
| `EXTRA_CRITICAL_CALL` | H | A bounded native body with resolved callees has no counterpart to a fabricated base call, critical mutation, or opted-in same-assembly game call. |
| `OVERLOAD_PARITY` | H | An individually signature-matched overload lacks its own fields or calls despite aggregate coverage. |
| `DELEGATE_MISSING` | H | A bound MethodInfo target has no matching ldftn/ldvirtftn target or proved wrapper lambda. |
| `DELEGATE_INVOKE_MISSING` | H | A bounded native body invokes a proven delegate/event field (`method_ptr`/`invoke_impl` indirect call or tail jump) and candidate CIL never invokes that delegate field directly or through a called helper. |
| `DELEGATE_ORDER_MISMATCH` | H | Delegate registrations swap straight-line order or change the key-to-target binding. |
| `GENERIC_COMP_MISMATCH` | H | A closed generic component call uses a different proven type argument. |
| `UNITY_LIFECYCLE_OVERLOAD_MISMATCH` | H | A component lookup scope, parenting overload/default, or instantiate-with-parent overload changes. |
| `BUTTON_LISTENER_MISSING` | H | Lifecycle/event hookup omits an add-accessor, listener target or associated UI field. |
| `BOOL_ARG_INVERSION` | H | A proven literal on a single-bool parameter call flips. |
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
| `DISCARDED_QUERY_RETURN` | H | A single-site non-void query call (`Is*`/`Has*`/`Can*`/`Get*`, or `System.Boolean`-returning `Try*`) is immediately popped in candidate CIL while native consumes `AL`/`EAX`/`RAX`. |
| `SWITCH_INT_RETURN_MISSING` | H | A proven jump-table return immediate of at least 2 is absent from CIL return values. |
| `BITMASK_SWITCH_MISMATCH` | H | A decoded bitmask case of at least 2 disappears from the equivalent CIL dispatch. |
| `SWITCH_CASE_ID_MISSING` | H | A chain of at least four compare/jump case IDs of at least 100 loses a case. |
| `SWITCH_FIELD_WRITE_MISMATCH` | H | An isolated integer switch case writes a different set of instance fields than native, catching swapped sibling fields. |
| `BOOL_SHORTCIRCUIT_INVERSION` | H | Two non-negated bool calls change between conjunction and disjunction. |
| `BOOL_GUARD_POLARITY_MISMATCH` | H | A proved constant early exit flips ahead of a computed bool tail. |
| `BRANCH_CALL_POLARITY_MISMATCH` | H | A unique predicate controls a unique observable call on the opposite truth arm. |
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

A direct native call to a setter declared in `UnityEngine` or a `UnityEngine.*` assembly also matches a replacement that calls the setter through one helper. The helper must be nonvirtual and nongeneric. The helper and replacement method must have the same declaring type.

### Eight false-positive prevention rules

1. **Partial writes.** Kill stale family and stack-slot facts on byte/word writes, including setcc. A 32-bit GPR destination zero-extends on AMD64. Track exact slices or invalidate the full-value fact. Preserve the distinction between a boolean test and a comparison.
2. **Generic field offsets.** Reject placeholder instance offset zero for open generic reference layouts. Demand a concrete instantiation and layout before naming a field. A legitimate value-type field at offset zero needs independent layout proof.
3. **Runtime guards.** Contract only the proven cold-fault and class-init shapes described above. Compute branch counts, polarity, and delegate order on that projection. A familiar helper RVA cannot identify a guard.
4. **Arm alignment.** Pair repeated sites by dominating predicate and truth arm or unavoidable straight-line/post-dominating order. At joins require evidence on every predecessor. One unknown float/enum arm invalidates the joined claim. Physical block order can reverse.
5. **Float algebra.** Match subtraction of C with addition of −C using spare occurrences exactly once. Accept division by a known finite nonzero C and multiply by its matching reciprocal where width and observed precision support that optimization. Preserve surplus literals, signed zeros and unordered behavior when observable.
6. **Constructor defaults.** Omitted zero/false/null writes agree with CLR initialization. Report missing nonzero stores only on the entry receiver (or the declared static field for a static initializer). Account for base/delegating constructors. A store to a newly allocated child cannot establish a default on the parent.
7. **Shared addresses.** Retain all shared generic and overload aliases. Require a call-site MethodSpec to identify closed arguments. Account for the engine parent-property setter alias of the single-argument parenting method. Use arity and behavior to distinguish its other overloads.
8. **Diagnostic array reloads.** Follow the checked params-object-array sequence through allocation, covariance guard, element store, repeated literal load and final diagnostic sink (the observed pattern spans 18 instructions). Suppress the diagnostic-only occurrence from functional/truncated-string checks only with a complete use chain. A second functional use remains required.
