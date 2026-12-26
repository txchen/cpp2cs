# Source provenance

Use provenance to trace decisions and review risk. Do not use the number of manual files as a quality score.
A hand-slice method with native evidence and a passing contract test can be more trustworthy than an unverified mechanical draft.
A comment cannot prove parity, close an obligation or authorize an edit.

## File header

Put one header on line 1. A UTF-8 byte order mark is permitted. Use this order:

```text
// cpp2cs: <origin> | method=<method> | tool=<version> [| build=<id>] [| evidence=<ref>]
```

The header records the **primary file origin**. It is not a per-method proof claim.
Use the original image name and native top-level TypeDef token for C#. Use the shader GUID or name for HLSL.
Use the version of the tool that produced the file. Do not change it just because a newer tool checked the file.

```text
// cpp2cs: Example.dll!0x02000002 | method=lift-t1 | tool=0.35.0 | build=sample-2
// cpp2cs: shader!ExampleWind | method=lift-shader | tool=0.35.0 | evidence=wind-ps
```

Use `scaffold` for declarations. Use `lift-t0`, `lift-t1`, `lift-shader` or `model` for generated work.
Use a specific manual label, such as `hand-shim` or `hand-shader`, when that is the primary origin.
Keep extra fields when you update a header. Use short identifiers, not machine paths, secrets or recovered data.
Keep values on one line. Do not put tabs or vertical bars in a value.

## Method and block annotations

For a manual construction, record the allocation site and the bound constructor together. If a field initializer runs before the base call, include its order in the constructor evidence.

Leave unchanged mechanical methods clean. Add a method comment only when the origin differs from the file header,
or when you recover, adapt or degrade a method or block manually. Put the comment on its own line above that scope.

```text
// cpp2cs-method: <symbol-or-token> | method=<hand-slice|hand-shim|hand-stub|model|lift-t0|lift-t1> | evidence=<slice|rva|native|data|oracle|spec> [| ref=<short-ref>]
// mod: <category> - <concise why>
// fallback: <concise reason>
// unverified: <concise reason>
```

Choose one method and one evidence type. Use the original MethodDef token within the file image or an unambiguous symbol.
Use a short reference to find the evidence in the matching build. Omit the brackets around optional fields.

- `hand-slice`: reconstruct from the native body. Check its exits, calls and effects.
- `hand-shim`: implement a known contract. Test the observed inputs and outputs.
- `hand-stub`: mark an incomplete implementation. Keep the gap open.
- `model`, `lift-t0`, `lift-t1`: identify a different generator for a method.
- `slice`, `rva` and `native` refer to a draft, a build-relative address and direct native evidence.
- `data`, `oracle` and `spec` refer to observed data, a reference result and a contract.

Add only the risk markers that apply. Use `mod` for an intentional behavior or platform change, not a parity correction.
Use `fallback` for a deliberate reduction in behavior. Use `unverified` for a native gap that still needs evidence.
A fallback or a platform adaptation is not original behavior.

```csharp
// cpp2cs-method: 0x06000003 | method=hand-shim | evidence=spec | ref=clock-test
// mod: platform - use a monotonic clock on this target
// fallback: use one tick when the clock is unavailable
// unverified: check the wraparound path against the native build
```

## Review and regenerate

Keep source comments authoritative. After a batch, regenerate the ledgers:

```sh
cpp2cs provenance --in work/src --out files.tsv --json files.json --methods-out methods.tsv --fail-on-missing
```

The file TSV keeps its six original columns. JSON adds `methodAnnotations`, `fallbacks` and `unverified` to rows and totals.
The summary also counts `handMethods` and `invalidMethods`. Review the Risk Heatmap by runtime impact and evidence quality.
Use `--fail-on-hand` only when a specific scope forbids manual files or methods.

Use `--methods-out` with a `.tsv` or `.json` suffix. The sidecar records one row per annotation in ordinal path and line order.
It records the path, one-based line, kind, symbol, method, evidence, reference and reason.
A malformed method annotation has kind `invalid-method`. `--fail-on-missing` returns 2 for these annotations or missing file headers. Risk markers have separate rows. The scanner does not guess their owner.
Review markers in context. Re-run parity checks and contract tests before you remove them.
