# Unity 6 static gates

Run these checks on the staged project alongside [asset repair and audit](asset-repair.md). They include manual checks that `audit-assets` does not certify. Record the files checked and any gaps. Inspect binary assets with a serialized asset reader or the Editor. Do not count skipped files as clean.

## Before reimport

Run `cpp2cs audit-assets --project DIR` with the target package versions. Resolve [clipped sprite outlines and unconsumed package fields](asset-repair.md#metadata-drift) before opening scenes. Compare any custom engine or URP fields with the original bindings. A clean import log cannot show that Unity used them. Reimport and rerun the audit. Require zero unexplained findings for both checks.

## URP 2D migration

Before importing legacy scenes, run `cpp2cs audit-assets --project DIR --report audit.json`. Keep the report outside the project. Use the embedded package or the matching package cache. Add `--package-cache DIR` for an external cache. Record the URP version and source location. Missing source is a coverage gap, not evidence that migration is safe.

- **`URP_FREEFORM_TESSELLATION_DISABLED`:** Match 2D Common to the runtime assembly's version threshold. Confirm that `GenerateShapeMesh` calls the tessellator. Check the solid center as well as the border.
- **`URP_LIGHT2D_FALLOFF_OFFSET_IGNORED`:** Trace the offset to mesh positions or the shader vertex calculation. Test horizontal and vertical offsets separately. Check both batched and unbatched rendering.
- **`URP_POINT_LIGHT_COOKIE_MIGRATION_LOSS`:** Compare the sprite GUID and file ID before and after deserialization. Preserve the existing cookie when the deprecated slot is empty. Changing the version alone can bypass other upgrades.
- **`URP_RENDERER_FEATURE_UNBOUND`:** Restore each feature slot and script (HIGH). Resolve its active shader and material references (MEDIUM). Inspect local sub-assets and external feature assets. Check each quality level in the Player.

Repeat the audit after reimport. Require zero unexplained findings for all four codes. Verify the rendered result separately; the audit cannot detect a feature removed from the list without a trace.

## Multi-sprite atlas fileIDs

1. Index each multi-sprite texture by its `.meta` GUID. Collect the raw signed `internalID` of each sprite. Keep the exact decimal text or use signed 64-bit integers. Floating-point conversion can change an ID.
2. Resolve every external sprite reference in `.prefab`, `.asset` and `.unity` files by `(guid, fileID)`. Check the imported sprite sub-assets, not just the texture GUID. Exclude null references (`fileID: 0`). Investigate missing IDs separately from duplicate names.
3. If distinct IDs share a sprite name, Unity 6 can collapse the name lookup on import. In the texture `.meta` only, give each colliding sprite a unique `<name>__<id>` using its raw ID. Match rows by ID, not list order. Update all three locations:

   | Location | Change |
   |---|---|
   | `internalIDToNameTable` | Update the name in `second` for the matching Sprite ID in `first`. |
   | `spriteSheet.sprites[].name` | Rename the entry with that `internalID`. |
   | `spriteSheet.nameFileIdTable` | Give each ID its own name key. Rebuild lost entries from the sprite rows. |

4. Preserve the GUID and every raw `internalID`. Require zero edits to referring assets. Check name-based runtime lookups before accepting a rename. Reimport, compare the imported IDs with the original set and rescan references. Require **0** dangling external sprite `fileID`s and **0** `conflicting FileId` warnings in both Editor and build logs.

## URP transparent and particle materials

- Scan URP `.mat` files for unmigrated `version: -1` records. For `_Surface: 1`, flag a missing `_SURFACE_TYPE_TRANSPARENT` keyword or either missing alpha factor (`_SrcBlendAlpha`, `_DstBlendAlpha`). Resolve the active shader and check its property and keyword declarations before changing a material.
- Compare the intended blend mode with `_SrcBlend`, `_DstBlend`, both alpha factors, depth writes and render queue. The URP upgrader can override custom blend factors. Run it on a copy and compare the effective state after reimport. Do not apply standard alpha blending to additive or premultiplied particles. A version edit alone does not migrate a material.
- Resolve every flagged material. Inspect the serialized materials and shader variants in the final shipping bundle binaries, not just the source YAML. Render overlapping particles over light and dark backgrounds in the target Player. Check for opaque edges, lost glow and incorrect occlusion.

## Quit lifecycle

Audit every `OnDisable`, `OnDestroy` and `OnApplicationQuit` that uses a singleton or object pool, including indirect calls. Start with `UNITY_TEARDOWN_UNGUARDED_SINGLETON` from `audit-assets --portability`. Check standalone paths manually.

- Verify that a quit signal such as `Application.quitting` sets a flag before teardown. Check the flag before requesting services or returning objects to a pool. Never call a lazy `Instance` getter to test existence. It can recreate a service during shutdown.
- Check the cached owner and pool root independently of the quit flag. Scene unload can destroy the root first. Use Unity lifetime checks for `UnityEngine.Object`; `?.` only checks managed null. Make local cleanup safe to repeat. Still unsubscribe from live publishers.
- Test normal disable, root-first destruction, scene unload and [Player quit](runtime-qa.md#first-native-player-tour). Require no service recreation, returns to destroyed pools or teardown exceptions.

## Zero-NIE cleanup

Inventory `NotImplementedException` (NIE) placeholders in the shipping scope. Run [project reachability](reachability.md#zero-stub-gate) first. Recover live behavior from evidence. For IL2CPP, [inspect slices and bindings](offline-lift.md#il2cpp-recovery-pitfalls-checklist) before editing. For approved scope cuts, distinguish two cases:

1. **Dead leaf:** Delete the file and its `.meta` only after proving zero references to its GUID, zero serializer dependencies and zero code references. Check binary assets, saved type names, reflection, callbacks and dynamic loads. An empty call path alone is insufficient. Keep the file if any check is incomplete.
2. **Signature still required:** Retain the type, signature and serialized layout. Only for a proven out-of-scope path, replace the placeholder with the documented neutral behavior, such as an empty optional notification. Record the scope cut as a [modification](provenance.md), not recovered behavior. Test that supported paths do not depend on it. Never mask a live stub with a default return or a different exception.

Preserve original `NotSupportedException` guards and their normal paths. Recompile and compare the declared field layout against the original declarations: names, types, order and serialization attributes. Rerun [full verification](parity.md) and [reachability with `--zero-nie`](reachability.md#scope-trims). Require zero NIE placeholders in the shipping scope. Report intentional differences separately; cleanup does not prove parity.
