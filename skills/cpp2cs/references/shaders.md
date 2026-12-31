# Inspect shader data, lift DXBC and verify shader or material coverage

## Shader inspection

Run `cpp2cs inspect-shaders --in PATH [--shader NAME] [--disasm] [--out FILE]`. Filter by a case-insensitive name substring. Keep the output outside the input. Omit `--out` for stdout. Use `.json` for a `shaders` array.

- **Inputs:** Run `cpp2cs inspect-shaders --in PATH --disasm` on both class-48 Shader and class-72 ComputeShader YAML. Pass one file with any suffix or scan a directory for `.shader`, `.compute` and shader `.asset` files. Match each compute program to its kernel and variant by block number.
- **Duplicate names or GUIDs:** Compare subshader tags, pass states and non-modifiable texture bindings. Compare compiled programs and YAML keyword sets before merging. Two shaders with the same name can differ by an `INSTANCING_ON` variant.
- **DXBC:** Block offsets refer to the compressed blob. Program offsets refer to the decoded block. Check each program's buffer names, byte offsets, sizes, types, resource slots and semantic masks. When Unity 6 strips `RDEF`, `--disasm` matches `m_ParsedForm` names and offsets to each program’s SHEX or SHDR reads. Check the pass name table, subprogram blob index and common parameters if a binding is missing. Hex words preserve unsupported instructions. No DXBC does not imply an empty shader.
- **Vertex displacement and custom surfaces:** Compare `buffers[].variables[].used` (RDEF or a YAML register read) with the active code. Regenerate older reports that lack `used`. Check `inputs[].usedMask` (ISGN) for each vertex variant. A nonzero `mask` alone does not prove a read. Trace the instructions to distinguish `uv.y` from `v.color`.

For example, `m_Index: 16` in a buffer bound at slot 2 maps to `cb2[1]`. A declaration of `cb2[5]` does not prove a read. Check the actual selected lanes. For YAML textures and buffers, trace `bindings[].used` to a sample, gather or load on the matching `tN`. Without disassembly, these declarations do not establish use. Treat unsupported instructions and dynamic indices as gaps, not proof of absence.

## Lift DXBC to HLSL

**Use the compiled math first.** Run `cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json`. Then choose the scope:

- **One stage:** `cpp2cs lift-shader --dxbc shaders.json --shader ExampleCutout --stage ps --out fragment.hlsl`. Omit `--out` for stdout. Select `vs`, `ps` or `cs`. Match a GUID or name without case. An exact match wins. Narrow an ambiguous substring or add `--all`.
- **One variant:** Use `--program 2` for the third entry in that shader's original `programs` array. The stage filter does not renumber entries.
- **Compare variants:** `cpp2cs lift-shader --dxbc shaders.json --all --all-programs --out variants`. Use a directory for multiple results. Without a program option, inspect the cleanest program per stage first. This choice does not identify the active material variant.

Compare program indices, keywords when present, and pass states. Follow each packed semantic through the register swizzles. Check scalar lanes, matrix rows and texture slots against RDEF or the recovered YAML bindings. Resolve raw `cb0[42]` reads against the target pipeline. Review structured buffer strides and every `// UNLIFTED:` instruction. Supply pipeline texture macros and restore pass state, property names and GUIDs. Compile each required variant before the shader gate.

## Shader Recovery Verification Gate

After each reconstruction, check the ten default rules. Run `cpp2cs verify-shaders --project DIR [--dxbc FILE] [--check-constants] [--require-coverage] [--json FILE] [--tsv FILE] [--strict]`. **Zero Metal or Vulkan compile errors do not prove visual fidelity.**

**Mandatory closeout:** Rerun both commands against the original export and final project. Require exit 0 and review all findings and coverage gaps. A source-only or earlier run does not count.

```sh
cpp2cs inspect-shaders --in raw-project/Assets --disasm --out shaders.json
cpp2cs verify-shaders --project repaired-project --dxbc shaders.json --check-constants --require-coverage --json findings.json --tsv findings.tsv
```

Use the root containing `Assets/`. Keep the two optional reports outside it. Without `--dxbc`, label the run source-only. Check `matchedDxbc` against the intended scope and resolve `incompletePasses` before signing off. The checker matches unique GUIDs or exact names. Check `matchedGroups` for distinct program sets. Duplicate names can have more than one group. Trace forwarded texture arguments through includes and macros. Constant checks ignore integer opcodes and proven dead lanes. Inspection lists programs separately from passes. Review mixed variants manually. Check unresolved includes, external helpers and `UsePass` in the target project.

