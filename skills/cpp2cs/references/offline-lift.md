# Lift offline, fill stubs, inspect slices or request model repair

## Offline recovery and incremental stub filling

`lift --tier 0 --out DIR` and `lift --tier 1 --out DIR` run offline without a model. Every lifted body must compile cleanly with Roslyn and pass all enabled parity checks with zero findings on that method; any body that fails either check is automatically reverted to its throwing placeholder.

Check the draft before treating a cold call as application code. On Win64, cpp2cs can identify the internal tagged-slot resolver without an exported metadata initializer. This includes a v27–31 resolver that caches string literals. A static access can follow a reload of the same class slot. A receiver guard can precede a tail call through a proven null-throw path. It keeps the guard open if it cannot prove the helper, the slots or the register widths on every continuation path. Keep any unresolved initialization call in review.

On Win64, check both GC exports before interpreting a reference store without a barrier call. `il2cpp_gc_has_strict_wbarriers` must return false. `il2cpp_gc_wbarrier_set_field` must only store the reference and return. This proof covers direct instance setters, static setters with a saved argument and string defaults before a custom base call. Use a fresh lift for defaults that require field initializers. For a cold null check, follow the receiver through method slot loads and any saved-register restore.

For `new T(...)`, trace the class slot, the allocation result and the constructor receiver. Check the method spec for a closed generic type. Confirm that later calls and returns use the same object. Check that pre-base object defaults follow declaration order. For a move between the class load and the flag test, check the next static use against the class slot. A call alone does not force initialization of a `BeforeFieldInit` type.

Supported Tier-0 shapes include:
- Scalar, 8-bit boolean, float/double zero, enum, string and `null` constant returns.
- Unchecked Int32 returns from a proven `lea` on register arguments or two ordered instance field reads combined by addition, subtraction, multiplication or bitwise operations. Unknown registers and ambiguous fields stay open.
- Empty void methods and static constructors (`ret` or `ret 0`, excluding methods with `out` parameters).
- Straight-line constructors with direct or tail-call `base(...)` / `this(...)` chaining, shadow-space saves, field defaults and GC write-barrier stores (for a custom parameterless base, use field initializers only when one instance constructor owns the defaults). A parameterless constructor can recover Boolean, integer, float, double, enum and string defaults even if the compiler removes the `System.Object` call.
- Instance and static field getters, single/multi-field setters (including MSVC GC write barriers), negated boolean getters and single-block field comparisons (preserving signed/unsigned semantics, raw null checks via `is null`/`is not null` for overloaded equality types and NaN-safe float comparisons).
- Compiler-generated event `add_`/`remove_` CAS loops (`Delegate.Combine`/`Delegate.Remove` with a proven `lock cmpxchg` helper), emitted as field-like events when both accessors prove on the same-named backing field, or as explicit `Interlocked.CompareExchange` loops for distinct backing fields.
- Straight-line 1–3 call forwarders (ordinary methods, properties, events, conversion operators and tail calls) with proven `[null-trap]` receiver dereference guards.

Tier 1 first runs Tier 0. On Win64 it can also recover longer call chains and bounded acyclic control flow. This includes shared return blocks and MSVC jump tables with a copied or sign-extended index. The summary reports early returns (`T1a`), short-circuit and conditional returns (`T1b`), diamonds (`T1c`), lazy caches (`T1d`) and switches (`T1e`). The structured pass accepts up to six branches, 32 blocks, 160 instructions and 12 non-barrier calls. Check `needs-review.json` for unresolved helpers, unsupported effects and failed proofs. Both tiers compare the emitted CIL with the deterministic proof and require all native evidence to be accounted for.

On an existing partially recovered workspace, run `lift --tier 1 --fill-stubs --out DIR` or `lift --tier 0 --fill-stubs --out DIR` (optionally with `--assembly` and parity switches such as `--check-extra-game-calls`). `--fill-stubs` loads all `.cs` files in each target assembly's source directory (including split `partial class` files), replaces only exact `throw new NotImplementedException();` placeholders (and auto-property `{ _ = field; throw new NotImplementedException(); }` stubs) via Roslyn syntax-tree rewriting, preserves all recovered bodies, comments, `using` directives and formatting, and automatically reverts any newly filled method that causes a compile error or parity finding.

