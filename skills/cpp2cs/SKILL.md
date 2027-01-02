---
name: cpp2cs
description: Recover C# and DLLs from Unity IL2CPP, inspect native slices, lift offline or with model repair, preview method edits with check-method, verify CIL parity, review fingerprint ledgers, compare returns and mutations with verify-dynamic and Unicorn, trace reachable stubs and audit provenance. Repair exported Unity assets, audit player data, asset migration and portability, or inspect, lift and verify DXBC shaders for Mono, IL2CPP and standalone projects.
---

Run `cpp2cs --version`. Expect `0.47.0`. Work outside the checkout. Keep original inputs and existing candidates unchanged.

## Choose a workflow

| Starting point | First action | Read when needed |
|---|---|---|
| Native image and metadata | Run `inspect --summary --json` on the matching pair. | [Inputs, dummy DLLs and scaffold](references/native-inputs.md) |
| Recovery workspace | Run `lift --tier 1 --stats` offline. Add `--fill-stubs` for edited source. | [Lift, slice, apply and model repair](references/offline-lift.md) |
| Open native method | Run `slice --method KEY --pseudo --context`. Follow `MoveNext` phases and check raw unknowns. | [Slice evidence and model repair](references/offline-lift.md#inspect-and-submit) |
| Recovered MonoBehaviour, UI or gameplay edit | Inspect `cpp2cs slice` and serialized prefab and scene bindings before any edit or shim. | [IL2CPP recovery pitfalls](references/offline-lift.md#il2cpp-recovery-pitfalls-checklist) |
| Repeated candidate checks | Use `check-method --stdio --in work/src`. Check `verified` separately from `parityClean`. | [Preview method edits](references/parity.md#preview-method-edits) |
| Existing code or DLLs | Skip generation. Run `verify` on the full selection. | [Parity rules, reports and baselines](references/parity.md) |
| Fingerprint reviews | Add `--ledger FILE` to `verify` or `check-method`. | [`cpp2cs ledger validate\|record\|prune`](references/parity.md#audit-fingerprints) |
| Dynamic comparison | Confirm trust in sources, DLLs and dependencies before `verify-dynamic --classify-only`. It can load assemblies. | [Unicorn comparison and counterexamples](references/parity.md#compare-method-behavior) |
| Compiled implementations | Run `check-reachability --project DIR` with all implementation DLLs. | [Stub paths and custom roots](references/reachability.md) |
| Mixed or manual source | Run `provenance --fail-on-missing`. | [Annotations and method sidecars](references/provenance.md) |
| Middleware or data | Test each observed decoder case before bulk recovery. | [Contracts, audio and silent degradation](references/middleware.md) |
| Exported assets | Preview `repair-assets --dry-run`. Audit the staged copy. | [Original coverage, repair and portability](references/asset-repair.md) |
| Static asset migration | Run `audit-assets --original PLAYER_DATA --project DIR --require-original-coverage`. | [Script orders, TMP metrics, quality tiers and materials](references/asset-repair.md#retail-migration), [metadata drift](references/asset-repair.md#metadata-drift) and [URP 2D](references/unity-6-gates.md#urp-2d-migration) |
| Shaders | Run `inspect-shaders --disasm`, then `lift-shader` and `verify-shaders`. | [DXBC, variants and coverage](references/shaders.md) |
| Unity 6 project | Check URP 2D migration, sprite IDs, materials, quit handlers and remaining stubs. | [Static gates](references/unity-6-gates.md) |
| Recovery wave or first Player boot | Test logic first. Tour offline saves at first boot. | [Fast checks and live tour](references/runtime-qa.md#fast-verification-loop) |
| Release candidate | Exercise real inputs and scene transitions. | [Runtime QA and release checks](references/runtime-qa.md) |

## Fast parity triage

Check `verify --help` for policy `cpp2cs.m4.32`, normalization revision 12. Check equality at integer and floating-point bounds. Trace unique delegate registrations to their paired parent or state machine. Check call and field write order on straight-line and guarded paths (`EFFECT_ORDER_MISMATCH`). On Win64, compare nonzero thresholds and unary negation at matched effects. Check guarded constants (`RETURN_CONST_MISMATCH`) and continuations to matched calls. Compare append and constant insertion positions, traversal direction and comparator operands. Trace string keys, numeric literals, fields and getters through local branches and loops. See [parity triage](references/parity.md#local-path-checks).

1. Freeze the DLLs, policy and scope. Run one full comparison. Join findings, ledger status and coverage by method key. Exclude unchanged reviews. Rank unaudited bodies by branches, loops, calls and writes. Keep unpaired bodies separate.
2. Batch the highest-risk keys with `slice --methods-file KEYS --out DIR`. Separate requested methods from generated children. Use pseudo-code for navigation. Inspect raw instructions only for the disputed path.
3. Record the input, branch RVA, both successors and the unique effect. Trace receiver, argument slot or index through CIL. Check for bypasses, joins and equivalent reversed tests. Give one distinguishing input. Mark unresolved paths unknown.
4. Recheck the focused set, then repeat the full comparison. [Audit fingerprints](references/parity.md#audit-fingerprints) before accepting a change.

## Evidence boundaries

- Use the same build, references and assembly selection throughout a workspace. A declaration DLL is not an implementation. Use a model only with authorization.
- Use `--timings` on inspect, slice, lift, apply, check-method or verify to measure stages on stderr.
- Report scope, DLL hashes, coverage and open obligations. A draft, clean compile, baseline or partial comparison is not proof. Only a clean full source check publishes verified output.
- Tag each temporary workaround with `// temp-shim:`. Require zero temporary workarounds and zero blocking stubs at sign-off. Review unresolved roots and missing dependencies. A scene frontier is not a release gate. A clean shader build is not visual evidence.
- Keep line 1: `// cpp2cs: <origin> | method=<method> | tool=<version>`. It identifies the file, not each method. Mark different or manual work with `// cpp2cs-method:` and evidence. Use `// mod:`, `// fallback:` and `// unverified:` for changes, degradation and gaps. Prioritize risk, not zero manual files.

**Exit codes:** 0 command contract met; 1 fix input or setup; 2 keep reports and review findings or gaps; 3 stop and report the operational failure.
