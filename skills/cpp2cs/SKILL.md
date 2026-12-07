---
name: cpp2cs
description: Recover C# source and assemblies from IL2CPP GameAssembly.dll and global-metadata.dat. Generate scaffolds and script-identity-map.json, slice native methods, lift offline with --tier 0, repair with --tier 1 or 2, verify CIL-vs-native parity, repair AssetRipper exports, or audit Unity assets and shader references.
---

Read [REFERENCE.md](REFERENCE.md) to triage an asset repair, asset audit or parity code, read or write a v1 JSON record, select a CLI or local server, or load a trusted IChatClient adapter.

After the version check, route by request:

- **Complete project recovery:** Generate dummy DLLs. Export a raw project with AssetRipper outside the checkout. Follow steps 2–6. Add `--script-identity-map` to scaffold. Then follow [Asset repair and audit](REFERENCE.md#asset-repair-and-audit).
- **Assets only (IL2CPP, Mono or standalone Unity projects):** Go directly to [Asset repair and audit](REFERENCE.md#asset-repair-and-audit). `audit-assets` and `repair-assets` operate on Unity project files and player data without native IL2CPP inputs. For audit only, skip staging and run `audit-assets` on the supplied project, or run `repair-assets --dry-run` to preview repairs without copying files.

- **Verify existing source or DLLs:** Go directly to step 6. Preserve the candidate. Skip scaffold and lift.
- **Inspect only:** Stop after step 2.
- **Slice only:** Go to step 5. Use step 2 first if you need the method key. Stop after printing the draft.
- **Recover:** Follow steps 2–6. For a scaffold-only request, stop after step 3.

For each native recovery verb, pass `--binary GameAssembly.dll --metadata global-metadata.dat`. Select `--assembly NAME` for each recovery target. Use `dummy --out DIR` for declaration DLLs only. Supply `--reference DIR` or `--dummy DIR` to override native reference or declaration synthesis. Supply dummy evidence for pre-v29 custom attributes.

1. Run `cpp2cs --version`. Use the v0.6.5 release binary or .NET tool. Check for `0.6.5` and exit 0.
2. Run `cpp2cs inspect` with the input options. Check for a supported Windows AMD64 PE (`PE32+ AMD64`) or Linux AMD64 ELF (`ELF64 AMD64 SysV`), matching metadata (27–31) and the requested image. Copy exact method keys from stdout. Add `--project DIR [--out DIR]` to compute a scene-rooted stub `Frontier:`, or repeat `--coupling PREFIX` to query SDK coupling and transitive caller closure.
3. Run `scaffold` with those inputs and `--out DIR` outside the checkout. Add `--script-identity-map` for script identities. Check for source in `DIR/src` and the requested map. Reuse DIR only for the same binary and metadata. Keep edits: if lift reports a conflict, verify the edited source or lift into a fresh directory.
4. Run `lift --tier 0 --out DIR` with the same inputs. Inspect `needs-review.json` for open bodies. A throwing placeholder can compile. It is not a recovered body.
5. For each requested open body, run `slice --method KEY` with the inputs. Check the annotated draft for unknowns, `[null-trap]` branches, EH call-site landing pads (`eh [...]`), P/Invoke evidence and generated children. Match native null handling faithfully: do not invent speculative `!= null &&` guards inside `if (...) ... else ...` conditions (which route `null` into the `else` branch when native code traps to `RaiseNullReferenceException`), and do not add silent `?.` or default fallbacks in setters or constructors that allow partial collection mutation. Preserve what happens on null, including any writes before the return or throw. Never drop resolved virtual vtable calls (`call ... slot N`) in async state-machine or `try`/`finally` methods. Preserve pre-write `oldValue` float or double threshold comparisons before writing the mutated field. To submit your own block or matching method declaration, run `apply --method KEY --out DIR --candidate FILE` with the inputs. Omit `--candidate` to read standard input. For multiple edits, pass `--candidates FILE` instead of `--method` and `--candidate`. For authorized model repair, run `lift --method KEY --out DIR --tier 1 --chat-client auto`. Select `codex`, `claude` or `pi` for a specific CLI. Use `ollama --model ID` for local inference. Use `--tier 2` for loops or generated families. Check the report for remaining obligations.
6. Run `verify --out DIR` with the input options and policy. Use `DIR/src` for source or add `--assemblies DLL_DIR` to check supplied DLLs. Report the checked scope, passed count and all open items. Repeat `--assembly NAME` to select exact image names from `inspect`. Keep this selection for all workspace commands. Only whole-selected-set source success can publish matching source and DLLs in `DIR/verified`. A method check, supplied DLLs or known baseline findings cannot certify the source tree. After code parity passes, follow [Post-parity verification](REFERENCE.md#post-parity-verification) before release, including the runtime mechanism and asset sweeps (prefab instantiation, config-database mechanism/effect coverage, built-player binary serialization round-trips and strict `Player.log` zero-exception checks).

Handle each exit before the next step: **0** means the command met its contract; **1** means correct the invocation, inputs or setup; **2** means keep the working files and triage the report; **3** means stop and report the tool, I/O or provider failure.
