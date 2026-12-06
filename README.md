# cpp2cs

Recover C# source and managed assemblies from a Windows AMD64 IL2CPP PE image and its matching `global-metadata.dat`. cpp2cs accepts recognized layouts with metadata header values 27–31. It rejects ambiguous or unsupported layouts. See the [tested layouts](docs/m4.md). Run on Linux, macOS or Windows. The tool reads the input files without executing the native image.

**Verified** means the selected scope compiled against the supplied references, every required body was accounted for, and the enabled parity checks and required native evidence passed. This is not proof of equivalence for arbitrary machine code. A DLL in `build/` can contain throwing placeholders.

## Install

- **Standalone:** Download the archive for your host from [GitHub Releases](https://github.com/txchen/cpp2cs/releases). Check its SHA-256 against `SHA256SUMS.txt`. Extract `Cpp2Cs` (Linux x64, macOS Arm64) or `Cpp2Cs.exe` (Windows x64). Put it on `PATH` as `cpp2cs` or `cpp2cs.exe`. No SDK is required.
- **.NET tool:** With the .NET 11 SDK, download the release `.nupkg` into `packages/`. Check the package SHA-256 against `SHA256SUMS.txt`. Run `dotnet tool install --global Cpp2Cs --version 0.5.0 --source ./packages`.
- **Agent skill:** Run `npx skills add txchen/cpp2cs`. Install the CLI separately.

Run `cpp2cs --version`. Expect `0.5.0`.

## Recover and check

Run these Bash commands outside the checkout. Select target images with `--assembly`. cpp2cs builds missing references from the native pair in memory. Add `--reference DIR` if the pair lacks a required compiler reference. Use `--dummy DIR` to supply declarations. For metadata before v29, supply dummy declarations when the image has custom attributes. Use the exact image and method token from `inspect` in place of the example key.

```bash
inputs=(--binary GameAssembly.dll --metadata global-metadata.dat)
cpp2cs dummy "${inputs[@]}" --out declarations
# Export a raw Unity project with AssetRipper before continuing.
cpp2cs inspect "${inputs[@]}"
inputs+=(--assembly Sample.dll)
cpp2cs scaffold "${inputs[@]}" --out work --script-identity-map
cpp2cs lift "${inputs[@]}" --out work --tier 0
cpp2cs slice "${inputs[@]}" --method 'Sample.dll!0x06000001'
cpp2cs verify "${inputs[@]}" --out work
```

Tier 0 runs offline. For an open body, inspect `work/needs-review.json` and its draft. To submit a body from your host agent, use `apply`. It reads one block or matching method declaration from a file or standard input. A rejected edit leaves the source and build unchanged.

```bash
cpp2cs apply "${inputs[@]}" --out work --method 'Sample.dll!0x06000001' --candidate body.cs
cpp2cs verify "${inputs[@]}" --out work
```

For several methods, run `cpp2cs apply "${inputs[@]}" --out work --candidates candidates.json`. The [candidate file](skills/cpp2cs/REFERENCE.md#model-repair) contains method keys and C# bodies. Exit 2 can mean that only some edits passed. Check the report before retrying.

To request model repair, authorize disclosure to the provider. Use an installed CLI with its existing login:

```bash
cpp2cs lift "${inputs[@]}" --out work --method 'Sample.dll!0x06000001' --tier 1 --chat-client auto
```

Use `--tier 2` for loops or generated families. Select `codex`, `claude` or `pi` directly, or use `auto` to try them in that order. Omit `--model` to use the CLI default. For local inference, use `--chat-client ollama --model MODEL`. For remote OpenAI, use `--chat-client openai --model MODEL` and set `OPENAI_API_KEY`. For a trusted `IChatClient` adapter, supply `--model MODEL` and select `'Adapter.dll#Namespace.Factory'`. Run `verify` again after edits. Repeat `--assembly NAME` to select exact image names from `inspect`. Use the same selection for scaffold, lift, apply and verify. Unselected images provide compiler references, not recovery targets. Dummy declarations may use a different metadata row order. Method keys always use the native image name and token. Only full source verification of the selected images can publish matching source and assemblies in `work/verified/`.

## Repair and audit a Unity export

First generate dummy declarations. Export the project with AssetRipper outside this checkout. Keep that raw export unchanged. Run the recovery steps above with `--script-identity-map` and verify the source. Then run:

```bash
cpp2cs repair-assets --raw raw-project --out repaired-project --code work/src \
  --identity-map work/script-identity-map.json --original player-data --report repairs.json
cpp2cs audit-assets --project repaired-project --original player-data --report audit.json
```

The asset verbs do not need a native image or Unity Editor. Omit `--original` if the original Sprite data is unavailable. Use a new or empty output directory outside all inputs. Read the ordered findings on exit 2. For `DUMMY_SHADER_PRESENT`, reconstruct the shader in the repaired tree from authorized shader source or documented material requirements. Keep its GUID. Check its material properties and render behavior. Run the audit again.

| Exit | Meaning |
|---:|---|
| 0 | The command produced its requested artifact or the selected checks passed. |
| 1 | Check the command, inputs or setup. |
| 2 | Recovery or verification is incomplete, or the asset audit found defects. Keep the report and working files. |
| 3 | A tool, I/O or provider failure stopped the run. |

See the [architecture](docs/architecture.md) for input limits and verification rules. See the [agent skill](skills/cpp2cs/SKILL.md) for workspace and triage steps.
