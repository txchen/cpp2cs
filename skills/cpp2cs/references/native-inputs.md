# Identify native inputs, inspect counts and prepare declarations

## Select one build

Run `cpp2cs inspect --binary GameAssembly.dll --metadata global-metadata.dat --summary --json`. Keep the original pair together. Check the binary format, metadata version, registration, assembly table and P/Invoke counts. The summary does not disassemble bodies. Add `--timings` to write stage times to stderr without changing stdout. A shared generic body can also have a direct entry. The custom attribute flag describes the metadata layout, not the completeness of the attributes.

Use Windows PE32+ AMD64 or Linux ELF64 AMD64 SysV. Supported metadata versions are 27–31, 39 and 108. Repeat `--assembly NAME` with exact image names, including extensions. Keep this selection fixed in the workspace. Supply reference DLLs with `--reference DIR` and original declarations with `--dummy DIR`. For v27 and v27.1, run `dummy`, `scaffold` and `lift` from the pair alone. The native dummy omits code-based custom attributes. Use matching external declarations to verify them. If constants or field offsets differ, check the build and try native declarations. Use one matching core library for enums, structs and delegates.

Run full `inspect` without `--summary` to copy method keys, signatures and RVAs. Use `--coupling PREFIX` for reverse dependencies. Use `--project DIR` for a scene frontier, not a release check. Use [reachability](reachability.md) on implementation DLLs for that check.

For project export, run `dummy --out declarations` with the native pair. Use these DLLs with the exporter outside the checkout. Review `unresolved-pinvokes.json`. Run `scaffold --out work --script-identity-map` with the same pair and references. Check `work/src`, the script map and the review report. Do not scaffold over a candidate. Continue with [offline lift](offline-lift.md).
