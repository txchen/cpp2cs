# Changelog

## 0.48.0

- Detect changed Boolean and small integer constants at matched guarded exits on Win64 (`RETURN_CONST_MISMATCH`).
- Compare list appends with fixed-position insertions. Check comparator operands, subtraction and dominant signs.
- Trace call arguments through loops and branches to compare string keys, numeric literals, fields and getters.
- Review and rebuild parity baselines for policy `cpp2cs.m4.32` and normalization revision 12. The catalog now contains 90 reporting codes.

## 0.47.0

- Check comparator signs, inclusive and exclusive numeric bounds and indexed equality on Win64.
- Detect reordered calls and moved or missing field writes on straight-line and guarded paths (`EFFECT_ORDER_MISMATCH`).
- Pair registered callbacks by parent or state machine, registration slot and delegate signature. Leave ambiguous matches open.
- Review and rebuild parity baselines for policy `cpp2cs.m4.31` and normalization revision 11. The catalog now contains 89 reporting codes.

## 0.46.0

- Compare nonzero thresholds and unary negation at matched effects on Win64. Detect missing or inverted call-result guards.
- Detect reversed unit-step loops and changed nonempty string literals in aligned call arguments (`CALL_STRING_ARG_MISMATCH`).
- Review and rebuild parity baselines for policy `cpp2cs.m4.30` and normalization revision 10. The catalog still contains 88 reporting codes.

## 0.45.0

- Detect inverted mask guards on effects and early returns. Report swapped receivers and literal arguments on opposite branches.
- Check Boolean and integer literals at unique calls. Detect reversed elements in fresh object arrays (`CALL_ORIGIN_SWAP`).
- Review and rebuild parity baselines for policy `cpp2cs.m4.29` and normalization revision 9. The catalog still contains 88 reporting codes.

## 0.44.0

- Match encoded scaffold members, explicit interface slots and callbacks in creation order. Reject ambiguous matches.
- Detect reversed call arguments (`CALL_ORIGIN_SWAP`), objects that replace null and missing variable factors inside expressions.
- Review and rebuild parity baselines for policy `cpp2cs.m4.28` and normalization revision 8. The catalog still contains 88 reporting codes.

## 0.43.0

- Report reads of the wrong field on the same receiver (`FIELD_IDENTITY_MISMATCH`) and changed field writes on guarded exits (`GUARDED_FIELD_WRITE_MISMATCH`).
- Check comparator signs, integer boundaries and indexed equality. Detect missing factors and divisors in normalized arithmetic expressions.
- Review and rebuild parity baselines for policy `cpp2cs.m4.27` and normalization revision 7. The catalog now contains 88 reporting codes.

## 0.42.0

- Report changes to receiver and argument paths (`VALUE_ORIGIN_PATH_MISMATCH`) and guards on matched effects (`PREDICATE_EFFECT_MISMATCH`).
- Report missing sorts and reversed insertions (`COLLECTION_ORDER_MISMATCH`). Detect early iterator exits and missing null fallbacks (`CONTROL_EXIT_MISMATCH`).
- Review and rebuild parity baselines for policy `cpp2cs.m4.26`. The catalog now contains 86 reporting codes.

## 0.41.0

- Check calls in standard `foreach` loops without closing exception checks. Compare repeated component type arguments by count, not call order.
- Use the Win64 struct return type to distinguish getters that share native code.
- Report `CALL_ORIGIN_SWAP` when an ordered call reverses two proven reference origins. Rebuild parity baselines for normalization revision 6.

## 0.40.0

- Use `audit-assets --original` to compare script execution orders, TMP font metrics, quality tiers, URP renderer settings and material texture bindings with the original player data.
- Check enabled material keywords against the bound shader and its includes, even without player data.
- Add skill links for migration checks and fingerprint reviews.

## 0.39.0

- Add `--ledger` to `verify` and `check-method`. Flag stale decisions when the candidate IL hash changes. Use `ledger validate`, `ledger record` and `ledger prune` to manage decisions.
- Reduce false positives for guarded dictionary reads, scalar math, remainders and null checks. Regenerate parity baselines for normalization revision 5.
- Extend static parity and dynamic checks for constructors, derived classes, structs and static singletons.
- Audit tight sprite outlines and serialized package fields. Check Unity 6 URP 2D projects for disabled Freeform tessellation, ignored falloff offsets, lost Point light cookies and broken renderer feature bindings.

## 0.38.0

- Extend `verify-dynamic` to read constant data and follow concrete virtual calls through guest class tables on Win64 and ARM64.
- Generate and compare zero-based rectangular arrays of rank 2 and 3. Report element coordinates. Model `il2cpp_array_new_full` and named scalar math functions.
- Select arm64 slices in universal Mach-O images. Decode 64-bit and arm64e chained rebases for registration and emulation. Unicorn 2 remains optional.

## 0.37.0

- Add `verify-dynamic` for Win64 PE, AArch64 ELF and arm64 Mach-O. Compare returns and mutations for static and instance methods. Report reduced counterexamples with field and array paths.
- Follow bounded direct calls. Model scalar and struct values, plain objects, arrays, strings and selected runtime helpers. Support Darwin arm64 argument packing. Ignore struct padding.
- Require trusted sources, DLLs and dependencies even for classification. Managed code runs in-process.
- Load Unicorn 2 only for native execution. Use `--classify-only` to review eligibility without the library. Static checks and single-file packages do not require Unicorn.

