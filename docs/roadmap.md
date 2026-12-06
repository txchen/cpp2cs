# Build Core roadmap

Deliver four vertical slices on .NET 11. Each slice starts at a CLI verb and ends with output whose correctness can be checked against a known synthetic input. [Architecture](architecture.md) defines the CLI grammar, evidence rules, parity IDs and report formats. All times below are proposed acceptance budgets. Stage 2 supplies no implementation or timing measurements.

## Measurement and test policy

Use Release builds on a named machine with at least four physical CPU cores, 16 GiB RAM and local SSD. Record CPU, OS, host architecture, SDK patch, fixture digest, target layout and method count. Restore/build and fixture generation happen before timing. For CLI budgets use the median of five fresh processes after one filesystem warm-up. For warm in-process timings use p95 over 30 measured iterations after five warm-ups. Include parsing, analysis and output I/O in CLI time. Time Roslyn replacement **through PE emit and CIL comparison** separately. Checked results and candidate counts must match between runs. Time provider calls separately using the deterministic fake in CI. Real network latency has no release threshold.

Use four fixed workloads. Freeze their contents at the milestone that introduces them and report changes explicitly.

| Workload | Contents |
|---|---|
| Small | One original synthetic PE/metadata pair, one target assembly, one small dependency and at most 32 MethodDefs. Includes a double literal whose low 32 bits are zero. |
| Dispatch | At most 256 synthetic methods across two target images and one reference DLL, with generic sharing, interface/virtual calls, tables and cold fragments. |
| Scale | A generated 3,000-method, 300-type assembly and a fixed dependency. Use a repeatable mix of 1,500 constant/accessor methods, 900 constructor/straight-line methods, 300 simple guards and 300 complex methods. Distinct signatures force real decoding and emission. |
| Repair | One 32-method assembly with two changes to the same type and a generated sibling family. Scripted client responses exercise success and non-convergence. |

Keep tests fast, deterministic and behavior-focused at the lowest reliable layer. Prefer one reader/contract assertion for a byte-level fact. Use native bytes plus compiled CIL when a bug crosses the native/managed boundary. Reserve subprocess tests for actual command routing, artifacts and exit codes. Reuse inputs across milestones. Avoid speculative edge-case matrices and duplicate assertions at multiple layers. Use self-explanatory names and code. Comment only an essential reason that code cannot express. Keep automatic cross-thread memory disabled.

## M1 — Build Core, one verified method

Build the solution, CLI, one test project and one offline path through `inspect → scaffold → slice → lift --tier 0 → verify`. Accept one public synthetic v27-layout pair, one original dummy and one explicit reference. Read only the header/tables, registration prefix, module token lookup and PE sections needed to identify and bound a single static double getter. Decode its AMD64 load/return with Iced. Generate a compilable declaration, replace its placeholder with the typed constant, emit with Roslyn and compare the emitted `ldc.r8` and return through `MetadataReader`. Implement the three format seams where this path actually crosses them.

### Acceptance criteria

- A fresh invocation prints the expected original image/token and RVA. A bad metadata magic or out-of-bounds table fails with exit 1 and identifies the table. Leave unsupported layouts explicit during M1.
- Starting with an empty recovery directory and no network or keys, the five commands produce a skeleton, slice, source and working DLL. Verify the exact PE with a one-method scope. The correct getter passes with exit 0. Replacing its return with zero gives exit 2 and `CONST_FLOAT_RETURN_MISMATCH` with expected/actual values. A throwing placeholder stays open.
- The test observes the CIL in an emitted assembly and the CLI status. The final success does not depend on an external compiler process, Unity installation or model client.
- **Runtime budgets.** Small `inspect` ≤ 0.5 s, `slice` ≤ 0.5 s, selected `lift` and `verify` each ≤ 2 s. M1 offline tests ≤ 5 s of test execution on the reference machine.

Stop M1 at this boundary. Full metadata coverage, generic slot recovery, complex control flow, model clients and distribution work have gates below.

## M2 — Complete PE64 inputs and offline lifting

Complete v27–v31 layout selection, registration search, generic types, usage decoding, unwind ownership, ABI lowering and enriched CFG. Build scaffolds for all representable declarations, including nested and generic types, attributes and reference overloads. Implement the T0a–T0h classifiers, pseudo-C# drafts and optional identity map. Implement the field/return/call evidence exercised by this slice. During development report unopened parity obligations as incomplete until M3 supplies the full check set.

### Acceptance criteria