Read `incompletePasses` as a coverage warning, not a count of skipped passes. If the package supplies `Vert` in URP `Blit.hlsl`, check the local `Frag` results for discard, premultiplication and pixel reads. Do not infer vertex coverage from those results. For instanced VFX, follow multiline entry points, macro aliases, nested includes and both `INSTANCING_ON` and `PROCEDURAL_INSTANCING_ON` branches. Missing-resource checks need a complete, nonempty stage group across passes. Inspect empty stages, generated surface shaders and unavailable includes manually.

| Code | Action |
|---|---|
| `SHADER_CONST_MISMATCH` | Opt in with `--dxbc shaders.json --check-constants`. MEDIUM, or HIGH with `--strict`. Compare missing distinctive literals with the original `l(...)` operands. Check reachable includes on complete stages. Check arithmetic on numeric literals, including referenced constant arrays. The check folds parentheses, signs, `+`, `-`, `*` and `/`. |
| `SHADER_LINEAR_CONTRAST_MIDPOINT` | HIGH. Pixel DXBC uses ±0.21763764. In the reachable fragment, use `(rgb - 0.21763764) * _Contrast + 0.21763764`. The Linear midpoint is `0.5^2.2`. Check dark tones on the GPU. |
| `SHADER_MISSING_DISCARD` | HIGH. Restore `clip()` or `discard` for the indicated pixel variant. If the gate cannot compare any pixel variant of an opaque AlphaTest forward pass, it checks the fragment for clipping. |
| `SHADER_EXTRA_DISCARD` | HIGH. Check the extra `clip()` or `discard` under the reported keywords. Review multiple passes and unresolved guards manually. |
| `SHADER_VFX_BUFFER_MISSING` | HIGH. Restore structured and byte-address buffer reads before computing vertex positions. Check the live effect. |
| `SHADER_UNUSED_DXBC_TEXTURE` | HIGH. Trace each RDEF or YAML texture slot to a sample, gather or load. A ShaderLab property or sampler declaration is insufficient. |
| `SHADER_UNUSED_DXBC_UNIFORM` | HIGH. Trace each custom `used: true` variable into a reachable expression. Restore missing factors such as `_GlobalWindScale` and `_MinWind`. Declarations do not count. Ignore the ShaderGraph engine flag `_AlphaToMaskAvailable`. |
| `SHADER_VERTEX_INPUT_MISMATCH` | HIGH. Compare the mask source with every `vs_5_0` input signature. Check for a missing UV read before adding a vertex color stream. An unread copy into a shared varying does not count. |
| `SHADER_PREMULTIPLY_ALPHA_MISSING` | MEDIUM. For `Blend One OneMinusSrcAlpha`, compare output RGB and alpha. Check for an already premultiplied texture before adding a multiply. Unknown DXBC does not establish either convention. |
| `SHADER_MISSING_FORWARD_PLUS` | HIGH. For `m_RenderingMode: 2`, check `#pragma multi_compile _ _CLUSTER_LIGHT_LOOP`, `LIGHT_LOOP_BEGIN` and the original `_ADDITIONAL_LIGHTS` variants. Confirm the active renderer. |
| `SHADER_UNDECLARED_MATERIAL_KEYWORD` | MEDIUM. Follow `m_Shader` to the matching GUID. Compare `m_ValidKeywords` with `shader_feature*` and `multi_compile*` pragmas including local includes. Engine globals do not need per-material declarations. |

Exit **0** means the selected gates passed. Exit **2** means a HIGH finding, any finding with `--strict`, or a coverage failure with `--require-coverage`. Read JSON `items` or TSV columns `code`, `severity`, `path`, `shader` and `detail`. Correct inputs on exit 1. Investigate tool or I/O failures on exit 3. Rerun after repairs and compare target GPU output.

## Coverage ledger

Use `--json FILE` on both lift and verification. Compare `coverage.total_shaders`, `dxbc_matched`, `incomplete_passes`, `unlifted_marker_count` and `compute_shaders_seen`. Add `--require-coverage` to block on gaps. Lift all required variants with `--all-programs`. Verification counts compute sources but cannot prove their behavior. Compare the result on the target GPU.
