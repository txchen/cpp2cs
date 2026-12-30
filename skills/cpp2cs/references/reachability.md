# Trace blocking stubs, callbacks, manifests and graph gaps

## Zero-stub gate

```sh
cpp2cs check-reachability --dll-dir Managed --project repaired-project --game-assemblies GameCore,GameUI \
  --binary GameAssembly.dll --metadata global-metadata.dat --json gate.json --tsv gate.tsv
```

**Use `--project` for release checks.** Point it at the root containing `Assets/`. Keep text scenes, prefabs, `.playable` and `.asset` files, `.cs.meta`, `.dll.meta` and assembly definitions. Check the source namespace and the nearest `.asmdef`. For DLL scripts, match both the GUID and the script file ID. The gate adds constructors, callbacks and virtual methods through the loaded base chain. It also follows resolved persistent UnityEvent targets. Without the project a live middleware callback can appear uncalled. Check binary assets and ambiguous targets in PlayMode.

Scan one directory of managed implementations. Repeat `--game-assemblies` or separate names with commas. The default is `Assembly-CSharp`. Supply both native files or neither. Without them, no site is exempt. A direct iterator factory can narrow interface dispatch. An unknown parameter still selects all compatible implementations. JSON v1 contains `schemaVersion`, `counts` and `items`. Each item and TSV row contains `bucket`, `method` and `path`.

| Bucket | Action |
|---|---|
| `game_reachable_unrecovered` | Exit 2. Repair the stub and recompile. The shortest witness starts at a game method or `asset:Assets/...` and can cross DLLs, delegate targets and virtual or interface calls. |
| `native_intentional` | Informational, including in strict mode. All native exits raise the matching exception, or the native throw is conditional and the managed body implements a normal return path. Construction alone does not suffice. |
| `native_conditional_throw` | Exit 2 for a reachable stub. Recover the normal path. Unreachable stubs go to `third_party_uncalled_roots`. |
| `third_party_uncalled_roots` | No path from the selected game DLLs or resolved asset roots. Review the shortest path from a constructor, callback or virtual root. An empty path means no known root. Add `--strict-third-party` for exit 2 on this bucket. |

The `[editor/test-framework]` stdout label never changes the gate. Check stdout for `[third-party-defensive]`. With both native files, the default scan stores these paths in JSON `third_party_defensive`, outside `items` and TSV. The method must be reachable, outside the game assemblies and absent from native metadata. A missing entry pointer does not prove absence. Check stripped UI and TextMeshPro enumerators against the [package rule](../../../docs/architecture.md#managed-reachability). For other methods, the gate requires a direct throw and a normal return. Look for a call, object construction, field access, array length read or calculation after the last conditional branch. Two distinct literal returns also qualify. A bare guard return does not qualify. The gate follows `leave` and `leave.s` across `finally` regions. It counts work in the loop body, not the final `MoveNext()` check or cleanup. Each handler must have a path to `endfinally`. A `NotImplementedException` in a handler prevents the exemption. So do `catch`, filter and fault regions. Confirm the supported cases at runtime. Use `--strict-third-party` to report these paths as `game_reachable_unrecovered`.

The gate replaces a scene-only count. It cannot see all reflection, dynamically loaded code or serialized callbacks. Include all dependencies and test those paths at runtime. The native exemption applies only to this gate, not to `verify` publication.

## Scope trims

Use `--scope-trims FILE` only for approved exclusions. Keep the manifest outside the checkout. Use one selector per rule. Duplicate selectors are invalid even with different reasons. The first match wins.

```json
{"schemaVersion":1,"trims":[
  {"method":"Library.dll!Tools.Panel::Show()->System.Void","reason":"No editor UI"},
  {"type":"Library.dll!Tools.Preview"},
  {"namespacePrefix":"Example.Editor"}
]}
```

Copy exact method or type keys from the report. A namespace prefix matches whole segments across DLLs. The graph stays intact. JSON `scope_trimmed` and TSV retain each matching stub, its original bucket, path and reason. Other reachable or conditional stubs still block. Native intent and defensive exemptions stay separate. `--strict-third-party` still blocks untrimmed uncalled stubs. Check the manifest hash in `input.scopeTrimsSha256`. TSV lists reachability items and trimmed rows only. A manifest adds `original_bucket` and `reason` columns.

Add `--zero-nie` for exit 2 on `NotImplementedException` throws, including subclasses. It checks all project and third-party assemblies, not just `--game-assemblies`. It skips assembly names `mscorlib`, `netstandard`, `System`, `System.*`, `Mono.*`, `UnityEngine`, `UnityEngine.*`, `Unity.*`, `UnityEditor` and `UnityEditor.*`. All DLLs remain in the reachability graph. JSON lists methods under `not_implemented_throws` and `not_supported_throws`. The latter includes platform guards and does not fail this extra check. The scan follows the thrown value through branches and object initializers. Supply DLLs for the full base chain. Construction alone does not count. Trims and missing root paths cannot exempt a throw. The ordinary reachability gate still applies.

## Coverage checks

Runtime initialization hooks in loaded middleware are blocking roots. Add `--roots-file FILE` for data, event or reflection roots. Use one exact method signature per line, for example `Library.dll!Events::Fire()->System.Void`. Check `input`, `candidateAssemblies`, `unresolved_roots`, `ambiguous_listeners` and `missing_assembly_edges` in the JSON. An unresolved root cannot clear a release check. Supply the missing DLLs and test dynamic routes.