- Public fixtures exercise the 32- and 36-byte method strides, distinguish both generic-table offsets, reject an ambiguous registration and recover owned discontiguous ranges. Document the fixture's original metadata header integer, layout and native subversion provenance. A single version-number branch or one sample per integer is insufficient evidence for subversion compatibility.
- Two clean tier-0 runs on Dispatch produce identical source, drafts, GUIDs and report contents. A method with a deliberately opaque effect keeps a throwing placeholder, an annotated draft and an open obligation. An unsupported handler takes the same route. A valid registration table with eight callbacks recovers all eight key/target associations in order. An unresolved target leaves the table open.
- Scale compiles every scaffold. Count every MethodDef exactly once by outcome, with T0b plumbing linked to its owner. Publish measured eligibility and verified counts separately. The 55%–73% research estimate is a planning range, never a per-input hard pass threshold.
- **Runtime budgets.** Dispatch inspect plus slice ≤ 1 s each. Scale scaffold ≤ 5 s, whole Scale tier-0 lift ≤ 15 s, peak working set ≤ 1 GiB. Batch independent deterministic edits by type/assembly for emission. The time limit includes compiling the batch.

## M3 — Gate publication on parity

Finish the catalog and eight false-positive rules, depth-3 CIL closure, overload/generated pairing, middleware depth-4 side-effect check and complete review/baseline contracts. Implement source and precompiled-DLL verification. Publish matching source/DLL snapshots only under the eligibility rules in the architecture.

### Acceptance criteria

- Every catalog ID has an implemented comparison, defined evidence precondition and an exercised discriminator at its lowest reliable layer. For codes with no natural case below, use a small expected/actual contract pair (for example a lost serialized-name attribute or a missing middleware method). Keep one registry coverage assertion for the full ID list. Include the separate size-gap diagnostic.
- The 21 v0.1 synthetic cases below pass on valid inputs and detect their named behavior changes or correctly abstain where specified. Reordered branches, renumbered siblings, shared RVAs, constructor zeros and checked log-array reloads produce no false finding. Exercise abstention by removing one required witness from an existing fixture.
- A known finding, a new finding and a resolved finding produce distinct baseline counts. A changed input/policy is rejected. A matching baseline never grants verified status. Results keep the evidence for an isolated failing overload even when its owner aggregate matches.
- A full clean source run writes verified source and corresponding DLLs. A partial run, failing edit, opaque method, or check against prebuilt DLLs cannot publish a new verified source snapshot. Rechecking edited source invalidates stale workspace approval.
- **Runtime budgets.** On Scale, cold whole-scope source verify ≤ 8 s and verify of its existing DLL ≤ 4 s, including open-method reporting. Warm one-type replacement, whole-assembly emit and affected-method comparison on Repair ≤ 200 ms p95. Peak working set on Scale ≤ 1 GiB.

## M4 — Bounded model repair and v0.1 packaging

Connect an explicit `IChatClient` to the same compilations and parity gate. Add the SQLite response cache, repair prompt and release packaging. For current releases, run the commands on Linux x64 and macOS Arm64 over the same Windows PE target.

### Acceptance criteria

- An in-process fake client first returns a type error, then a compilable parity mismatch, then a passing candidate with `--attempts 3`. Inspect each next request for the relevant compiler span or expected/actual witness. A permanently wrong response stops within two calls by default. The last accepted source survives, exit is 2 and the review item records attempts and remaining evidence.
- Replay from a warm cache makes zero provider calls and still compiles and verifies the candidate. Change the native slice, dependency, policy or model identity and demonstrate a cache miss at the key-builder layer. Two accepted edits to one type both survive. Retrying after an interrupted insert cannot read partial response text.
- Install the local tool package from a local feed into a fresh tool directory. On each supported host RID, execute the self-contained compressed single file on Small and open the bundled SQLite database through the Repair path without a separate SDK. Include an arm64 JIT host. Record host/RID separately from the Win64 target. Installation, execution and verification all need evidence before release.
- Cover each advertised PE/metadata layout with redistributable native pairs of known provenance or a documented local acceptance run recording only anonymous layout facts and results. Include v27.1 and v31-family Win64 end-to-end runs plus a v29-layout run. Keep missing layout coverage open on the release checklist. A v0.1 unknown method stays in review. An unexplained registration or ABI mismatch for an advertised layout blocks that support claim.
- **Runtime budgets.** On Repair, cold local fake-client recovery with three attempts ≤ 3 s. Cached end-to-end replay ≤ 2 s with zero network calls. Total offline suite ≤ 30 s excluding restore/build and per-RID packaging. Keep the larger Scale timing and host installation checks in release validation.
- Linux ELF64 SysV AMD64 support (Case 21, `.eh_frame`/LSDA landing pads, SysV ABI lowering) shipped in v0.6.0. Planned ARM64 targets (Android ELF AArch64 and iOS Mach-O arm64) follow while keeping the existing IR, emitter and parity suite unchanged.

