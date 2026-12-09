using System.Collections.Frozen;

namespace Cpp2Cs;

record ParityRule(string Code, string Severity, string Evidence)
{
    public bool Allows(string priority) => priority == "LOW" || Severity == priority || Severity == "HIGH/MEDIUM" && priority is "HIGH" or "MEDIUM";
}

static class ParityCatalog
{
    public static readonly FrozenDictionary<string, ParityRule> Rules = new ParityRule[]
    {
        new("META_ENUM_VALUE", "HIGH", "An enum member is missing or has a different underlying integer."),
        new("META_FIELD_TYPE", "HIGH", "A declared field is absent or its CLR signature differs."),
        new("META_SERIALIZABLE", "HIGH", "A non-enum type loses Serializable."),
        new("META_SERIALIZE_FIELD", "HIGH", "A field loses SerializeField or SerializeReference."),
        new("META_ODIN_SERIALIZE", "HIGH", "A field or property loses Sirenix.Serialization.OdinSerializeAttribute."),
        new("META_FORMERLY_SERIALIZED", "LOW", "A former serialized name is missing from the field's attributes."),
        new("META_METHOD_OVERRIDE_MISMATCH", "HIGH/MEDIUM", "A reused base slot becomes a new slot (H), or an open virtual becomes sealed/nonvirtual (M)."),
        new("FIELD_MISSING", "HIGH/MEDIUM", "A proven user field access vanishes. H for multiple fields, a stub of at most 20 IL bytes, or a lifecycle/guard field."),
        new("FIELD_MULTIPLICITY_MISMATCH", "HIGH", "Repeated foreign component/object dereferences collapse to one with no explained local reuse."),
        new("BOOL_FIELD_WRITE_MISMATCH", "HIGH", "A bool store flips or a required true initializer disappears."),
        new("INT_FIELD_WRITE_MISMATCH", "HIGH", "A determined integer/enum field store changes after width/sign normalization."),
        new("FLOAT_FIELD_WRITE_MISMATCH", "HIGH", "A determined float store differs by more than 0.001 or a required nonzero initializer disappears."),
        new("INLINED_FOREIGN_FIELD_READ_MISSING", "HIGH", "A field chain used as the receiver of a getter is replaced by another receiver."),
        new("FLOAT_ZERO_GUARD_MISSING", "HIGH/MEDIUM", "A proven field-versus-zero float guard is absent. H when it controls an observable effect, M for other proven guards."),
        new("FLOAT_THRESHOLD_COMPARE_MISSING", "HIGH", "A pre-write non-trivial float or double threshold comparison on a mutated field disappears or moves after the write."),
        new("FIELD_ID_COMPARE_MISSING", "HIGH", "A typed enum or ID field comparison against 2 through 0x0FFFFFFF loses its field/value pair."),
        new("CONST_STRING_MISSING", "HIGH", "A functional literal is missing after classifying all proven sinks."),
        new("LOG_STRING_MISSING", "LOW", "A diagnostic-only literal, exception message or caller-path literal is missing."),
        new("CONST_FLOAT_MISSING", "MEDIUM", "A non-trivial scalar literal is missing after sign-use normalization and relative tolerance 0.0001."),
        new("CONST_FLOAT_MULTIPLICITY", "MEDIUM", "An opted-in compact math body uses a proven non-trivial literal fewer times."),
        new("VECTOR_COMPONENT_MISMATCH", "HIGH", "A getter's single proven vector component differs."),
        new("VECTOR_AXIS_COMPARE_MISMATCH", "HIGH", "Tracked Vector2/Vector3 axis comparisons swap components (.x/.y/.z) on the same source pair or strictly invert canonical comparison polarity on a single-comparison return or guard."),
        new("DIV_OP_MISSING", "HIGH", "Native scalar division lacks matching float division, operator division or equivalent reciprocal multiply."),
        new("ARITH_SIGN_MISMATCH", "HIGH", "Pure add becomes pure subtract or conversely in a compact method (up to 120 native operations and 80 IL instructions, no neg/rem)."),
        new("ARRAY_INDEX_OFFSET_MISMATCH", "HIGH", "Recovered CIL applies a constant +/-1 offset to an argument or field before indexing an array while native indexes directly, or vice versa."),
        new("EDGE_GUARD_MISSING", "HIGH", "A pre-mutation snapshot guarding a transition/event is compared after mutation or the guard disappears."),
        new("CALLEE_MISSING", "HIGH/MEDIUM", "A proven direct, spec, interface or virtual callee disappears after inlining reconciliation. H for critical effects or stubs, M for other proven omissions."),
        new("EXTRA_CRITICAL_CALL", "HIGH", "A complete native body has no counterpart to a fabricated base call or selected critical mutation."),
        new("OVERLOAD_PARITY", "HIGH", "An individually signature-matched overload lacks its own fields or calls despite aggregate coverage."),
        new("DELEGATE_MISSING", "HIGH", "A bound MethodInfo target has no matching ldftn/ldvirtftn target or proved wrapper lambda."),
        new("DELEGATE_ORDER_MISMATCH", "HIGH", "Delegate registrations swap straight-line order or change the key-to-target binding."),
        new("GENERIC_COMP_MISMATCH", "HIGH", "A closed generic component call uses a different proven type argument."),
        new("UNITY_LIFECYCLE_OVERLOAD_MISMATCH", "HIGH", "A component lookup scope, parenting overload/default, or instantiate-with-parent overload changes."),
        new("BUTTON_LISTENER_MISSING", "HIGH", "Lifecycle/event hookup omits an add-accessor, listener target or associated UI field."),
        new("BOOL_ARG_INVERSION", "HIGH", "A proven literal on a single-bool parameter call flips."),
        new("STACK_BOOL_ARG_MISMATCH", "HIGH", "A bool in Win64 physical position 4 or later differs, including omitted optional arguments, or candidate passes UnityEngine.Object::op_Implicit where native passes a literal bool constant."),
        new("CALL_INT_ID_MISSING", "HIGH", "A proven integer/enum ID from 100 through 0x0FFFFFFF disappears from its call slot."),
        new("ENUM_ARG_MISMATCH", "HIGH", "A small enum (0–99) differs at a typed, aligned call site."),
        new("CALL_SMALL_INT_ARG_MISMATCH", "HIGH", "A plain int (0–99) or typed integer dictionary key differs at its aligned site."),
        new("CALL_STRING_ARG_MISMATCH", "HIGH", "A selected string-taking API receives a different literal in the same formal slot."),
        new("CALL_FLOAT_ARG_MISMATCH", "HIGH", "A proven scalar literal in a register, stack slot or complete CFG join differs at a matched call."),
        new("COLLECTION_ADD_LITERAL_MISMATCH", "HIGH", "Complete constant List<T>.Add or HashSet<T>.Add integer/enum literal sets differ between native (including tail-merged multi-predecessor immediates) and candidate CIL."),
        new("ORDER_MISMATCH", "HIGH", "A state write moves across a clear/reset effect."),
        new("BOOL_RETURN_MISMATCH", "HIGH", "A bool return or activation/enabled value flips, or a constant bool stub replaces substantial branching/calls (at least 20 native operations)."),
        new("CONST_INT_RETURN_MISMATCH", "HIGH", "A normalized integer/enum return differs, or a constant stub replaces substantial logic at the same threshold."),
        new("CONST_FLOAT_RETURN_MISMATCH", "HIGH", "A load-and-return constant float/double getter emits a different typed value."),
        new("BRANCH_INT_RETURN_MISMATCH", "HIGH", "Reachable integer/enum literal returns differ in an acyclic multi-exit method."),
        new("SWITCH_INT_RETURN_MISSING", "HIGH", "A proven jump-table return immediate of at least 2 is absent from CIL return values."),
        new("BITMASK_SWITCH_MISMATCH", "HIGH", "A decoded bitmask case of at least 2 disappears from the equivalent CIL dispatch."),
        new("SWITCH_CASE_ID_MISSING", "HIGH", "A chain of at least four compare/jump case IDs of at least 100 loses a case."),
        new("SWITCH_FIELD_WRITE_MISMATCH", "HIGH", "An isolated integer switch case writes a different set of instance fields than native, catching swapped sibling fields."),
        new("BOOL_SHORTCIRCUIT_INVERSION", "HIGH", "Two non-negated bool calls change between conjunction and disjunction."),
        new("BOOL_GUARD_POLARITY_MISMATCH", "HIGH", "A proved constant early exit flips ahead of a computed bool tail."),
        new("BRANCH_CALL_POLARITY_MISMATCH", "HIGH", "A unique predicate controls a unique observable call on the opposite truth arm."),
        new("NULL_ELSE_FALLTHROUGH", "HIGH", "Native traps on a null dereference while candidate CIL guards with `!= null &&` and falls through into a side-effecting else arm."),
        new("NUMERIC_CMP_OP_MISMATCH", "HIGH", "Relational strictness, signedness or floating unordered/NaN behavior changes."),
        new("TEST_BITAND_VS_CMP_MISMATCH", "HIGH", "A boolean bit test becomes an equality comparison."),
        new("RECURSIVE_OPERATOR_CYCLE", "HIGH", "Equality/inequality operators recurse for a null, identical or distinct reference pair. Trace call cycles with symbolic reference identities."),
        new("TRUNCATED_CALLEE_MISSING", "HIGH", "A known managed call in an owned fragment of a partial body is absent."),
        new("ISIL_TRUNCATED_SIZE_GAP", "HIGH", "A partial native body occupies at least 600 owned bytes and at least 20 times the emitted IL size. Count discontiguous bytes once."),
        new("TRUNCATED_STRING_MISSING", "HIGH", "A proven functional literal from fragment scanning is missing."),
        new("TRUNCATED_FLOAT_MISSING", "MEDIUM", "A proven scalar RIP-relative literal from fragment scanning is missing."),
        new("SHIM_METHOD_MISSING", "HIGH", "A selected replacement assembly loses an original method reached by native calls or an engine lifecycle callback."),
        new("SHIM_UNITY_API_MISSING", "HIGH", "Its original observable engine side effect is absent from the replacement's resolved call closure through depth 4."),
    }.ToFrozenDictionary(rule => rule.Code, StringComparer.Ordinal);
}
