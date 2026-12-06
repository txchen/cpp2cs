# Working on cpp2cs

Read [the architecture](docs/architecture.md) before changing a format or a verification rule.
Use [the roadmap](docs/roadmap.md) to check milestone scope and acceptance criteria.

Recover C# source and managed assemblies from an IL2CPP native image and its matching global metadata.
Accept user-supplied dummy and reference assemblies. Use the optional script identity map to share type identities with asset tools.
Repair and audit exported Unity YAML and asset files in the orthogonal Assets module. Keep Unity Editor and AssetRipper outside the project.
Target Windows AMD64 PE images with IL2CPP metadata versions 27–31 in v0.1. Run the CLI on .NET 11 with RyuJIT.

## Build and test

After the solution exists, run these commands from the repository root with the .NET 11 SDK.

| Command | Purpose |
|---|---|
| `dotnet restore Cpp2Cs.slnx` | Restore the pinned project dependencies. |
| `dotnet build Cpp2Cs.slnx -c Release --no-restore` | Build the CLI and tests. |
| `dotnet test Cpp2Cs.slnx -c Release --no-build` | Run the offline suite. |
| `dotnet run --project src/Cpp2Cs -- --help` | Inspect the CLI contract. |

## Engineering rules

- Use plain English for all code identifiers, diagnostics and documentation. Follow ASD-STE100 principles.
  Write short sentences in the active voice. Cover one topic per sentence. Use common words. Use one technical term for each concept.
  Keep API, instruction and binary-format identifiers exact.
- Use clear names, exact types and direct control flow to show what the code does. Omit comments by default.
  Add a short comment only to explain an essential reason or an external binary or runtime constraint that the code cannot express.
- Use plain data records and static functions to fix documented failures. Add a wrapper or design pattern only if a documented failure requires it.
  Keep format and ABI boundaries small. Use `IBinaryImage`, `INativeDisassembler` and `IAbiLowering` where targets differ.
  Add an interface only when a concrete requirement calls for different implementations.
- Keep tests fast and deterministic. Test observable behavior at the lowest reliable layer. Share synthetic fixtures.
  Choose test cases that cover a requirement or a known failure. Make each assertion at one layer.
  Use an integration test when the behavior depends on two or more components.
- Record an explicit status for each compilable stub, unresolved native call and baselined finding.
- Keep automatic cross-thread memory disabled. Record project decisions in the repository documents.

## Public repository and Git

Use public format names and original synthetic examples. Keep commercial titles, proprietary symbols, binaries and recovered source outside the public tree.
Keep private hostnames, machine paths, credentials, prompts, caches and recovery outputs outside the public tree.
Store application-specific rules in user-supplied JSON outside the checkout. Check fixtures, example output and diffs before publication.

Get explicit user authorization for each commit, push, tag and release. Permission to design, edit, build or test covers only the requested work.