## Synthetic case ownership

Numbers preserve the public research case mapping. Types describe original fixtures the project can distribute. Keep C# source, relevant native bytes/metadata or a reproducible original fixture recipe, and expected observable behavior together. Use one correct input and the smallest discriminating mutation when necessary. In this table **unit** means one decoder, lowering or comparison boundary. An **integration** test uses the cooperating layers necessary for that failure. Only case 1 needs to repeat the entire command chain.

| # | Milestone / layer | Fixture and discriminating observation |
|---:|---|---|
| 1 | M1 CLI integration | `DoubleConstReturnSample` returns 1.0d from eight bytes. A zero return yields the float-return finding after Roslyn emit. |
| 2 | M2 unit, typed stores | `ConfigDefaultsSample` assigns 1000, 0.5f and a signed all-bits mask. Recover each destination's declared width and value from immediate stores. |
| 3 | M2 integration, scaffold → metadata | `VirtualSlotBase/Derived` overrides a base slot. Turning the override into a new slot changes metadata and yields the override finding. |
| 4 | M2 unit, interface lowering | A ten-member `IStageController` resolves an action to slot 3. A slot-4 call yields a different method identity. |
| 5 | M2 unit, interface lowering | A generic roster getter and a 24-byte bounds getter resolve with ordinary and hidden-buffer invoker frames. Verify receiver and result binding. |
| 6 | M3 integration, iterator and dispatch | A pile iterator calls a multi-argument virtual insert from `MoveNext`. Pair that body and identify the same slot and receiver across incoming paths. |
| 7 | M3 integration, indirect call parity | `ViewSynchronizer` calls a cached virtual method pointer. Replacing removal with a fabricated reparent effect exposes the missing and extra call. |
| 8 | M3 unit, receiver contract | A projected view reads through a foreign singleton's anchor. Substituting the current instance loses the receiver chain even with an identical getter name. |
| 9 | M3 unit, numerical comparison | A cone query guards zero range and divides floats. Accept the supported reciprocal form. Altering the guard's unordered comparison changes the predicate. |
| 10 | M3 unit, predicate and slots | A channel helper with optional bool/float arguments bit-tests two booleans. Equality disagrees when both are false. |
| 11 | M3 unit, CFG comparison | A hazard controller chooses a float field write after an interface getter. Swapping physical blocks preserves the fact. Reversing the truth arm changes it. |
| 12 | M3 unit, arithmetic contract | A threshold action snapshots health before mutation and compares with a rounded percentage. Compare the pre-write value and division on their actual path. |
| 13 | M3 integration, generated CIL | A two-await sequence captures its owner, duration and string. Renumber the generated siblings, then mutate the paired duration. Only the intended body fails. |
| 14 | M3 unit, operator cycle | A handle wrapper uses reference identity for null checks. Calling its overloaded equality from that check produces a reachable recursion cycle. |
| 15 | M2 integration, registration → call contract | An external tween-like synthetic API has an enum overload, float duration and captured callback. A decoy generic pointer table fails the highest-index test. Resolve the closed signature, duration and delegate. |
| 16 | M3 integration, call-site alignment | Two camera calls in opposing arms pass different enum and fifth-or-later bool values. Swap physical arm order and retain the same associations. Change one stack bool and report that arm. |
| 17 | M2 unit, XMM provenance | A layout calculation broadcasts lane 1 with `shufps 55h` and reuses a scale constant three times. Retain y and its literal occurrence counts for parity. |
| 18 | M2 unit, switch CFG | One direction mapper has dense table dispatch and sparse `test`/`bt` equivalents. Assert the recovered case-to-return mapping and default. |
| 19 | M2 integration, physical ownership | Two evaluator overloads include a 40-case switch and a chained cold fragment. A string/case in that fragment belongs to exactly the originating overload. |
| 20 | M3 integration, overload comparison | A wraparound clock predicate has forwarding int and string overloads. Mutate one inclusive midnight boundary and report that signature. |
| 21 | v0.2 integration, ELF/SysV | A drag-release callback consumes packed Vector3 in XMM0/XMM1 with SysV integer registers and an exception landing pad. For v0.1 the format selector reports unsupported ELF. Reserve the positive ABI/landing-pad test for v0.2. |
| 22 | M2 integration, table → source | `RecordSerializer` binds eight synthetic keys to captured field readers in its static constructor. Compare ordered key-to-delegate mappings and keep a partially proved table in review. |

Use the same fixtures for later model, packaging and baseline checks. M4 introduces a deterministic client and deployment checks, with no new corpus of game binaries.
