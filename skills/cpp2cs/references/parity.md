# Verify candidates, read reports, review rules and baselines

## Evidence and coverage

Run `verify --out work` with the original pair on existing source. Use `--assemblies DIR` for prebuilt candidates. Only a clean whole-selection source check can publish `work/verified`. Match `candidateAssemblies` to the checked DLLs by SHA-256. Record the scope and the `coverage` object. Count declaration-only methods separately. A partial comparison is not proof. A zero in `ruleComparisons` means no recorded comparison, not a pass. Policy `cpp2cs.m4.32` checks caller stores, AL exits, scalar data flow and UI effects. It matches explicit property storage, inlined getters, numbered delegate caches, constant loads, lambda literals, single-character replacements and graduated URP types. It retains `META_SERIALIZED_FIELD_ORDER` (HIGH). Check the relative order of shared Unity-serializable instance fields on MonoBehaviour, ScriptableObject and `[Serializable]` types. Static, readonly and `[NonSerialized]` fields do not count. Rebuild older baselines. The policy hash includes normalization revision 12.

Match sibling reads (`FIELD_IDENTITY_MISMATCH`) and stores on guarded exits (`GUARDED_FIELD_WRITE_MISMATCH`). Check comparator signs, inclusive and exclusive integer and floating-point bounds and indexed equality (`COMPARE_DIRECTION_MISMATCH`). Compare normalized arithmetic at matched uses (`ARITHMETIC_OP_MISMATCH`). Check the receiver and the matched use. For a selected bound, check the field, range and call inputs on the matched path. An unresolved join or call can prevent a comparison. Review the native path before changing a guard.