Use `--stats` to rank rejected bodies. Check `selected = declaration_only + lifted bodies + sum(liftRejections)`. Reversions are part of the histogram. A retained body can still need declaration review. For `--fill-stubs`, count only newly filled bodies. Inspect the draft before treating a shape as the cause. A compile or parity rejection takes priority over a shape label.

## Inspect and submit

Run `slice --method KEY` with the native pair. Repeat the option or use `--methods-file FILE --out DIR`. The command writes one file per distinct key. Use `--compact` for short hexadecimal RVAs and fewer repeated instructions. Use the full slice for operand checks.

Add `--context` for field offsets, enum aliases, direct callee signatures, available parameter defaults and generated members. A default does not prove the argument at a call. Check each ABI position. Add `--pseudo` to read structured branches and simple loops. Follow explicit jumps, `native(...)`, raw guard paths and unknowns by RVA. Compare each generated child separately. For `MoveNext`, follow state dispatch through shared cleanup and exception paths. Inspect unassigned blocks. Do not guess a missing state.

For repeated checks, [preview edits in memory](parity.md#preview-method-edits). Pass complete files for previews. Submit a body or matching declaration with `apply --out work --method KEY --candidate FILE`. Use `--candidates FILE` for batches. Recheck the [whole selection](parity.md).

## Model repair

The model receives the compact pseudo-C and context view. It is evidence, not proof. Use `--timings` to separate native extraction, Roslyn emit and parity time from other work. Model requests count toward `otherMs`.

Match native null handling faithfully when lifting from `slice` drafts. Treat `[null-trap]` branches as compiler-generated null dereference checks, not business logic. Do not invent speculative `!= null &&` guards inside `if (...) ... else ...` conditions that route `null` into the `else` branch, and do not add silent `?.` or default fallbacks in setters or constructors that allow partial collection mutation. Preserve what happens on null, including any writes before the return or throw.

A host agent can run `apply --method KEY --out DIR --candidate FILE` with the same inputs and policy as `verify`. Submit one block, a matching method declaration, or its matching enclosing type with only the selected method. A single C# fence is allowed. Exit 2 leaves source and assemblies unchanged. Read `needs-review.json` before another attempt. Run full `verify` after success.

For batch input, replace `--method` and `--candidate` with `--candidates FILE`. Use this JSON shape:

```json
{"schemaVersion":1,"items":[{"method":"Sample.dll!0x06000001","code":"{ return 1; }"}]}
```

A failed item does not undo accepted siblings. Check `needs-review.json` after exit 2. Verify the complete assembly set after editing.

For model repair at tier 1 or 2, omit `--fill-stubs`. Tier 1 with a provider runs Tier 0 followed by acyclic model repair. Tier 2 requires a provider. Use `--chat-client auto` to select codex, claude or pi on PATH, in that order. Select the name directly to require one CLI. Omit `--model` for its configured default. For a loopback Ollama server, use `--chat-client ollama --model ID`. Set `OLLAMA_HOST` to change the default port 11434.

Use `--tier 1` or `--tier 2` with `--chat-client openai --model ID`. Set `OPENAI_API_KEY` for remote calls. It is optional on loopback. `OPENAI_BASE_URL` defaults to `https://api.openai.com/v1`. Use HTTPS for remote services. Confirm permission to send declarations and native slices before calling a provider.

For a trusted local provider, pass `--chat-client 'ASSEMBLY_PATH#FULL_TYPE'`. Supply sibling DLLs beside the adapter. Share the host's Microsoft.Extensions.AI.Abstractions contract. Expose `public static IChatClient Create()`. Honor the model in chat options. Return a complete candidate with `ChatFinishReason.Stop`. To distinguish generation settings in the cache, expose `public static string SettingsFingerprint()`. Return a stable nonempty string without secrets. The default is `provider-default`.

Use `--attempts 2` (default) or `--attempts 3` for the total calls per body. Keep the SQLite response cache private. Set `--cache FILE` to change its location from `DIR/cache.sqlite`.
