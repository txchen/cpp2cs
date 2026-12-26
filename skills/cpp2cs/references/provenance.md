# Record method evidence, adaptations and unresolved behavior

## Source provenance

Keep the line 1 header and any build or evidence fields. Use the actual generator version. The header describes the primary origin only. Use a separate comment above a manual or different method:

```csharp
// cpp2cs: Example.dll!0x02000002 | method=lift-t1 | tool=0.31.0
// cpp2cs-method: 0x06000005 | method=hand-slice | evidence=slice | ref=read-5
```

Method values: `hand-slice`, `hand-shim`, `hand-stub`, `model`, `lift-t0`, `lift-t1`. Evidence: `slice`, `rva`, `native`, `data`, `oracle`, `spec`. Mark intentional changes with `// mod: <category> - <why>`. Mark degradation with `// fallback: <reason>`. Mark an open native gap with `// unverified: <reason>`. Keep evidence references short and portable.

```sh
cpp2cs provenance --in work/src --in stages --out manifests/provenance.tsv --json manifests/provenance.json --methods-out manifests/methods.tsv --fail-on-missing
```

Select only recovered roots. The scanner reads `.cs`, `.hlsl`, `.cginc`, `.shader` and `.compute`. It skips `bin`, `obj`, `.git`, `Library` and `Temp`. Read the Risk Heatmap by method and tool version. Check older outputs and review each mod. Fix missing or malformed headers from evidence. Regenerate the TSV from the headers. Never hand-edit the ledger.

Review invalid annotations and high-impact gaps first. Follow the evidence to the matching slice, data or contract test. Use `--fail-on-hand` only for a scope that explicitly disallows manual recovery. Manual work with a contract test can be more reliable than an unverified draft. See the [project specification](../../../docs/provenance.md).