On Win64, compare nonzero thresholds and unary negation at matched effects. Check lost or inverted call-result guards, opposite unit-step traversals and nonempty string literals in aligned argument slots. Orient comparisons toward the effect. Prove both successors and exclude bypasses. Check the step at the back-edge and the index at the call. A pure reduction does not prove order. A discarded return does not prove a missing guard. For string slots, trace the table load and `ldstr`, not a substring or a computed string. Count a code once per numeric RVA. See [fast parity triage](../SKILL.md#fast-parity-triage).

Match a mask to the same input and nonzero bits. Compare the effect or early return on the set and clear arms, not the jump direction. For two calls under one test, require a strict reversal of the receiver or one string, enum or integer argument. Keep all other inputs aligned.

At a unique call, check the bound Boolean and integer literals. Check a fresh object array by index. Require every element, two distinct reversed origins and no escape before the call. Reject cycles on the evidence path. A local comparison before a cleanup region does not close the handler obligation.

### Local path checks

- For `RETURN_CONST_MISMATCH`, align the predicate inputs. Follow the same truth arm through the return local or common epilogue. Check Boolean values and integers from −128 to 127. For `PREDICATE_EFFECT_MISMATCH`, identify the matched call reached instead of returning.
- For `COLLECTION_ORDER_MISMATCH`, match the list producer and item. For an indexer, trace the key through the membership test, addition and lookup. Use a nonempty example to distinguish append from insertion. A position difference alone does not establish the list length.
- For `COMPARE_DIRECTION_MISMATCH`, trace both inputs through subtraction or `CompareTo`. Check the dominant sign and test ties separately. A group finding applies to registrations with a common native entry. It does not pair generated methods.
- For `CALL_STRING_ARG_MISMATCH`, `CALL_SMALL_INT_ARG_MISMATCH`, `BOOL_ARG_INVERSION` or `FIELD_IDENTITY_MISMATCH`, trace the formal slot through each incoming edge. Check getter and field receivers. Keep conflicting joins open. Count each code once per numeric site in a method.

For `VALUE_ORIGIN_PATH_MISMATCH`, trace the receiver and argument back to their producers. For `PREDICATE_EFFECT_MISMATCH`, compare the truth arm and boundary at the named effect. For `COLLECTION_ORDER_MISMATCH`, check the comparator and the first insertions on that arm. For `CONTROL_EXIT_MISMATCH`, check active resume states or the return on null. Do not count a dispatch default as a retry exit.

For `GENERIC_COMP_MISMATCH`, compare the sorted arguments for the same component operation and overload. A standard foreach Dispose handler permits call checks. It does not close exception evidence. For `CALLEE_MISSING` at a shared struct getter, check the Win64 return buffer and every byte of any copy. For `CALL_ORIGIN_SWAP`, check both origins in receiver-first order. A component result must have one producer. For a same-type argument swap, check the callee's parameter roles. Check the reference slot before treating zero as null. For a dropped factor, compare the unchanged operands at the same use.

Review encoded scaffold identifiers and explicit interface slots against their full signatures. For an unresolved callback, trace the delegate from construction to a call argument or a field on `this`. Check the paired parent or state machine, the closed delegate type and the callback signature. Require one match in each direction. Leave reused helpers and tied siblings open. Compare repeated callback creations only in unavoidable order. A paired body does not discharge declaration or layout obligations.

Use `verify --only-assemblies Sample,Tools` instead of repeated `--assembly` for a fixed workspace selection. Check `metadataImages` for the full input list. With [`--scope-trims FILE`](reachability.md#scope-trims), match original signatures or owners. Check `scopeTrimsSha256` and `coverage.scope_trimmed`. Review the rule and findings in each item's `scopeTrimmed`. Trims do not grant proof or clear open obligations. Write baselines without trims.

For timing comparisons, keep the inputs, candidate and scope fixed. Add `--timings` to `verify` or `apply`. Read the JSON line on stderr. Compare `loadMs`, `nativeMs`, `compileMs` (Roslyn emit), `parityMs`, `otherMs` and `totalMs`. Check the same coverage and findings before comparing times.

## Audit fingerprints

1. Start a new ledger with `{"version":1,"entries":[]}`. Keep it outside the workspace outputs. Add `--ledger reviews.json` to `verify --out work`. Read `work/ledger-report.json` and inspect each live finding in `work/needs-review.json`.
2. Use `cpp2cs ledger record --ledger reviews.json --from work --token TOKEN --fingerprint HASH --status STATUS --reason TEXT [--category TAG]`. Select `intentional-port`, `verified-equivalent` or `detector-edge`. Explain the decision. For a reviewed batch, replace all decision options with `--from-tsv FILE`. Use one row per decision: `token`, `fingerprint`, `status`, `reason`, optional `category`, in that order, separated by tabs. The header is optional.
3. Run `cpp2cs ledger validate --ledger reviews.json`. Repeat the scan. A new fingerprint is `UNREVIEWED` even in a reviewed method. Changed IL with the same fingerprint is `STALE`. Either blocks exit 0. Review again before updating a decision.
4. Inspect `EXPIRED` entries. Use `--fail-on-expired` to block on them. Run `cpp2cs ledger prune --ledger reviews.json --from work` to remove them. It keeps `OUT_OF_SCOPE` entries.

For a preview, add `--ledger reviews.json --out preview` to `check-method`. Check `ledger.counts` separately from `verified`. An audit pass is not proof. Use a fresh `verify` report for recording and pruning. Omit `--ledger` for the normal verification exit policy.

## Compare method behavior

Use `verify-dynamic` for Win64 PE, AArch64 ELF or arm64 Mach-O (thin or universal). Use a matching native pair. **Confirm trust in managed DLLs, sources and dependencies before classification.** Classification can compile and load assemblies. It does not invoke the candidate or load Unicorn. Execution runs managed code in-process without a managed timeout.

Compare returns and changes to receivers, by-reference values, projected objects, vectors and zero-based rectangular arrays of rank 2 or 3. A receiver can inherit fields from a base class, including a Unity component base. Only the selected fields participate. Instance constructors start with a zeroed receiver. Blittable structs such as Vector2, Vector3, Color, Color32 and Rect use the guest ABI. Apply `--float-ulp` or `--float-epsilon` per component. Read `return.x` and `this.position.y` as component paths. Read `arg[0][1,2]` as row 1, column 2 of the first argument. Include strings and nested plain objects up to three class levels. Void methods need observable state.

Select bounded direct calls or virtual calls with one proven concrete receiver and slot. The guest can read mapped constants and model named initialization, allocation, string and scalar math helpers. Supply actual implementation DLLs for managed helpers. Engine ICalls, ambiguous dispatch, recursion and unknown layouts still block execution. On Win64, the verifier checks tagged-slot or index guards and single or multi-block class initialization guards. It uses the initialized path. A read-only TypeInfo descriptor does not authorize allocation. The verifier can sample up to 32 static fields with a proven class storage offset. This includes objects reached through a static reference and a closed generic holder with one static field of its concrete reference argument at offset zero. The verifier restores managed values after each case, including failures and reduction. Read `static.Type.Field.Member` for a nested mutation.

Check `global_access` for unresolved storage, writes or unsupported initialization. Check `generic_method` for generic calls and MethodSpec slots. Other unsupported method metadata can give `runtime_metadata`. A recognized native null or bounds throw stops the comparison with `skipped:unmodeled_access`. The verifier tries non-null boundary cases first on those paths. It does not compare exception behavior.

1. Run `cpp2cs verify-dynamic --binary image --metadata global-metadata.dat --assemblies work/build --assembly Sample.dll --classify-only`. For source, substitute `--in work/src` and supply target references and dummies. Check `skippedByReason` with `--json FILE`.
2. Select an eligible key with `--method 'Sample.dll!0x06000001'`. Remove `--classify-only`. Supply Unicorn 2 with `--unicorn PATH` if discovery fails. Keep `--require-coverage` for a fixed method set. It rejects skips and empty scopes.
3. Record the input hashes, scope, seed, cases, instruction limit and float tolerances. Compare the classification and execution reports. A guest access outside the projection gives `skipped:unmodeled_access`. Do not count a skip as a test, even if earlier cases ran. On exit 2, separate failed execution from mismatches. Replay with the same options. Read `methods[].counterexample.path` for the first differing return, field or element. Compare `nativeOutput` and `managedOutput` there. Scalars use little-endian hex. Strings use `utf16:` and hex. Null differs from empty. The case index identifies the original input before reduction. A matching sample is not a proof. Finish with static verification where supported.

## Preview method edits

Start `cpp2cs check-method --stdio --in work/src` with the same native pair, assembly selection, references and policy as `verify`. For fixed DLLs, replace `--in work/src` with `--assemblies DIR` and omit edits and reloads.

Send one line. Read one JSON reply. Keep the same process for the next candidate.

```jsonl
{"id":1,"op":"slice","method":"Sample.dll!0x06000001"}
{"id":2,"op":"check","method":"Sample.dll!0x06000001","files":{"Sample.dll/Counter.cs":"public static class Counter { public static int Read() => 1; }"}}
{"id":3,"op":"check","methods":["Sample.dll!0x06000001"],"paths":["Sample.dll/Counter.cs"]}
{"id":4,"op":"reload"}
{"id":5,"op":"quit"}
```

1. Use `slice` for compact pseudo-C and context. Use `files` for complete candidate files or `paths` for disk edits. Both apply only to one check. Group related methods to share one assembly emit.
2. Match `id`. On `ok:false`, fix the request from `error`. On `compiled:false`, fix `diagnostics`. Inspect `coverage` and follow each finding to its native site.
3. Require `verified:true` for the selected scope. `parityClean:true` excludes HIGH findings only. Review lower severities, unpaired children and `obligations`. Stop retrying if the missing evidence cannot come from a body edit.
4. Save accepted changes separately or use `apply --candidates FILE`. Use `reload` after disk edits. Supply the previous `snapshot` in requests to guard against a stale source baseline. Restart for other input changes. Finish with full `verify`. The session never publishes.

## Scoped verification and slice idioms

Start with a **full-assembly convergence sweep** across every recovered game and middleware assembly. Select each original image with `--assembly NAME`. Use `--assembly-alias ExampleMiddleware=Game.Middleware --assembly-alias ExampleTools=Game.Middleware` for a merge. Supply the final DLLs in `--assemblies DIR` or add their directory as `--reference DIR` for source. Use direct original-to-final mappings, not chains. Recheck baselines when the map or policy changes. Clear all `HIGH` findings first and then inspect the sharpened `MEDIUM CALLEE_MISSING` queue; devirtualized base/interface calls, trailing optional-parameter overloads and Unity 6 `Internal_*` struct/math wrappers are already normalized.

For `MEDIUM CALLEE_MISSING`, check the direct calls in both bodies:

- For `Dictionary<TKey,TValue>`, trace the receiver and key through `ContainsKey` and the guarded indexer. Match `TryGetValue` only on that closed type and lookup. Check the output on success and the fallback on failure. A membership test alone, a discarded output or an unguarded indexer is not a match.
- For `System.Math` and `UnityEngine.Mathf`, count the sites for each exact overload. Check `Int32` `Min`, `Max` and `Abs`, and `Single` `Abs`. Floating-point min and max need finite constant inputs without opposite signed zeros. Integer clamp needs the same ordered constant bounds. Keep `Round` and its midpoint mode. Neither `Math.Floor` nor `Math.Ceiling` has the signature of a Unity integer conversion.

Field type checks ignore assembly qualifications. Use the owner and field in the expected value to inspect the declaration. Check static storage and each getter receiver before accepting an inlined access.

Compare the native and candidate `MoveNext()` type names in each finding. A changed `d__` ordinal alone is not a defect. Check the declaring type and owner signature before you assign an ambiguous overload.

For `verify --assemblies`, try the target references first. The verifier can supply a `netstandard` facade for 2.0 and 2.1. Check `compile` entries even if other assemblies have findings. Fix the proof diagnostics and rerun before you write a baseline.

For Unity value inlining, compare the exact getter. Vector2 and Vector3 support zero and one. Vector3 also supports up, right and forward. Check Quaternion and Matrix4x4 identity and Color white, black and clear. A different value is not interchangeable.

Use `slice --pseudo --context` to follow `MoveNext` state dispatch instead of RVA order. A continuation can precede its setup. Preserve virtual calls, exception landing pads and writes before a trap. A speculative guard can route a null into an unrelated else arm. Compare an old float value before mutating its field if the native code does so.

During iterative recovery, repeat or combine `--type NAME` and `--type-prefix PREFIX` on `verify`. An exact metadata type name also selects its nested `+` types. Type filters are mutually exclusive with `--method` and `--write-baseline`, and disable `DIR/verified/` publication.

`slice` folds common IL2CPP v31 idioms before rendering: MSVC write-barrier field writes (`add`/`lea` + store + mark), aliased direct `BaseType::.ctor()` calls, runtime helper labels (`il2cpp_metadata_init`, `il2cpp_object_new`, `il2cpp_array_new`, `il2cpp_raise_exception`), and a `state_dispatch` header for `MoveNext()` state machines.

Read `[NaN -> taken]` and `[NaN -> fallthrough]` before you invert a branch. Preserve the order of `Mathf.Min` and `Mathf.Max` operands. Check `Mathf.Abs` and `Math.Abs` against the scalar width. Do not change a signed mask test from `!= 0` to `> 0`.

For `CALL_SMALL_INT_ARG_MISMATCH`, compare the value that reaches the call, including the receiver of `Int32.ToString`. Follow `inc`, `dec`, `add`, `sub` and `lea`. Do not infer a missing offset from loop arithmetic. For a call argument mismatch, check the base, index and displacement of each `lea`. For a call count deficit, check each site and each cleanup region. Keep repeated calls even if they have the same target. For `CALLEE_MISSING` and `EXTRA_CRITICAL_CALL`, check both levels of small same-assembly helpers. Cycles stop expansion. The optional extra call check can match a simple inlined field helper on the same receiver. Put primary declarations in `Type.cs` and partial declarations in `Type.Part.cs`. The compiler reads the primary file first.

**Silent-bug checklist** — compare each suspect body to its native slice:

- `UNITY_OBJECT_NULL_COALESCING`: compare each `??`, `??=` and `?.` with the native test on the same receiver. Check nullable keys even when native code also uses a raw pointer. Use Unity equality or its bool conversion where native code tests object lifetime. Preserve a native null trap rather than adding a fallback. For a raw test on a call result, compare the producer, the skipped call and their receivers and arguments.
- `CONST_STRING_MISSING`: for a literal prefix and an indexed suffix, follow each threshold arm to its array slot and `String.Concat`. Check the complete key at the same sink and argument. A matching set of suffixes alone is not sufficient.
- `CTOR_MISSING_INIT`: check `.ctor` and `.cctor`, including non-serialized collections, arrays and nonzero defaults. Check the owning instance, not a new child.
- `RETURN_VALUE_IGNORED`: follow both arms of each bool or integer status check. Restore the branch, not just the call.
- Inspect the paired `MoveNext()` types for async and iterator methods. Review unpaired overloads manually. For `CONST_FLOAT_MISSING`, compare the native scalar load with the candidate literal or readonly initializer.
- `FIELD_MISSING`: check the parameter and backing field for inlined getter chains. Match each typed child load on the getter result. For internal property storage, check that the getter and setter use the same unique field. For a captured argument, trace the entry store to the same display-class slot. Check for reassignment or escape before a direct read, trivial getter or read-only helper. Follow non-`this` writes through field loads and getters. A read is not a write. Check the receiver and setter.
- For a generated delegate, check the encoded `<>c::<>9` singleton load, instance target and delegate construction. Do not ignore a missing singleton.
- For a direct forwarder, check field reads and writes in the same-type helper and its callees. Field checks allow up to 256 instructions in the first helper. A call present on both sides cannot supply this extra evidence.
- `FIELD_WRITE_MISSING`: distinguish an enum assignment from a Win64 box, virtual `ToString` call and unbox back to the same address. Check each copy-back against `ldflda`, `constrained.` and `callvirt Object.ToString` for that field. Follow direct forwarders. For a captured receiver, verify the null argument and the actual setter store before the capture escapes.
- `NULL_ELSE_FALLTHROUGH`: follow the non-null edge to the first dereference. A later reload can still trap. For a raw field guard, compare the call before the reload and the required field read or effect on each null path. Check for bypasses, field changes and separate resume states before adding or removing a guard.
- For missing writes and listeners, compare the field receiver with the call arguments. A matched helper does not account for a separate caller store. Check the inlined click event and the exact listener signature.
- For a lost scale, follow the Single return in XMM0 to the next call or return. Check the consumer, not the method-wide literal list. For stack zeroes, check the Win64 slot and the field that supplies the candidate argument.
- For a lost enum guard, inspect both comparisons and the joined byte test. For a sprite swap, match the string argument, literal and both input fields at the setter.
- `BRANCH_POLARITY_MISMATCH`: compare boolean getter and field guards (`!flag && cond` vs `flag || cond`, `if (flag)` vs `if (!flag)`) against their native short-circuit outcome and guarded landmark.
- `COMPARE_DIRECTION_MISMATCH`: align both operands and the effect or Boolean return. Test equality at the boundary. Reverse swapped operands. Check the unordered outcome separately. Keep integer `x < 5` and `x <= 4` equivalent.
- `EFFECT_ORDER_MISMATCH`: check the straight-line path or the matched guard arm. Trace a captured delegate to its invocation and field clear. Trace a non-null result to its field write and consumer. Check whether a call moved before a guard and its mutation. Distinguish an omitted write from a moved write.
- `ARITHMETIC_OP_MISMATCH`: check uniquely matched numeric expressions for flipped `+` vs `-` (after signed-constant normalization) or `*` vs `/` (after reciprocal normalization). For integer `imul`, check whether it scales a quotient for `x - (x / d) * d`. Compare the dividend, divisor, signed correction and CIL `rem`. Check that nothing else uses the product.
- For `Cull Front`, compare triangle winding, axis signs and negative scales. Render both sides on the target GPU.

## Version 1 data contracts

Each root requires integer `schemaVersion: 1`. Use only the listed fields for inputs. Output reports can add coverage fields. Keys must be unique. `T[]` means an ordered array. `?` permits null. A hash has 64 lowercase SHA-256 hex digits. A method KEY combines the exact image name and MethodDef token, for example `Sample.dll!0x06000001`. A native site is an RVA such as `0x00001234`. Recovery report paths are relative to the workspace.

| File and record | Required fields and constraints |
|---|---|
| AssetReport (`--report FILE` or audit stdout) | `schemaVersion`, `command: string` (exact verb), `counts: AssetCount[]`, `items: AssetItem[]`. Empty arrays indicate no repairs or findings. Check optional `originalCoverage` separately. |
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
| `needs-review.json` root | `schemaVersion`, `input: Input`, `policyHash: hash`, `scope: string` (`all`, `assemblies:` plus sorted comma-separated escaped image names, `types:` / `type-prefixes:` for scoped type checks, or KEY; append `;method:KEY` for a method within selected images), `checked: integer`, `passed: integer`, `items: Review[]`. Counts are distinct selected native MethodDefs, including generated and declaration-only methods. `checked` includes abstentions. See the coverage fields above and optional `liftRejections`. |
| Review | `method: string` (scoped token as above), `reason: string` (`draft`, `unknown`, `unpaired`, `compile`, `parity` or `scope_trimmed`), `attempts: integer` (0–3), `draft: string?`, `diagnostics: string[]` (compiler IDs and messages), `findings: Finding[]`, `unresolved: string[]` (specific obligations). One entry per failing subject. |
| Finding | `code: string`, `severity: string` (`HIGH`, `MEDIUM` or `LOW`), `site: string?` (native RVA), `expected: string`, `actual: string`, `fingerprint: hash`, `baselined: bool`. |

Derive the script GUID from the first 16 bytes of SHA-256 over the UTF-8 strings `cpp2cs.script.v1`, assembly, namespace and typeName joined by NUL. Reject duplicate GUIDs for distinct tuples. This creates a stable exporter identity independent of temporary paths, native addresses and member tokens. The file ID is the external script object convention. Consumers own asset bindings.

Use exact signatures from `inspect` for config selectors: `Image.dll!Namespace.Type::Method(ParamType,...)->ReturnType`. Keep generic arity and by-ref markers. Use exact image names for `shimAssemblies`. A selector enables a check. It cannot supply missing evidence.

Repeat `--assembly NAME` to select exact image names on inspect, scaffold, lift, apply and verify. Use native method tokens even when a dummy DLL uses a different row order. A proven primitive leaf or abstract interface declaration counts as passed in batch and method-only checks. An open type item can still block publication even when all methods pass. Subtract `passed` from `checked` for the number of open methods. The item count also includes type items. Only complete source verification without `--method`, `--type` or `--type-prefix` can publish the selected assemblies. Missing references come from the other metadata images. Use `dummy --out DIR` to write declaration DLLs outside the workspace. Repeat `--assembly NAME` to limit dummy output. Dummy method bodies are placeholders, not recovered implementations. The `dummy` command stops if an image needs custom attribute values stored in native code (pre-v29). For recovery of that image, use a supplied `--dummy` directory.

Use `verify --write-baseline FILE` with a fresh destination outside the workspace. The command writes a baseline only after a complete whole-scope comparison. Every remaining item must be a parity finding with zero unresolved obligations. Use `verify --baseline FILE` to compare findings for the same input and policy. Compare fingerprints rather than RVAs. Known findings still block verified publication.

## Parity catalog

The tables list 90 codes. H, M and L mean HIGH, MEDIUM and LOW. Debug methods normally report LOW severity. Set `includeDebug` to keep ordinary severity. A low severity does not close a finding.

| Metadata | Severity | Report when |
|---|---|---|
| `META_ENUM_VALUE` | H | An enum member is missing or has a different underlying integer. |
| `META_FIELD_TYPE` | H | A declared field is absent or its CLR signature differs. |
| `META_SERIALIZABLE` | H | A non-enum type loses Serializable. |
| `META_SERIALIZE_FIELD` | H | A field loses SerializeField or SerializeReference. |
| `META_SERIALIZED_FIELD_ORDER` | H | Shared Unity-serializable instance fields change relative order on a MonoBehaviour, ScriptableObject or Serializable type. |
| `META_ODIN_SERIALIZE` | H | A field or property loses Sirenix.Serialization.OdinSerializeAttribute. |
| `META_FORMERLY_SERIALIZED` | L | A former serialized name is missing from the field's attributes. |
| `META_METHOD_OVERRIDE_MISMATCH` | H/M | A reused base slot becomes a new slot (H), or an open virtual becomes sealed/nonvirtual (M). |

| Fields and writes | Severity | Report when |
|---|---|---|
| `CTOR_MISSING_INIT` | H | A constructor omits a nonzero default or allocation on the entry receiver or its own static field. |
| `FIELD_IDENTITY_MISMATCH` | H | A matched predicate, return or argument reads a different field of the same type on the same receiver. At a unique call, check getter identity too. |
| `GUARDED_FIELD_WRITE_MISMATCH` | H | An aligned guard changes a persistent field store on an exit path. |
| `FIELD_MISSING` | H/M | A proven user field access vanishes. This includes a missing write through a resolved getter result or field load. H for multiple fields, a stub of at most 20 IL bytes, or a lifecycle/guard field. A lost field that feeds a missing chain of three string transforms also gives H. |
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
| `ARITHMETIC_OP_MISMATCH` | H | A uniquely matched numeric expression flips `+` vs `-` (after signed-constant normalization) or `*` vs `/` (after reciprocal normalization). Also check for a lost scale between a matched Single call and its consumer. Compare normalized pure arithmetic trees at matched uses, including a lost variable factor inside a sum and lost divisors. Check unary negation at aligned call arguments. |
| `ARRAY_INDEX_OFFSET_MISMATCH` | H | Recovered CIL applies a constant +/-1 offset to an argument or field before indexing an array while native indexes directly, or vice versa. |
| `EDGE_GUARD_MISSING` | H | A pre-mutation snapshot guarding a transition/event is compared after mutation or the guard disappears. |

| Calls, delegates and ABI slots | Severity | Report when |
|---|---|---|
| `CALLEE_MISSING` | H/M | A direct, spec, interface or virtual call disappears after inlining checks. Unity 6 `AwaitableAsyncMethodBuilder::Start` can supply the affinity setter and current thread getter. H for critical effects, stubs, a proven call count deficit, or a lost bounded transformation on a matched value. M for other omissions. |
| `EXTRA_CRITICAL_CALL` | H | A bounded native body with resolved callees has no counterpart to a fabricated base call, critical mutation, or opted-in same-assembly game call. |
| `OVERLOAD_PARITY` | H | An implemented overload lacks fields or calls found in another implementation. Throwing placeholders do not count. |
| `DELEGATE_MISSING` | H | A bound MethodInfo target has no matching ldftn/ldvirtftn target or proved wrapper lambda. |
| `DELEGATE_INVOKE_MISSING` | H | A bounded native body invokes a proven delegate/event field (`method_ptr`/`invoke_impl` indirect call or tail jump) and candidate CIL never invokes that delegate field directly or through a called helper. |
| `DELEGATE_ORDER_MISMATCH` | H | Delegate registrations swap straight-line order or change the key-to-target binding. |
| `GENERIC_COMP_MISMATCH` | H | Closed component calls use different type arguments for the same operation and overload. Compare repeated sites as a multiset. |
| `UNITY_LIFECYCLE_OVERLOAD_MISMATCH` | H | A component lookup scope, parenting overload/default, or instantiate-with-parent overload changes. |
| `BUTTON_LISTENER_MISSING` | H | Lifecycle/event hookup omits an add-accessor, listener target or associated UI field. Include an inlined Button.m_OnClick read. |
| `BOOL_ARG_INVERSION` | H | A register-passed Boolean literal flips at an aligned call. Compare explicit and default values after argument binding. |
| `STACK_BOOL_ARG_MISMATCH` | H | A bool in Win64 physical position 4 or later differs, including omitted optional arguments, or candidate passes `UnityEngine.Object::op_Implicit` where native passes a literal bool constant. |
| `CALL_INT_ID_MISSING` | H | A proven integer/enum ID from 100 through 0x0FFFFFFF disappears from its call slot. |
| `ENUM_ARG_MISMATCH` | H | An enum literal differs at a typed, aligned call site outside the integer ID range. |
| `CALL_SMALL_INT_ARG_MISMATCH` | H | An integer literal, typed dictionary key or unit offset differs at its aligned call site. Include signed literals at a unique call. |
| `CALL_STRING_ARG_MISMATCH` | H | An aligned call receives different nonempty string literals in the same formal slot. Include local paths inside loops. |
| `CALL_FLOAT_ARG_MISMATCH` | H | A proven scalar literal differs at a matched call. This includes a zero Single stack argument replaced by a field read. |
| `VALUE_ORIGIN_PATH_MISMATCH` | H | An aligned receiver, argument or guard uses a different proven value path. This includes a null reference replaced by a definite object. |
| `PREDICATE_EFFECT_MISMATCH` | H | A matched effect changes truth arm, short-circuit condition, numeric threshold, sign or range. Check mask polarity, reversed receivers or literals and lost or inverted call-result guards. Check an early return against a continuation to a matched call. |
| `EFFECT_ORDER_MISMATCH` | H | A path reverses calls, moves a field clear across a delegate invocation or moves or drops a field write before a call. |
| `COLLECTION_ORDER_MISMATCH` | H | A collection loses an ordering call or reverses two insertions on the same arm. Check opposite unit-step traversals with the same bound and indexed effect. Compare append and constant insertion positions for the same list and item. |
| `CONTROL_EXIT_MISMATCH` | H | An active iterator branch stops instead of yielding, or an unconditional dereference replaces a null fallback. |
| `CALL_ORIGIN_SWAP` | H | A unique call reverses two proven origins in the receiver and argument, in two same-type parameters with distinct roles or in a fresh object array. |
| `DROPPED_NULL_REF_ARG` | H | Candidate CIL passes ldnull for a non-string, non-array reference parameter at an aligned call where native passes a proven non-null reference or delegate. |
| `COLLECTION_ADD_LITERAL_MISMATCH` | H | Complete constant List<T>.Add or HashSet<T>.Add integer/enum literal sets differ between native (including tail-merged multi-predecessor immediates) and candidate CIL. |
| `TAIL_MERGE_CALL_ARG_MISMATCH` | H | Native tail-merged call passes multiple distinct integer/enum immediates across incoming predecessors while candidate CIL passes a complete constant set missing one or more of them. |

| Control flow, returns and extent | Severity | Report when |
|---|---|---|
| `ORDER_MISMATCH` | H | A state write moves across a clear/reset effect. |
| `AWAIT_PHASE_ORDER_MISMATCH` | H | A unique non-infrastructure call or hoisted `<>4__this` user field write moves across an async `await` or iterator `yield` phase boundary in `MoveNext()`. |
| `BOOL_RETURN_MISMATCH` | H | A normal boolean return set changes, an activation/enabled value flips, or a constant bool stub replaces substantial branching/calls (at least 20 native operations). |
| `RETURN_CONST_MISMATCH` | H | The same predicate arm returns different Boolean or small integer constants. |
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
| `BRANCH_POLARITY_MISMATCH` | H | A boolean guard reaches a matched effect on the opposite truth arm. Include reversed sprite fields at a shared setter under the same string test. |
| `COMPARE_DIRECTION_MISMATCH` | H | A uniquely matched numeric comparison flips relational direction (`<` / `<=` vs `>` / `>=`) or equality polarity (`==` vs `!=`) reaching a uniquely matched downstream landmark or boolean outcome. Check inclusive and exclusive integer and floating-point bounds, signed and unsigned integer cuts, indexed equality and comparator return signs. Check reversed operands, subtraction and dominant comparison terms. |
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
