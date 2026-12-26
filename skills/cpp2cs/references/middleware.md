# Check runtime middleware, data decoders and audio shims

## Closed-source runtime middleware contract gate

Hand-recovered runtime engines (FSM schedulers, 2D sprite animators, audio shims and expression evaluators) carry high blast radius. Do not accept compile-only shims.

1. **Native-slice contract audit.** Slice every scheduler tick, transition dispatch, event hook and expression evaluator entry point. Verify state order, re-entrancy, null handling and locale-invariant parsing (`CultureInfo.InvariantCulture`).
2. **Fast standalone offline unit tests (`< 1s`).** Build a small host-runnable test harness outside Unity Editor that exercises state transitions, loop boundaries, animation frame events, parameter routing and expression evaluation. Run it after every edit and require sub-second green execution before Unity integration.

## Silent-Degradation Recovery Playbook

1. **Shader fidelity.** Run the [shader gate](shaders.md#shader-recovery-verification-gate) even after a clean Metal or Vulkan build. Check Unity 6 YAML reads when RDEF is stripped, ISGN vertex color, pixel discard and `.mat` keyword coverage.
2. **Middleware decoders.** Inventory every serialized discriminant and enum value present in FSM, dialogue and save data. Map each value to its recovered decoder `switch` case. Exercise the branch. Require 100% coverage of observed values and zero silent defaults.
3. **Data-driven audio shims.** [Decode bank tables](#data-driven-audio-and-middleware-shims) into a generic multi-track mixer. Do not infer behavior from event names. Verify event loops beyond the sample boundary, Timeline audio playback, explicit non-spatial 2D routing and dedicated `AudioListener` ownership. Change parameters during playback. Confirm attenuation and filtering respond.
4. **AssetRipper metadata drift.** Run `audit-assets`. Check Linear LUT, normal and mask importers for `sRGBTexture: 0`. Compare AnimationClip `m_LoopTime`, Light `m_RenderingLayerMask`, TagManager SortingLayers and the Physics2DSettings CollisionMatrix with the original settings. [Triage the three automated checks](asset-repair.md#metadata-drift).

### Data-driven audio and middleware shims

Decode the binary bank or container tables. Check record counts, offsets, sizes and references. Join event IDs to tracks, clips, loop points, gain curves, routing and parameter ranges. Feed those records to one multi-track mixer. Event-name substrings are not routing rules. Report unknown records and missing IDs. Exercise every observed record type. Measure concurrent tracks, loop boundaries and gain changes while playing.