## 0.36.0

- Add a Unity 6 recovery gates reference to the `cpp2cs` skill.
- Fix `verify` for implicit struct constructors that Roslyn reports with token 0. Match local function state machines in `ManagedSelector`.
- Add `--scope-trims` to `check-reachability` and `verify`. Report trimmed results separately. Use `check-reachability --zero-nie` to detect `NotImplementedException` throws even in trimmed or uncalled methods.
- Select images with `verify --only-assemblies`. Report changes to Unity serialized field order as `META_SERIALIZED_FIELD_ORDER` (HIGH).
- Reduce false findings in `cpp2cs.m4.24` for strings in bound lambdas, equivalent single-character `String.Replace` calls and URP field types that moved out of the experimental namespace. Rebuild older baselines.

## 0.35.1

- Match generic parameters by position when pairing declarations. A nested type can use a different name for an inherited parameter. Keep type parameters (`!n`) distinct from method parameters (`!!n`).

## 0.35.0

- Recover Win64 `new T(...)` when a class slot, allocation result and bound constructor identify the same object. Keep one local for later calls, stores and returns.
- Recover ordered object defaults before a parameterless base call when the GC exports prove plain stores.
- Follow a saved value between a class load and a two-stage initialization check. Require a static use of the same type with strict initialization. Keep the existing CFG limits and `cpp2cs.m4.22` checks.

## 0.34.0

- Recover Win64 instance and static reference setters when two GC exports prove that the write barrier is a plain store.
- Preserve string defaults before a custom base constructor on the same runtimes. Require one constructor and field declaration order.
- Recover empty static constructors from a single return.
- Follow a checked receiver across a method slot load or a tail epilogue that restores a saved register. Keep the existing CFG limits and `cpp2cs.m4.22` checks.

## 0.33.0

- Recover more Win64 calls behind tagged metadata initialization. For v27–31, check the string literal cache against the slot index and `il2cpp_string_new_len`.
- Recognize a shared exception factory for cold null checks. Follow a saved receiver through argument setup and a tail epilogue.
- Recover static access after a two-stage class check and a reload of the same class slot. Allow a dead class load before a parameterless constructor tail call.
- Keep the existing CFG limits and `cpp2cs.m4.22` compile, CIL parity and evidence checks.

## 0.32.0

- Generate native dummy DLLs, scaffolds and lifts for v27 and v27.1 without custom attribute blobs. Keep missing attribute evidence open. Preserve compiler contracts when reusing the generated DLLs.
- Match explicit getter bridges when the native property row is absent. Emit null defaults before required parameters without conflicting default values.
- Add `inspect --timings`. Keep JSON output on stdout and stage times on stderr. Exclude retained bodies from offline `lift --stats` rejections.
- Read large UnityFS nodes in bounded slices. Avoid repeated resource copies. Keep original coverage and cross-file ambiguity checks in asset audits.

## 0.31.0

- Require matching typed raises on every native exit for reachability exemptions. Block conditional throws. Add middleware startup hooks, Timeline assets, `--roots-file`, graph gaps and candidate hashes.
- Keep pending native evidence open after expression matches. Policy `cpp2cs.m4.22` changes the hash and requires a new baseline. Report verification coverage, rule comparisons and checked DLL hashes.
- Add `inspect --summary [--json]`, `lift --stats` and streaming `slice --compact` output.
- Add `slice --pseudo` with RVA labels, raw unknowns and `MoveNext` phases. Add `--context` for typed symbols. Use the same compact evidence for model repair.
- Add `--timings` to slice, lift, apply, verify and check-method. Write stage times to stderr.
- Add `check-method --stdio` for read-only checks and slices on a warm snapshot. Preview full-file edits, reload saved source and distinguish compilation, parity findings and open proof obligations. Use `--method KEY` for one check.
- Report original container and shader coverage. Add optional `--require-original-coverage` and `--require-coverage` gates.
- Specify file and method provenance. Report adaptations, fallbacks and unverified gaps. Export annotation sidecars with `--methods-out`.
- Split the recovery skill into nine task references.

## 0.30.0

- `verify` matches cross-type and static field reads, small inlined helpers and functional literals across conditional branches. Policy `cpp2cs.m4.21` requires a new baseline.
- Reconcile core library scopes and inherited member signatures. Check Unity lifetime operators per receiver. Ignore redundant cold null traps under dominating guards.
- `check-reachability` narrows dispatch for proven factory returns. It reports stripped Unity package enumerators on stdout. Strict mode keeps them in the stub gate.

## 0.29.0

- `verify` compares field types without assembly qualifications. Metadata findings identify the owner and field. Policy `cpp2cs.m4.20` requires a new baseline.
- Match raw Unity null tests to native branches. Keep dropped Unity lifetime checks and unsafe nullable keys at HIGH.
- Recognize integer constant construction, backing fields, static storage and inlined getter chains.
- `verify-shaders` compares distinct program groups for repeated names. It follows sampled texture arguments and skips integer immediates and unused output lanes.
- `audit-assets --portability` checks private callers for device guards and recognizes lifecycle event cleanup.
- `check-reachability` labels Editor and test targets on stdout without changing the gate.
