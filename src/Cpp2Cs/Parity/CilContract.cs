using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using OpAccess = Iced.Intel.OpAccess;

namespace Cpp2Cs;

static class CilContract
{
    record State(FrameValue?[] Stack, FrameValue?[] Locals);

    public static MethodContract Read(PEReader pe, MethodDefinitionHandle handle, string? owner = null, BoundArgument[]? arguments = null, Func<string, int?>? slot = null, string[]? methodArguments = null, string[]? typeArguments = null, CilBody? decoded = null, Func<CallSite, FrameValue?>? stringResult = null, Func<FrameValue?, FrameValue?, FrameValue?>? stringJoin = null, Func<CallSite, bool>? stops = null, IReadOnlyDictionary<string, (string DeclaringType, string Field, string FieldType)>? inheritedFieldReads = null)
    {
        var metadata = pe.GetMetadataReader();
        var names = new CallNames(metadata, [.. methodArguments ?? []], [.. typeArguments ?? []]);
        var definition = metadata.GetMethodDefinition(handle);
        var signature = definition.DecodeSignature(names, default);
        var referenceParameters = definition.DecodeSignature(ReferenceKind.Instance, default).ParameterTypes;
        HashSet<string> referenceOrigins = new(StringComparer.Ordinal);
        for (int p = 0; p < referenceParameters.Length; p++)
            if (referenceParameters[p]) referenceOrigins.Add($"arg{p}");
        string type = names.GetTypeFromDefinition(metadata, definition.GetDeclaringType(), 0);
        string image = metadata.GetString(metadata.GetModuleDefinition().Name);
        uint token = (uint)MetadataTokens.GetToken(handle);
        var contract = new MethodContract($"{image}!0x{token:X8}", names.Method(handle)!, 0, new(image, type, token, signature.GenericParameterCount, owner));
        if (definition.RelativeVirtualAddress == 0) return contract;
        var body = decoded ?? CilBody.Read(pe.GetMethodBody(definition.RelativeVirtualAddress), metadata);
        if (body.Instructions.Length == 0) return contract;
        Dictionary<int, int> indices = body.Instructions.Select((i, n) => (i.Offset, n)).ToDictionary();
        Dictionary<int, State> inputs = [];
        Queue<int> queue = [];
        Dictionary<int, SlotUse> usages = [];
        Dictionary<int, CallSite> calls = [];
        Dictionary<int, FieldAccess> fields = [];
        Dictionary<int, ReturnSite> returns = [];
        Dictionary<int, FrameValue?> retValues = [];
        Dictionary<int, LiteralUse> literals = [];
        Dictionary<int, Obligation> unknowns = [];
        Dictionary<int, NumericOperation> operations = [];
        Dictionary<int, ScalarOperation> scalarOperations = [];
        Dictionary<int, Predicate> predicates = [];
        Dictionary<int, BoolGuardBranch> boolGuardBranches = [];
        Dictionary<int, NumericCompare> numericCompares = [];
        Dictionary<int, FloatCut> floatCuts = [];
        Dictionary<ulong, (CompareDirectionParity.RawOperand Left, CompareDirectionParity.RawOperand Right, bool IsFloat, string Rel, bool Inverted)> numCompareExprs = [];
        Dictionary<ulong, (string Key, string FieldType, bool IsFloat, bool IsUnsigned)> numericFieldReads = [];
        Dictionary<ulong, CompareDirectionParity.RawOperand> negatedExprs = [];
        Dictionary<int, ArithmeticOp> cilArithmeticOps = [];
        Dictionary<ulong, (int At, string Family)> arithExprSites = [];
        HashSet<int> invalidatedArithSites = [];
        Dictionary<ulong, string> boolFieldReads = [];
        Dictionary<ulong, (string Kind, string Key, bool Inverted)> boolGuardExprs = [];

        string? CilParamNumericType(string text)
        {
            if (!text.StartsWith("arg", StringComparison.Ordinal) ||
                !int.TryParse(text.AsSpan(3), CultureInfo.InvariantCulture, out int pIdx) ||
                (uint)pIdx >= signature.ParameterTypes.Length || referenceParameters[pIdx])
                return null;
            string pt = signature.ParameterTypes[pIdx];
            if (pt == "System.Boolean") return null;
            return CompareDirectionParity.IsNumericNonBoolType(pt) || !pt.StartsWith("System.", StringComparison.Ordinal) ? pt : null;
        }

        bool IsCilFloatValue(FrameValue? v) => v switch
        {
            { Kind: "scalar" } => true,
            { Kind: "scalar field", Text: "System.Single" or "System.Double" } => true,
            { Kind: "parameter" } => CilParamNumericType(v.Text) is "System.Single" or "System.Double",
            { Kind: "result" } => v.Text.EndsWith("->System.Single", StringComparison.Ordinal) || v.Text.EndsWith("->System.Double", StringComparison.Ordinal),
            { Kind: "expression" or "negated", Bits: > 0 } when negatedExprs.TryGetValue(v.Bits, out var neg) => neg.IsFloat,
            _ => false
        };

        bool IsCilBoolOrRefValue(FrameValue? v)
        {
            if (v == null) return false;
            if (v.Kind is "null" or "usage" or "formal" or "string choice" or "object array" or "method pointer" or "type" or "type handle") return true;
            if (v.Kind == "receiver" && (v.Text == "System.Boolean" || referenceOrigins.Contains(v.Origin))) return true;
            if (v.Kind == "result" && (v.Text.EndsWith("->System.Boolean", StringComparison.Ordinal) ||
                v.Text.EndsWith("->System.String", StringComparison.Ordinal) || v.Text.EndsWith("->System.Object", StringComparison.Ordinal)))
                return true;
            if (v.Kind == "parameter" && v.Text.StartsWith("arg", StringComparison.Ordinal) &&
                int.TryParse(v.Text.AsSpan(3), CultureInfo.InvariantCulture, out int pIdx) &&
                (uint)pIdx < signature.ParameterTypes.Length &&
                (referenceParameters[pIdx] || signature.ParameterTypes[pIdx] == "System.Boolean"))
                return true;
            if (v.Kind == "expression" && v.Bits > 0 && (boolGuardExprs.ContainsKey(v.Bits) || numCompareExprs.ContainsKey(v.Bits)))
                return true;
            return false;
        }

        CompareDirectionParity.RawOperand ToCilOperand(FrameValue? v, bool isFloat)
        {
            if (v == null) return new("other", "", isFloat, false, false, 0, 0, "");
            if (v.Kind is "expression" or "negated" && v.Bits > 0 && negatedExprs.TryGetValue(v.Bits, out var negOp))
                return negOp with { IsFloat = isFloat };
            if (v.Kind == "scalar")
            {
                double dv = v.Text.EndsWith('f')
                    ? BitConverter.UInt32BitsToSingle((uint)v.Bits)
                    : BitConverter.UInt64BitsToDouble(v.Bits);
                return new("float-const", "", true, false, false, dv, 0, v.Text);
            }
            if (v.Kind == "integer")
            {
                long iv = long.TryParse(v.Text, CultureInfo.InvariantCulture, out long parsed) ? parsed : unchecked((long)v.Bits);
                return new("int-const", "", false, false, false, 0, iv, v.Text);
            }
            ulong? readSite = v.Kind == "scalar field" ? v.Bits : v.FieldRead;
            if (readSite is ulong rs && numericFieldReads.TryGetValue(rs, out var nf))
                return new("field", nf.Key, nf.IsFloat, nf.IsUnsigned, false, 0, 0, "");
            if (v.Kind == "parameter" && CilParamNumericType(v.Text) is string pt)
                return new("param", v.Text, pt is "System.Single" or "System.Double", CompareDirectionParity.IsUnsignedIntType(pt), false, 0, 0, "");
            return new("other", "", isFloat, false, false, 0, 0, "");
        }

        bool IsCilNegated(FrameValue? v) =>
            v != null && (v.Kind == "negated" || (v.Kind == "expression" && (v.Bits > 0 && negatedExprs.ContainsKey(v.Bits) || v.Text.StartsWith("neg(", StringComparison.Ordinal))));

        (CompareDirectionParity.RawOperand Left, CompareDirectionParity.RawOperand Right, bool IsFloat, string Rel, bool Inverted)? ResolveNumCompare(FrameValue? val) =>
            val is { Kind: "expression" or "numcmp", Bits: > 0 } && numCompareExprs.TryGetValue(val.Bits, out var expr) ? expr : null;
        (string Kind, string Key, bool Inverted)? ResolveBoolGuard(FrameValue? val)
        {
            if (val == null) return null;
            if (arguments == null && val.Kind == "parameter" && val.Text.StartsWith("arg", StringComparison.Ordinal) &&
                int.TryParse(val.Text.AsSpan(3), out int position) && (uint)position < signature.ParameterTypes.Length &&
                signature.ParameterTypes[position] == "System.Boolean") return ("parameter", val.Text, false);
            if (val.Kind == "result" && BranchPolarityParity.IsGuardCall(val.Text))
                return ("call", val.Text, false);
            if (val.Kind == "receiver" && val.Text == "System.Boolean" && val.FieldRead is ulong fr &&
                boolFieldReads.TryGetValue(fr, out string? fk))
                return ("field", fk, false);
            if (val.Kind == "expression" && val.Bits > 0 && boolGuardExprs.TryGetValue(val.Bits, out var expr))
                return expr;
            return null;
        }
        Dictionary<int, NullBranch> nullBranches = [];
        Dictionary<int, ElementWrite> elementWrites = [];
        Dictionary<int, ArrayIndexLoad> arrayIndexLoads = [];
        Dictionary<int, NumericTest> floatBranches = [];
        Dictionary<int, NumericTest> maskTests = [];
        Dictionary<int, FieldTest> fieldTests = [];
        Dictionary<int, FloatThresholdCompare> floatThresholdCompares = [];
        Dictionary<int, SwitchMap> switches = [];
        Dictionary<int, long> switchBaseOffsets = [];
        Dictionary<int, (string ExprKey, long CaseValue, ulong EqualTarget, ulong ElseTarget, ulong Site)> eqBranches = [];
        Dictionary<ulong, (string Source, string Axis)> vectorReads = [];
        Dictionary<ulong, (string LeftSource, string LeftAxis, string RightSource, string RightAxis, string Relation)> vectorExprCompares = [];
        HashSet<ulong> consumedVectorExprs = [];
        Dictionary<int, (ulong Site, string LeftSource, string LeftAxis, string RightSource, string RightAxis, string Relation, ulong Taken, ulong Fallthrough)> vectorBranches = [];
        Dictionary<int, (ulong Site, string LeftSource, string LeftAxis, string RightSource, string RightAxis, string Relation)> vectorReturns = [];
        Dictionary<int, DelegateBinding> delegates = [];
        Dictionary<int, DelegateInvokeSite> delegateInvokes = [];
        Dictionary<string, (string DeclaringType, string Field, string FieldType)> fieldReadMeta = inheritedFieldReads == null ? [] : new(inheritedFieldReads, StringComparer.Ordinal);
        Dictionary<int, StringSink> stringSinks = [];
        HashSet<FrameValue> ambiguousArrays = [];
        Dictionary<string, List<int>> fieldAddressSites = new(StringComparer.Ordinal);
        Dictionary<string, string> parentAddressPath = new(StringComparer.Ordinal);
        HashSet<int> mutatedFieldAddresses = [];
        Dictionary<ulong, (string FieldOrigin, string Direction)> fieldRmwExprs = [];
        bool writesReceiver = false;
        bool hasDoubleToUInt64 = false;
        void MarkReceiverWritten(FrameValue? v)
        {
            if (v is { Kind: "receiver", Origin: "this" }) writesReceiver = true;
        }
        void MarkFieldAddressMutated(FrameValue? v)
        {
            if (v is not { Kind: "receiver", Bits: 1, Origin.Length: > 0 }) return;
            string? path = v.Origin;
            HashSet<string> visited = new(StringComparer.Ordinal);
            while (path != null && visited.Add(path))
            {
                if (fieldAddressSites.TryGetValue(path, out var sites))
                    foreach (int s in sites) mutatedFieldAddresses.Add(s);
                parentAddressPath.TryGetValue(path, out path);
            }
        }
        void Merge(int n, State state)
        {
            if (inputs.TryGetValue(n, out var old))
            {
                if (old.Stack.Length != state.Stack.Length) throw new BadImageFormatException("Inconsistent CIL stack height.");
                FrameValue? JoinValue(FrameValue? x, FrameValue? y)
                {
                    if (x == y) return x;
                    if (x?.Kind == "object array") ambiguousArrays.Add(x);
                    if (y?.Kind == "object array") ambiguousArrays.Add(y);
                    return stringJoin?.Invoke(x, y);
                }
                FrameValue?[] Join(FrameValue?[] a, FrameValue?[] b) => a.Zip(b, JoinValue).ToArray();
                state = new(Join(old.Stack, state.Stack), Join(old.Locals, state.Locals));
                if (state.Stack.SequenceEqual(old.Stack) && state.Locals.SequenceEqual(old.Locals)) return;
            }
            inputs[n] = state;
            queue.Enqueue(n);
        }
        Dictionary<int, List<FrameValue>> arrayUses = [];
        var addressed = body.Instructions.Select(i => i.AddressedLocal).OfType<int>().ToHashSet();
        var changedArgs = body.Instructions.Where(i => i.Op.Name is "ldarga" or "ldarga.s" or "starg" or "starg.s").Select(i => (int)i.Bits).ToHashSet();
        Merge(0, new([], new FrameValue?[body.Locals.Length]));
        foreach (var region in body.Regions)
        {
            unknowns[region.HandlerOffset] = new((ulong)region.HandlerOffset, "Check the exception handler paths.");
            if (region.Kind == ExceptionRegionKind.Filter) Merge(indices[region.FilterOffset], new([null], new FrameValue?[body.Locals.Length]));
            Merge(indices[region.HandlerOffset], new(region.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter ? [null] : [], new FrameValue?[body.Locals.Length]));
        }
        while (queue.TryDequeue(out int n))
        {
            var i = body.Instructions[n];
            int at = i.Offset;
            ulong site = (ulong)at;
            var op = i.Op;
            string name = op.Name!;
            List<FrameValue?> stack = [.. inputs[n].Stack];
            FrameValue?[] locals = [.. inputs[n].Locals];
            arrayUses.Remove(n);
            FrameValue? Pop()
            {
                if (stack.Count == 0) throw new BadImageFormatException("Empty CIL evaluation stack.");
                var value = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                if (value?.Kind == "object array")
                {
                    if (!arrayUses.TryGetValue(n, out var uses)) arrayUses[n] = uses = [];
                    uses.Add(value);
                }
                return value;
            }
            void RecordCut(FrameValue? lhs, FrameValue? rhs, int mask)
            {
                floatCuts.Remove(at);
                if (lhs is { Kind: "scalar" }) (lhs, rhs, mask) = (rhs, lhs, FieldGuardParity.Reverse(mask));
                if (rhs is not { Kind: "scalar" } || lhs == null) return;
                string? storage = lhs.Kind switch
                {
                    "parameter" => CilParamNumericType(lhs.Text),
                    "scalar field" => lhs.Text,
                    _ => null
                };
                if (storage is not ("System.Single" or "System.Double")) return;
                bool single = rhs.Text.EndsWith('f');
                double limit = single ? BitConverter.UInt32BitsToSingle((uint)rhs.Bits) : BitConverter.UInt64BitsToDouble(rhs.Bits);
                floatCuts[at] = new(site, lhs.Kind == "parameter" ? lhs.Text : lhs.Origin, storage, mask, limit, single ? 4 : 8);
            }
            void RecordFieldTest(FrameValue? lhs, FrameValue? rhs, int outcome)
            {
                fieldTests.Remove(at);
                static ulong? Read(FrameValue? value) => value?.Kind == "scalar field" ? value.Bits : value?.FieldRead;
                bool reversed = Read(lhs) == null;
                var field = reversed ? rhs : lhs;
                var other = reversed ? lhs : rhs;
                if (field == null || Read(field) is not ulong read) return;
                string? constant = other is { Kind: "scalar", Bits: 0 } ? "0" : other is { Kind: "integer" } ? other.Text : null;
                fieldTests[at] = new(site, read, field.Origin, field.Text, constant, reversed ? FieldGuardParity.Reverse(outcome) : outcome);
                if (field.Text is "System.Single" or "System.Double" && other is { Kind: "scalar" })
                    RecordFloatThresholdCompare(floatThresholdCompares, at, site, field, other);
            }
            int CheckedLocal(int index) => (uint)index < (uint)locals.Length ? index : throw new BadImageFormatException("Invalid CIL local index.");
            void Literal(string kind, string text, long bits, int width)
            {
                literals[at] = new(site, width, unchecked((ulong)bits), text);
                stack.Add(new(kind, text, unchecked((ulong)bits)));
            }
            if (name is "add" or "sub" or "mul" or "div" or "div.un" or "rem" or "rem.un" or "and" or "or" or "xor" or "shl" or "shr" or "shr.un" or "not" or "neg" or "ceq" or "clt" or "clt.un" or "cgt" or "cgt.un" || name.StartsWith("add.ovf") || name.StartsWith("sub.ovf") || name.StartsWith("mul.ovf"))
                operations[at] = new(site, name);
            if (op.FlowControl == FlowControl.Cond_Branch)
            {
                ulong next = (ulong)body.Instructions[n + 1].Offset;
                if (op == OpCodes.Switch)
                {
                    var arms = i.Targets.Select((target, index) => (target, index)).GroupBy(p => p.target).Select(g => new FlowEdge("case", (ulong)g.Key, [.. g.Select(p => (long)p.index)])).ToArray();
                    switches[at] = new(site, arms, next);
                    switchBaseOffsets[at] = ParseSwitchBaseOffset(stack.Count > 0 ? stack[^1] : null);
                }
                else
                {
                    fieldTests.Remove(at);
                    floatBranches.Remove(at);
                    maskTests.Remove(at);
                    floatThresholdCompares.Remove(at);
                    eqBranches.Remove(at);
                    vectorBranches.Remove(at);
                    string shortOp = name.Replace(".s", "", StringComparison.Ordinal);
                    int outcome = shortOp switch { "blt" => 1, "ble" => 3, "beq" => 2, "bge" => 6, "bgt" => 4, "blt.un" => 9, "ble.un" => 11, "bne.un" => 13, "bge.un" => 14, "bgt.un" => 12, _ => 0 };
                    if (outcome != 0 && stack.Count >= 2)
                    {
                        var lhs = stack[^2]; var rhs = stack[^1];
                        if (NumericTestParity.Operand(lhs) is string x && NumericTestParity.Operand(rhs) is string y)
                            floatBranches[at] = new(site, x, y, outcome);
                        if (shortOp is "bgt" or "ble" && lhs is { Kind: "expression" } && rhs is { Kind: "integer", Bits: 0 })
                            maskTests[at] = new(site, lhs.Text, "0", shortOp == "bgt" ? 2 : 5);
                        RecordCut(lhs, rhs, outcome);
                        RecordFieldTest(lhs, rhs, outcome);
                        if (shortOp is "beq" or "bne.un")
                        {
                            var (valOp, constOp) = lhs is { Kind: "integer" } && rhs != null && rhs.Kind != "integer" ? (rhs, lhs)
                                : rhs is { Kind: "integer" } && lhs != null && lhs.Kind != "integer" ? (lhs, rhs) : (null, null);
                            string? exprKey = valOp is { Origin.Length: > 0 } ? valOp.Origin : valOp?.Text;
                            if (exprKey != null && constOp != null && long.TryParse(constOp.Text, CultureInfo.InvariantCulture, out long caseVal))
                            {
                                ulong eqTarget = shortOp == "beq" ? (ulong)i.Targets[0] : next;
                                ulong neTarget = shortOp == "beq" ? next : (ulong)i.Targets[0];
                                eqBranches[at] = (exprKey, caseVal, eqTarget, neTarget, site);
                            }
                        }
                        string? vecBranchRel = shortOp switch
                        {
                            "blt" or "blt.un" => "<",
                            "ble" or "ble.un" => "<=",
                            "bgt" or "bgt.un" => ">",
                            "bge" or "bge.un" => ">=",
                            _ => null
                        };
                        if (vecBranchRel != null && TryReadVectorOperand(lhs, vectorReads, out var vl) && TryReadVectorOperand(rhs, vectorReads, out var vr) && (vl.Axis.Length != 0 || vr.Axis.Length != 0))
                            vectorBranches[at] = (site, vl.Source, vl.Axis, vr.Source, vr.Axis, vecBranchRel, (ulong)i.Targets[0], next);
                    }
                    else if (shortOp is "brfalse" or "brtrue" && stack.Count >= 1)
                    {
                        var top = stack[^1];
                        bool isZeroSwitchOperand = top is { Kind: "parameter" or "scalar field" } && (top.Kind == "parameter" || top.Text == "System.Int32");
                        if (!isZeroSwitchOperand && top is { Kind: "receiver", Origin.Length: > 0 })
                        {
                            if (top.Origin.StartsWith("arg", StringComparison.Ordinal) &&
                                int.TryParse(top.Origin.AsSpan(3), CultureInfo.InvariantCulture, out int pIdx) &&
                                (uint)pIdx < referenceParameters.Length && !referenceParameters[pIdx])
                            {
                                isZeroSwitchOperand = true;
                            }
                            else if (TrackedNullOrigin(top.Origin) && !referenceOrigins.Contains(top.Origin))
                            {
                                isZeroSwitchOperand = true;
                            }
                        }
                        if (isZeroSwitchOperand && top != null)
                        {
                            string exprKey = top.Origin.Length != 0 ? top.Origin : top.Text;
                            ulong eqTarget = shortOp == "brfalse" ? (ulong)i.Targets[0] : next;
                            ulong neTarget = shortOp == "brfalse" ? next : (ulong)i.Targets[0];
                            eqBranches[at] = (exprKey, 0, eqTarget, neTarget, site);
                        }
                        else if (top is { Kind: "expression", Text: var ceqExpr } && TryParseCeqConst(ceqExpr, out string ceqKey, out long ceqVal))
                        {
                            ulong eqTarget = shortOp == "brtrue" ? (ulong)i.Targets[0] : next;
                            ulong neTarget = shortOp == "brtrue" ? next : (ulong)i.Targets[0];
                            eqBranches[at] = (ceqKey, ceqVal, eqTarget, neTarget, site);
                        }
                        if (top is { Kind: "expression" } && vectorExprCompares.TryGetValue(top.Bits, out var vecExpr))
                        {
                            consumedVectorExprs.Add(top.Bits);
                            string rel = shortOp == "brtrue" ? vecExpr.Relation : VectorAxisCompareParity.Negate(vecExpr.Relation);
                            vectorBranches[at] = (site, vecExpr.LeftSource, vecExpr.LeftAxis, vecExpr.RightSource, vecExpr.RightAxis, rel, (ulong)i.Targets[0], next);
                        }
                    }
                    var condition = shortOp switch
                    {
                        "beq" or "brfalse" => Iced.Intel.Mnemonic.Je, "bne.un" or "brtrue" => Iced.Intel.Mnemonic.Jne,
                        "bgt" => Iced.Intel.Mnemonic.Jg, "bge" => Iced.Intel.Mnemonic.Jge, "blt" => Iced.Intel.Mnemonic.Jl, "ble" => Iced.Intel.Mnemonic.Jle,
                        "bgt.un" => Iced.Intel.Mnemonic.Ja, "bge.un" => Iced.Intel.Mnemonic.Jae, "blt.un" => Iced.Intel.Mnemonic.Jb, "ble.un" => Iced.Intel.Mnemonic.Jbe, _ => Iced.Intel.Mnemonic.INVALID
                    };
                    predicates[at] = new(site, null, condition, (ulong)i.Targets[0], next, [new("taken", (ulong)i.Targets[0], []), new("otherwise", next, [])]) { BoolCall = (name is "brfalse" or "brfalse.s" or "brtrue" or "brtrue.s") && stack.LastOrDefault() is { Kind: "result" } source && source.Text.EndsWith("->System.Boolean", StringComparison.Ordinal) ? source.Text : null };
                    if (BitCondition.Branch(shortOp, stack) is { } bits)
                        predicates[at] = predicates[at] with { Bits = bits };
                    boolGuardBranches.Remove(at);
                    numericCompares.Remove(at);
                    if (outcome != 0 && stack.Count >= 2)
                    {
                        var lhs = stack[^2]; var rhs = stack[^1];
                        if (!IsCilBoolOrRefValue(lhs) && !IsCilBoolOrRefValue(rhs))
                        {
                            bool isFloat = IsCilFloatValue(lhs) || IsCilFloatValue(rhs);
                            string? rawRel = shortOp switch
                            {
                                "blt" or "blt.un" => "<",
                                "ble" or "ble.un" => "<=",
                                "bgt" or "bgt.un" => ">",
                                "bge" or "bge.un" => ">=",
                                "beq" => "==",
                                "bne.un" => "!=",
                                _ => null
                            };
                            if (rawRel != null)
                            {
                                var leftOp = ToCilOperand(lhs, isFloat);
                                var rightOp = ToCilOperand(rhs, isFloat);
                                bool isIntUnsignedRel = !isFloat && shortOp is "blt.un" or "ble.un" or "bgt.un" or "bge.un";
                                bool unsignedAllowed = !isIntUnsignedRel ||
                                    (leftOp.Kind is "field" or "param" && leftOp.IsUnsigned) ||
                                    (rightOp.Kind is "field" or "param" && rightOp.IsUnsigned);
                                if (unsignedAllowed && CompareDirectionParity.Build(site, leftOp, rightOp, isFloat, rawRel, (ulong)i.Targets[0], next) is { } builtCmp)
                                    numericCompares[at] = builtCmp;
                            }
                        }
                    }
                    if (shortOp is "brfalse" or "brtrue" && stack.Count >= 1)
                    {
                        if (ResolveNumCompare(stack[^1]) is { } numExpr)
                        {
                            bool trueOnTaken = (shortOp == "brtrue") ^ numExpr.Inverted;
                            if (CompareDirectionParity.Build(site, numExpr.Left, numExpr.Right, numExpr.IsFloat, numExpr.Rel,
                                trueOnTaken ? (ulong)i.Targets[0] : next,
                                trueOnTaken ? next : (ulong)i.Targets[0]) is { } builtNumBr)
                                numericCompares[at] = builtNumBr;
                        }
                        else if (!IsCilBoolOrRefValue(stack[^1]))
                        {
                            var topOp = ToCilOperand(stack[^1], isFloat: false);
                            if (topOp.Kind is "field" or "param" && !topOp.IsFloat)
                            {
                                string rawRel = shortOp == "brfalse" ? "==" : "!=";
                                if (CompareDirectionParity.Build(site, topOp, new("int-const", "", false, topOp.IsUnsigned, false, 0, 0, "0"), false, rawRel, (ulong)i.Targets[0], next) is { } builtZero)
                                    numericCompares[at] = builtZero;
                            }
                        }
                    }
                    else if (shortOp is "beq" or "bne.un" && stack.Count >= 2)
                    {
                        if (ResolveNumCompare(stack[^2]) is { } lNum && stack[^1] is { Kind: "integer", Bits: 0 or 1 } rC)
                        {
                            bool trueOnTaken = ((shortOp == "bne.un") ^ (rC.Bits == 1)) ^ lNum.Inverted;
                            if (CompareDirectionParity.Build(site, lNum.Left, lNum.Right, lNum.IsFloat, lNum.Rel,
                                trueOnTaken ? (ulong)i.Targets[0] : next,
                                trueOnTaken ? next : (ulong)i.Targets[0]) is { } builtNumEq)
                                numericCompares[at] = builtNumEq;
                        }
                        else if (ResolveNumCompare(stack[^1]) is { } rNum && stack[^2] is { Kind: "integer", Bits: 0 or 1 } lC)
                        {
                            bool trueOnTaken = ((shortOp == "bne.un") ^ (lC.Bits == 1)) ^ rNum.Inverted;
                            if (CompareDirectionParity.Build(site, rNum.Left, rNum.Right, rNum.IsFloat, rNum.Rel,
                                trueOnTaken ? (ulong)i.Targets[0] : next,
                                trueOnTaken ? next : (ulong)i.Targets[0]) is { } builtNumEq)
                                numericCompares[at] = builtNumEq;
                        }
                    }
                    if (shortOp is "brfalse" or "brtrue" && stack.Count >= 1 && ResolveBoolGuard(stack[^1]) is var (gKind, gKey, gInv))
                    {
                        bool trueOnTaken = (shortOp == "brtrue") ^ gInv;
                        boolGuardBranches[at] = new(site, gKind, gKey, trueOnTaken ? (ulong)i.Targets[0] : next, trueOnTaken ? next : (ulong)i.Targets[0]);
                    }
                    else if (shortOp is "beq" or "bne.un" && stack.Count >= 2)
                    {
                        var lGuard = ResolveBoolGuard(stack[^2]);
                        var rGuard = ResolveBoolGuard(stack[^1]);
                        if (lGuard is var (lk, lkey, linv) && stack[^1] is { Kind: "integer", Bits: 0 or 1 } rc)
                        {
                            bool trueOnTaken = ((shortOp == "bne.un") ^ (rc.Bits == 1)) ^ linv;
                            boolGuardBranches[at] = new(site, lk, lkey, trueOnTaken ? (ulong)i.Targets[0] : next, trueOnTaken ? next : (ulong)i.Targets[0]);
                        }
                        else if (rGuard is var (rk, rkey, rinv) && stack[^2] is { Kind: "integer", Bits: 0 or 1 } lc)
                        {
                            bool trueOnTaken = ((shortOp == "bne.un") ^ (lc.Bits == 1)) ^ rinv;
                            boolGuardBranches[at] = new(site, rk, rkey, trueOnTaken ? (ulong)i.Targets[0] : next, trueOnTaken ? next : (ulong)i.Targets[0]);
                        }
                    }
                    if (boolGuardBranches.TryGetValue(at, out var param) && param.Kind == "parameter")
                    {
                        boolGuardBranches.Remove(at);
                        predicates[at] = predicates[at] with
                        {
                            BoolParameter = param.Key,
                            InvertedParameter = (param.TrueTarget == (ulong)i.Targets[0]) != (condition == Iced.Intel.Mnemonic.Jne)
                        };
                    }
                    nullBranches.Remove(at);
                    if (DetectNullBranch(shortOp, stack, calls, referenceOrigins, site, (ulong)i.Targets[0], next) is { } nb)
                        nullBranches[at] = nb;
                }
            }
            if (i.Int32Constant is int int32)
                Literal("integer", int32.ToString(CultureInfo.InvariantCulture), int32, 4);
            else if (op == OpCodes.Ldc_I8)
                Literal("integer", i.Bits.ToString(CultureInfo.InvariantCulture), i.Bits, 8);
            else if (op == OpCodes.Ldc_R4 || op == OpCodes.Ldc_R8)
                Literal("scalar", Slice.Immediate(op == OpCodes.Ldc_R4 ? "System.Single" : "System.Double", unchecked((ulong)i.Bits), op == OpCodes.Ldc_R4 ? 4 : 8)!, op == OpCodes.Ldc_R4 ? (uint)i.Bits : i.Bits, op == OpCodes.Ldc_R4 ? 4 : 8);
            else if (op == OpCodes.Ldstr)
            {
                Literal("usage", i.Text!, i.Bits, 0);
                usages[at] = new(site, new(5, (int)i.Bits, i.Text!));
            }
            else if (name.StartsWith("ldarg", StringComparison.Ordinal))
            {
                int arg = char.IsAsciiDigit(name[^1]) ? name[^1] - '0' : (int)i.Bits;
                int position = arg - (signature.Header.IsInstance ? 1 : 0);
                if (position >= signature.ParameterTypes.Length) throw new BadImageFormatException("Invalid CIL argument index.");
                string argumentType = position < 0 ? type : signature.ParameterTypes[position];
                string origin = position < 0 ? "this" : $"arg{position}";
                var bound = arguments?.FirstOrDefault(a => a.Position == arg)?.Value;
                if (name.StartsWith("ldarga", StringComparison.Ordinal))
                {
                    bool singleAddress = argumentType == "System.Int32" && arguments == null && position >= 0 &&
                        !body.Instructions.Any(other => other.Offset != at && other.Bits == arg && other.Op.Name is "ldarga" or "ldarga.s" or "starg" or "starg.s");
                    stack.Add(new("buffer", argumentType, Origin: arguments == null ? origin : bound?.Origin ?? "?")
                    {
                        IntegerValue = singleAddress ? new("parameter", origin) : null
                    });
                }
                else if (changedArgs.Contains(arg)) stack.Add(null);
                else if (arguments != null) stack.Add(bound);
                else if (position < 0 || referenceParameters[position] || !argumentType.StartsWith("System.", StringComparison.Ordinal)) stack.Add(new("receiver", argumentType, Origin: origin));
                else stack.Add(new("parameter", origin));
            }
            else if (op == OpCodes.Ldobj)
            {
                var address = Pop();
                string loaded = names.Owner(i.Member);
                stack.Add(address is { Kind: "receiver" or "buffer", Origin.Length: > 0 } && (address.Text == loaded + "&" || address.Kind == "buffer" && address.Text == loaded)
                    ? new("receiver", loaded, Origin: address.Origin) : null);
            }
            else if (op == OpCodes.Newarr && names.Owner(i.Member) == "System.Object") { Pop(); stack.Add(new("object array", "System.Object[]", site)); }
            else if (op == OpCodes.Ldnull) stack.Add(new("null", "null"));
            else if (i.AddressedLocal is int addressIndex)
            {
                int localIdx = CheckedLocal(addressIndex);
                var local = locals[localIdx];
                locals[localIdx] = null;
                stack.Add(new("buffer", body.Locals[localIdx], Origin: $"local{localIdx}")
                {
                    IntegerValue = body.Locals[localIdx] == "System.Int32" && local?.Kind != "buffer" &&
                        n + 1 < body.Instructions.Length && body.Instructions[n + 1].Op == OpCodes.Call ? local : null
                });
            }
            else if (i.LoadedLocal is int loadIndex) stack.Add(locals[CheckedLocal(loadIndex)]);
            else if (i.StoredLocal is int storeIndex) locals[CheckedLocal(storeIndex)] = Pop();
            else if (op == OpCodes.Dup) stack.Add(stack[^1]);
            else if (op == OpCodes.Calli)
            {
                var indirect = metadata.GetStandaloneSignature((StandaloneSignatureHandle)i.Member).DecodeMethodSignature(names, default);
                var pointer = Pop();
                List<BoundArgument> bound = [];
                for (int p = indirect.ParameterTypes.Length - 1; p >= 0; p--)
                {
                    var argVal = Pop();
                    if (indirect.ParameterTypes[p].EndsWith('&'))
                    {
                        MarkFieldAddressMutated(argVal);
                        MarkReceiverWritten(argVal);
                    }
                    bound.Add(new(p + (indirect.Header.IsInstance ? 1 : 0), $"arg{p}", indirect.ParameterTypes[p], argVal));
                }
                if (indirect.Header.IsInstance)
                {
                    var received = Pop();
                    MarkFieldAddressMutated(received);
                    bound.Add(new(0, "receiver", "?", received) { IsImplicit = true });
                }
                bound.Reverse();
                calls[at] = new(site, pointer is { Kind: "method pointer" } ? [pointer.Text] : []) { Arguments = [.. bound], Result = new(indirect.ReturnType, Iced.Intel.Register.None, false, null) };
                foreach (int addrIdx in addressed) locals[addrIdx] = null;
                if (pointer?.Kind != "method pointer") unknowns[at] = new(site, "Unknown indirect CIL target.");
                if (indirect.ReturnType != "System.Void") stack.Add(null);
            }
            else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                var target = names.Signature(i.Member) ?? throw new BadImageFormatException("Invalid CIL call signature.");
                string callee = names.Method(i.Member)!;
                List<BoundArgument> args = [];
                bool receiver = target.Header.IsInstance && op != OpCodes.Newobj;
                for (int p = target.ParameterTypes.Length - 1; p >= 0; p--)
                {
                    var argVal = Pop();
                    if (target.ParameterTypes[p].EndsWith('&'))
                    {
                        MarkFieldAddressMutated(argVal);
                        MarkReceiverWritten(argVal);
                    }
                    args.Add(new(p + (receiver ? 1 : 0), $"arg{p}", target.ParameterTypes[p], argVal));
                }
                if (receiver)
                {
                    var received = Pop();
                    if ((op == OpCodes.Call || n > 0 && body.Instructions[n - 1].Op == OpCodes.Constrained) && CanMutateStructReceiver(callee))
                        MarkFieldAddressMutated(received);
                    if (op == OpCodes.Call && callee.Contains("::.ctor(", StringComparison.Ordinal))
                        MarkReceiverWritten(received);
                    args.Add(new(0, "receiver", received is { Kind: "receiver" } ? received.Text : "?", received) { IsImplicit = true });
                }
                args.Reverse();
                int? virtualSlot = op == OpCodes.Callvirt ? slot?.Invoke(callee) : null;
                calls[at] = new(site, [callee]) { Arguments = [.. args], Result = new(target.ReturnType, Iced.Intel.Register.None, false, null), Slot = virtualSlot, Callvirt = op == OpCodes.Callvirt, Dispatch = virtualSlot is int number && args.FirstOrDefault(a => a.Role == "receiver")?.Value is { } instance ? new(callee[(callee.IndexOf('!') + 1)..callee.IndexOf("::", StringComparison.Ordinal)], number, instance, null, null, null) : null, GenericArguments = i.Member.Kind == HandleKind.MethodSpecification ? [.. metadata.GetMethodSpecification((MethodSpecificationHandle)i.Member).DecodeSignature(names, default)] : [] };
                if (op == OpCodes.Newobj && args is [var instanceArg, { Value.Kind: "method pointer" } pointer]) delegates[at] = new(site, callee, instanceArg.Value, pointer.Value!.Text)
                {
                    DirectPointer = n > 0 && body.Instructions[n - 1].Op == OpCodes.Ldftn &&
                        body.Instructions[n - 1].Member.Kind == HandleKind.MethodDefinition
                };
                else delegates.Remove(at);
                if (receiver && callee.Contains("::Invoke(", StringComparison.Ordinal) &&
                    args.FirstOrDefault(a => a.Role == "receiver")?.Value is { Origin.Length: > 0 } delRecv &&
                    fieldReadMeta.TryGetValue(delRecv.Origin, out var delMeta))
                    delegateInvokes[at] = new(site, delMeta.DeclaringType, delMeta.Field, delMeta.FieldType);
                else delegateInvokes.Remove(at);
                if (target.ReturnType != "System.Void" || op == OpCodes.Newobj)
                    stack.Add(stringResult?.Invoke(calls[at]) ?? new("result", callee, Origin: $"call:{at}"));
                foreach (int addrIdx in addressed) locals[addrIdx] = null;
            }
            else if (name is "ldfld" or "ldflda" or "ldsfld" or "ldsflda" or "stfld" or "stsfld")
            {
                bool write = name.StartsWith("st", StringComparison.Ordinal);
                var value = write ? Pop() : null;
                var receiver = name.Contains("sfld", StringComparison.Ordinal) ? new FrameValue("receiver", "static") : Pop();
                if (write && name == "stfld") MarkFieldAddressMutated(receiver);
                string field, fieldType, declaringType;
                bool fieldIsReference;
                if (i.Member.Kind == HandleKind.FieldDefinition)
                {
                    var f = metadata.GetFieldDefinition((FieldDefinitionHandle)i.Member);
                    declaringType = names.GetTypeFromDefinition(metadata, f.GetDeclaringType(), 0);
                    field = metadata.GetString(f.Name); fieldType = f.DecodeSignature(names, default);
                    fieldIsReference = f.DecodeSignature(ReferenceKind.Instance, default);
                }
                else
                {
                    var f = metadata.GetMemberReference((MemberReferenceHandle)i.Member);
                    declaringType = names.Owner(f.Parent);
                    field = metadata.GetString(f.Name); fieldType = f.DecodeFieldSignature(names, default);
                    fieldIsReference = f.DecodeFieldSignature(ReferenceKind.Instance, default);
                }
                string origin = receiver is { Origin.Length: > 0 } ? receiver.Origin : receiver?.Text ?? "?";
                string? stored = fieldType == "System.Boolean" && value is { Kind: "integer", Bits: <= 1 } ? (value.Bits == 0 ? "false" : "true") : value?.Text;
                string? rmwOp = null;
                if (write && Slice.IsNumericRmwType(fieldType) && value is { Kind: "expression", Bits: > 0 } &&
                    fieldRmwExprs.TryGetValue(value.Bits, out var rmw) && rmw.FieldOrigin == origin + "." + field)
                    rmwOp = rmw.Direction;
                if (write && rmwOp != null && value is { Kind: "expression" or "arith", Bits: > 0 } &&
                    arithExprSites.TryGetValue(value.Bits, out var rmwArith) &&
                    cilArithmeticOps.TryGetValue(rmwArith.At, out var existingArith))
                    cilArithmeticOps[rmwArith.At] = existingArith with { RmwFieldKey = declaringType + "::" + field };
                numericCompares.Remove(at);
                var fieldAccess = new FieldAccess(site, origin, field, fieldType, write ? OpAccess.Write : OpAccess.Read, stored) { DeclaringType = declaringType, RmwOp = rmwOp, StoredOrigin = value?.Origin };
                fields[at] = fieldAccess;
                if (write && BranchPolarityParity.BoolWriteKey(fieldAccess) is string boolWriteKey &&
                    ResolveNumCompare(value) is { } storeNumCmp)
                {
                    if (CompareDirectionParity.Build(site, storeNumCmp.Left, storeNumCmp.Right, storeNumCmp.IsFloat, storeNumCmp.Rel, 0, 0,
                        directBoolResultOnRawTrue: !storeNumCmp.Inverted,
                        directBoolFieldWrite: boolWriteKey) is { } builtStoreCmp)
                        numericCompares[at] = builtStoreCmp;
                }
                if (!write)
                {
                    if (name.EndsWith('a'))
                    {
                        string addressPath = origin + "." + field;
                        if (!fieldAddressSites.TryGetValue(addressPath, out var sites)) fieldAddressSites[addressPath] = sites = [];
                        if (!sites.Contains(at)) sites.Add(at);
                        if (receiver is { Kind: "receiver", Bits: 1, Origin.Length: > 0 })
                            parentAddressPath[addressPath] = receiver.Origin;
                    }
                    if (!name.EndsWith('a'))
                    {
                        fieldReadMeta[origin + "." + field] = (declaringType, field, fieldType);
                        if (fieldType == "System.Boolean")
                            boolFieldReads[site] = declaringType + "::" + field;
                        else if (!fieldIsReference && !CompareDirectionParity.IsInfrastructureField(field) &&
                            CompareDirectionParity.IsCanonicalReceiver(origin) &&
                            (CompareDirectionParity.IsNumericNonBoolType(fieldType) || !fieldType.StartsWith("System.", StringComparison.Ordinal)))
                            numericFieldReads[site] = (origin == "static" ? $"static:{declaringType}::{field}" : $"{origin}.{field}", fieldType, fieldType is "System.Single" or "System.Double", CompareDirectionParity.IsUnsignedIntType(fieldType));
                    }
                    if (!name.EndsWith('a') && fieldIsReference && receiver != null && TrackedNullOrigin(origin + "." + field))
                        referenceOrigins.Add(origin + "." + field);
                    if (!name.EndsWith('a') && fieldType == "System.Single" && declaringType is "UnityEngine.Vector2" or "UnityEngine.Vector3" && field is "x" or "y" or "z")
                    {
                        string vecSource = ResolveCilVectorSource(receiver, origin, locals, calls);
                        if (vecSource.Length != 0 && vecSource != "?") vectorReads[site] = (vecSource, field);
                    }
                    bool address = name.EndsWith('a');
                    string path = origin + "." + field;
                    stack.Add(receiver == null ? null :
                        !address && fieldType is "System.Single" or "System.Double" or "System.Int32"
                            ? new("scalar field", fieldType, site, path)
                            : new("receiver", fieldType, address ? 1UL : 0UL, path) { FieldRead = address ? null : site });
                }
            }
            else if (operations.ContainsKey(at))
            {
                static string? Text(FrameValue? v) => v is null or { Kind: "negated" or "numcmp" or "arith" } ? null : v.Origin.Length > 0 ? v.Origin : v.Text;
                var rhs = Pop();
                bool unary = op == OpCodes.Neg || op == OpCodes.Not;
                var lhs = unary ? null : Pop();
                scalarOperations.Remove(at);
                floatThresholdCompares.Remove(at);
                vectorExprCompares.Remove(site);
                fieldRmwExprs.Remove(site);
                boolGuardExprs.Remove(site);
                numCompareExprs.Remove(site);
                negatedExprs.Remove(site);
                cilArithmeticOps.Remove(at);
                arithExprSites.Remove(site);
                ulong exprBits = 0;
                string? fallbackKind = null;
                if (op == OpCodes.Neg)
                {
                    if (rhs is { Kind: "expression" or "arith", Bits: > 0 } && arithExprSites.TryGetValue(rhs.Bits, out var negArith) && negArith.Family == "addsub")
                        invalidatedArithSites.Add(negArith.At);
                    bool negFloat = IsCilFloatValue(rhs);
                    var innerOp = ToCilOperand(rhs, negFloat);
                    negatedExprs[site] = innerOp with { IsNegated = !innerOp.IsNegated };
                    exprBits = site;
                    fallbackKind = "negated";
                }
                if (name is "clt" or "clt.un" or "cgt" or "cgt.un" or "ceq")
                {
                    if (name == "ceq" && ResolveNumCompare(lhs) is { } negL && rhs is { Kind: "integer", Bits: 0 or 1 } negRC)
                    {
                        numCompareExprs[site] = negL with { Inverted = negRC.Bits == 0 ? !negL.Inverted : negL.Inverted };
                        exprBits = site;
                        fallbackKind = "numcmp";
                    }
                    else if (name == "ceq" && ResolveNumCompare(rhs) is { } negR && lhs is { Kind: "integer", Bits: 0 or 1 } negLC)
                    {
                        numCompareExprs[site] = negR with { Inverted = negLC.Bits == 0 ? !negR.Inverted : negR.Inverted };
                        exprBits = site;
                        fallbackKind = "numcmp";
                    }
                    else if (name == "cgt.un" && ResolveNumCompare(lhs) is { } posL && rhs is { Kind: "integer", Bits: 0 })
                    {
                        numCompareExprs[site] = posL;
                        exprBits = site;
                        fallbackKind = "numcmp";
                    }
                    else if (!IsCilBoolOrRefValue(lhs) && !IsCilBoolOrRefValue(rhs))
                    {
                        bool isFloat = IsCilFloatValue(lhs) || IsCilFloatValue(rhs);
                        var leftOp = ToCilOperand(lhs, isFloat);
                        var rightOp = ToCilOperand(rhs, isFloat);
                        bool isIntUnsignedRel = !isFloat && name is "clt.un" or "cgt.un";
                        bool unsignedAllowed = !isIntUnsignedRel ||
                            (leftOp.Kind is "field" or "param" && leftOp.IsUnsigned) ||
                            (rightOp.Kind is "field" or "param" && rightOp.IsUnsigned);
                        if (unsignedAllowed)
                        {
                            string rawRel = name is "clt" or "clt.un" ? "<" : name is "cgt" or "cgt.un" ? ">" : "==";
                            numCompareExprs[site] = (leftOp, rightOp, isFloat, rawRel, false);
                            exprBits = site;
                            fallbackKind = "numcmp";
                        }
                    }
                    RecordCut(lhs, rhs, name switch { "ceq" => 2, "clt" => 1, "clt.un" => 9, "cgt" => 4, _ => 12 });
                    RecordFieldTest(lhs, rhs, name switch { "ceq" => 2, "clt" => 1, "clt.un" => 9, "cgt" => 4, _ => 12 });
                    if (name is "clt" or "clt.un" or "cgt" or "cgt.un" &&
                        TryReadVectorOperand(lhs, vectorReads, out var vl) && TryReadVectorOperand(rhs, vectorReads, out var vr) &&
                        (vl.Axis.Length != 0 || vr.Axis.Length != 0))
                    {
                        string rel = name is "clt" or "clt.un" ? "<" : ">";
                        vectorExprCompares[site] = (vl.Source, vl.Axis, vr.Source, vr.Axis, rel);
                        exprBits = site;
                    }
                    else if (name == "ceq")
                    {
                        var negated = lhs is { Kind: "expression" } && rhs is { Kind: "integer", Bits: 0 } ? lhs
                            : rhs is { Kind: "expression" } && lhs is { Kind: "integer", Bits: 0 } ? rhs : null;
                        if (negated != null && vectorExprCompares.TryGetValue(negated.Bits, out var inner))
                        {
                            consumedVectorExprs.Add(negated.Bits);
                            vectorExprCompares[site] = (inner.LeftSource, inner.LeftAxis, inner.RightSource, inner.RightAxis, VectorAxisCompareParity.Negate(inner.Relation));
                            exprBits = site;
                        }
                        if (exprBits == 0)
                        {
                            if (ResolveBoolGuard(lhs) is var (bk, bkey, binv) && rhs is { Kind: "integer", Bits: 0 or 1 } rconst)
                            {
                                boolGuardExprs[site] = (bk, bkey, rconst.Bits == 0 ? !binv : binv);
                                exprBits = site;
                            }
                            else if (ResolveBoolGuard(rhs) is var (bk2, bkey2, binv2) && lhs is { Kind: "integer", Bits: 0 or 1 } lconst)
                            {
                                boolGuardExprs[site] = (bk2, bkey2, lconst.Bits == 0 ? !binv2 : binv2);
                                exprBits = site;
                            }
                        }
                    }
                    if (name == "cgt.un" && exprBits == 0 && ResolveBoolGuard(lhs) is var (ck, ckey, cinv) && rhs is { Kind: "integer", Bits: 0 })
                    {
                        boolGuardExprs[site] = (ck, ckey, cinv);
                        exprBits = site;
                    }
                }
                if (name is "add" or "sub" or "mul" or "div" && lhs is { Kind: "parameter" or "scalar field" } && rhs != null)
                {
                    string operand = Text(lhs)!;
                    if (rhs.Kind == "scalar") scalarOperations[at] = new(site, name, operand, rhs.Text.EndsWith('f') ? 4 : 8, rhs.Bits) { LiteralSite = n > 0 && body.Instructions[n - 1].Op.Name is "ldc.r4" or "ldc.r8" ? (ulong)body.Instructions[n - 1].Offset : null };
                    else if (rhs.Kind is "parameter" or "scalar field")
                    {
                        string? typeName = rhs.Kind == "scalar field" ? rhs.Text : rhs.Text.StartsWith("arg", StringComparison.Ordinal) && int.TryParse(rhs.Text.AsSpan(3), out int index) && (uint)index < signature.ParameterTypes.Length ? signature.ParameterTypes[index] : null;
                        if (typeName is "System.Single" or "System.Double") scalarOperations[at] = new(site, name, operand, typeName == "System.Single" ? 4 : 8, 0) { RightOperand = Text(rhs) };
                    }
                }
                if (name is "add" or "add.ovf" or "add.ovf.un" or "sub" or "sub.ovf" or "sub.ovf.un")
                {
                    bool isAdd = name.StartsWith("add", StringComparison.Ordinal);
                    static bool IsNumericFieldLoad(FrameValue? v) =>
                        v is { Kind: "scalar field", Origin.Length: > 0 } ||
                        v is { Kind: "receiver", Bits: 0, Origin.Length: > 0 } && Slice.IsNumericRmwType(v.Text);
                    var (fieldVal, otherVal) = IsNumericFieldLoad(lhs) ? (lhs, rhs)
                        : isAdd && IsNumericFieldLoad(rhs) ? (rhs, lhs) : (null, null);
                    if (fieldVal != null && otherVal != null && CilRmwDirection(isAdd, fieldVal.Text, otherVal) is { } dir)
                    {
                        fieldRmwExprs[site] = (fieldVal.Origin, dir);
                        exprBits = site;
                    }
                }
                if (name is "add" or "add.ovf" or "add.ovf.un" or "sub" or "sub.ovf" or "sub.ovf.un" or "mul" or "mul.ovf" or "mul.ovf.un" or "div" or "div.un")
                {
                    string baseOp = name.StartsWith("add", StringComparison.Ordinal) ? "add"
                        : name.StartsWith("sub", StringComparison.Ordinal) ? "sub"
                        : name.StartsWith("mul", StringComparison.Ordinal) ? "mul" : "div";
                    string family = baseOp is "add" or "sub" ? "addsub" : "muldiv";
                    if (baseOp == "sub" && rhs is { Kind: "expression" or "arith", Bits: > 0 } &&
                        arithExprSites.TryGetValue(rhs.Bits, out var subArith) && subArith.Family == "addsub")
                        invalidatedArithSites.Add(subArith.At);
                    if (baseOp == "div" && rhs is { Kind: "expression" or "arith", Bits: > 0 } &&
                        arithExprSites.TryGetValue(rhs.Bits, out var divArith) && divArith.Family == "muldiv")
                        invalidatedArithSites.Add(divArith.At);

                    bool isFloat = IsCilFloatValue(lhs) || IsCilFloatValue(rhs);
                    var leftOp = ToCilOperand(lhs, isFloat);
                    var rightOp = ToCilOperand(rhs, isFloat);
                    bool lhsNeg = IsCilNegated(lhs);
                    bool rhsNeg = IsCilNegated(rhs);
                    ArithmeticOp? builtArith = null;
                    if (isFloat)
                    {
                        if (rightOp.Kind == "float-const" && leftOp.Kind != "float-const")
                            builtArith = ArithmeticOpParity.BuildFloatConst(site, family, baseOp, leftOp.Kind is "field" or "param" ? leftOp.Key : "", rightOp.FloatValue, rightOp.Text, constOnLeft: false, operandNegated: lhsNeg);
                        else if (leftOp.Kind == "float-const" && rightOp.Kind != "float-const")
                            builtArith = ArithmeticOpParity.BuildFloatConst(site, family, baseOp, rightOp.Kind is "field" or "param" ? rightOp.Key : "", leftOp.FloatValue, leftOp.Text, constOnLeft: true, operandNegated: rhsNeg);
                        else if (leftOp.Kind == "field" && rightOp.Kind == "field")
                            builtArith = ArithmeticOpParity.BuildFieldPair(site, family, baseOp, leftOp.Key, rightOp.Key, lhsNeg, rhsNeg);
                    }
                    else
                    {
                        if (rightOp.Kind == "int-const" && leftOp.Kind != "int-const")
                            builtArith = ArithmeticOpParity.BuildIntConst(site, family, baseOp, leftOp.Kind is "field" or "param" ? leftOp.Key : "", rightOp.IntValue, constOnLeft: false, operandNegated: lhsNeg);
                        else if (leftOp.Kind == "int-const" && rightOp.Kind != "int-const")
                            builtArith = ArithmeticOpParity.BuildIntConst(site, family, baseOp, rightOp.Kind is "field" or "param" ? rightOp.Key : "", leftOp.IntValue, constOnLeft: true, operandNegated: rhsNeg);
                        else if (leftOp.Kind == "field" && rightOp.Kind == "field")
                            builtArith = ArithmeticOpParity.BuildFieldPair(site, family, baseOp, leftOp.Key, rightOp.Key, lhsNeg, rhsNeg);
                    }
                    if (builtArith != null)
                    {
                        cilArithmeticOps[at] = builtArith;
                        arithExprSites[site] = (at, family);
                        exprBits = site;
                        fallbackKind ??= "arith";
                    }
                }
                string? right = Text(rhs);
                string? left = unary ? "" : Text(lhs);
                stack.Add(left == null || right == null || left.Length + right.Length > 256
                    ? (fallbackKind != null && exprBits > 0 ? new(fallbackKind, "", exprBits) : null)
                    : new("expression", unary ? $"{name}({right})" : $"{name}({left},{right})", exprBits)
                    {
                        Condition = BitCondition.Managed(name, lhs, rhs)
                    });
            }
            else if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
            {
                var instance = op == OpCodes.Ldvirtftn ? Pop() : null;
                string function = names.Method(i.Member)!;
                usages[at] = new(site, new(i.Member.Kind == HandleKind.MethodSpecification ? 6 : 3, MetadataTokens.GetRowNumber(i.Member), function));
                stack.Add(new("method pointer", function, Origin: instance?.Origin ?? ""));
            }
            else if (op == OpCodes.Conv_R8)
            {
                var val = Pop();
                if (val is { Kind: "scalar" })
                {
                    double d = val.Text.EndsWith('f') ? BitConverter.UInt32BitsToSingle((uint)val.Bits) : BitConverter.UInt64BitsToDouble(val.Bits);
                    ulong bits = BitConverter.DoubleToUInt64Bits(d);
                    stack.Add(new("scalar", Slice.Immediate("System.Double", bits, 8)!, bits));
                }
                else if (val is { Kind: "scalar field", Text: "System.Single" or "System.Double" })
                {
                    stack.Add(val);
                }
                else if (val is { Kind: "expression", Bits: > 0 } && fieldRmwExprs.ContainsKey(val.Bits))
                {
                    stack.Add(val);
                }
                else
                {
                    stack.Add(null);
                }
            }
            else if (op == OpCodes.Conv_R4)
            {
                var val = Pop();
                if (val is { Kind: "scalar" } && val.Text.EndsWith('f'))
                    stack.Add(val);
                else if (val is { Kind: "scalar field", Text: "System.Single" })
                    stack.Add(val);
                else if (val is { Kind: "expression", Bits: > 0 } && fieldRmwExprs.ContainsKey(val.Bits))
                    stack.Add(val);
                else
                    stack.Add(null);
            }
            else if (name is "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i4" or "conv.u4" or "conv.i8" or "conv.u8" or "conv.ovf.u8" or "conv.ovf.u8.un")
            {
                var val = Pop();
                if (name is "conv.u8" or "conv.ovf.u8" or "conv.ovf.u8.un" && CouldBeDouble(val, signature))
                    hasDoubleToUInt64 = true;
                bool extendZero = name == "conv.i8" && val is { Kind: "integer", Bits: 0 };
                stack.Add(extendZero || val is { Kind: "expression", Bits: > 0 } && fieldRmwExprs.ContainsKey(val.Bits) ? val : null);
            }
            else if (op == OpCodes.Box || op == OpCodes.Castclass || op == OpCodes.Unbox_Any)
            {
                var val = Pop();
                string targetType = names.Owner(i.Member);
                bool keepString = val?.Kind is "usage" or "formal" or "string choice" or "call term" or "partial formals" &&
                    (targetType is "System.String" or "System.Object" || targetType.StartsWith('!'));
                stack.Add(keepString ? val : null);
            }
            else if (op == OpCodes.Ret)
            {
                var value = signature.ReturnType == "System.Void" ? null : Pop();
                vectorReturns.Remove(at);
                if (signature.ReturnType == "System.Boolean" && value is { Kind: "expression" } && vectorExprCompares.TryGetValue(value.Bits, out var retVec))
                {
                    consumedVectorExprs.Add(value.Bits);
                    vectorReturns[at] = (site, retVec.LeftSource, retVec.LeftAxis, retVec.RightSource, retVec.RightAxis, retVec.Relation);
                }
                numericCompares.Remove(at);
                if (signature.ReturnType == "System.Boolean" && ResolveNumCompare(value) is { } retNumCmp)
                {
                    if (CompareDirectionParity.Build(site, retNumCmp.Left, retNumCmp.Right, retNumCmp.IsFloat, retNumCmp.Rel, 0, 0,
                        directBoolResultOnRawTrue: !retNumCmp.Inverted) is { } builtRetCmp)
                        numericCompares[at] = builtRetCmp;
                }
                returns[at] = new(site, signature.ReturnType, signature.ReturnType == "System.Void" ? "" : value is { Origin.Length: > 0 } ? value.Origin : value?.Text) { StringValue = value, SourceCall = value is { Kind: "result" } && value.Origin.StartsWith("call:", StringComparison.Ordinal) && ulong.TryParse(value.Origin.AsSpan(5), out ulong source) ? source : null };
                retValues[at] = value;
            }
            else if (op == OpCodes.Leave || op == OpCodes.Leave_S) stack.Clear();
            else if (name.StartsWith("ldelem", StringComparison.Ordinal))
            {
                arrayIndexLoads.Remove(at);
                var indexValue = Pop();
                var array = Pop();
                if (array?.Origin is { Length: > 0 } arrayOrigin)
                {
                    if (TryParseIntegerOffset(indexValue, out string indexOrigin, out int indexOffset))
                        arrayIndexLoads[at] = new(site, arrayOrigin, indexOrigin, indexOffset);
                    else
                        arrayIndexLoads[at] = new(site, arrayOrigin, "?", 0);
                }
                stack.Add(null);
            }
            else if (name.StartsWith("stelem", StringComparison.Ordinal))
            {
                Pop();
                Pop();
                var array = Pop();
                elementWrites[at] = new(site, array?.Origin is { Length: > 0 } origin ? origin : null);
            }
            else if (op == OpCodes.Initobj)
            {
                var dest = Pop();
                MarkFieldAddressMutated(dest);
                MarkReceiverWritten(dest);
                foreach (int addrIdx in addressed) locals[addrIdx] = null;
            }
            else if (op == OpCodes.Stobj || op == OpCodes.Cpobj || name.StartsWith("stind.", StringComparison.Ordinal))
            {
                Pop();
                var dest = Pop();
                MarkFieldAddressMutated(dest);
                MarkReceiverWritten(dest);
                foreach (int addrIdx in addressed) locals[addrIdx] = null;
            }
            else
            {
                if (op.StackBehaviourPop == StackBehaviour.Varpop || op.StackBehaviourPush == StackBehaviour.Varpush)
                {
                    unknowns[at] = new(site, "Unknown CIL stack effect."); continue;
                }
                int count = op.StackBehaviourPop == StackBehaviour.Pop0 ? 0 : op.StackBehaviourPop.ToString().Split('_').Length;
                for (int p = 0; p < count; p++) Pop();
                if (op.StackBehaviourPush != StackBehaviour.Push0) stack.Add(null);
            }
            if (stops != null && calls.TryGetValue(at, out var call) && stops(call)) continue;
            State output = new([.. stack], locals);
            if (body.Regions.Length != 0 && (op == OpCodes.Leave || op == OpCodes.Leave_S)) output = new([], new FrameValue?[locals.Length]);
            foreach (int target in i.Targets) Merge(indices[target], output);
            if (op.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && n + 1 < body.Instructions.Length) Merge(n + 1, output);
        }
        List<ArrayElement> initializers = [];
        var consumers = arrayUses.SelectMany(p => p.Value.Distinct().Select(array => (array, n: p.Key))).ToLookup(p => p.array, p => p.n);
        foreach (var call in calls.Values)
        foreach (var argument in call.Arguments)
        {
            if (argument is not { Type: "System.Object[]", Value: { Kind: "object array" } array } ||
                call.Candidates is not [var target]) continue;
            if (ambiguousArrays.Contains(array)) continue;
            int end = indices[(int)call.Site];
            if (inputs[end].Stack.Count(v => v == array) != 1) continue;
            var stores = new List<StringSink>();
            foreach (int n in consumers[array])
            {
                if (n == end) continue;
                var stack = inputs[n].Stack;
                var instruction = body.Instructions[n];
                if (instruction.Op != OpCodes.Stelem_Ref || arrayUses[n].Count(v => v == array) != 1 || stack[^3] != array) { stores.Clear(); break; }
                stores.Add(new((ulong)instruction.Offset, call.Site, target, argument.Position - (call.Arguments[0].Role == "receiver" ? 1 : 0), stack[^1]));
            }
            if (argument == call.Arguments[^1])
                foreach (var store in stores) stringSinks[(int)store.Store] = store;
            if (stores.Count < 2 || inputs[indices[(int)array.Bits]].Stack.LastOrDefault() is not { Kind: "integer" } length ||
                length.Bits != (ulong)stores.Count) continue;
            foreach (var store in stores)
            {
                var stack = inputs[indices[(int)store.Store]].Stack;
                int elementIndex = stack[^2] is { Kind: "integer" } index && index.Bits < length.Bits ? (int)index.Bits : -1;
                initializers.Add(new(store.Store, array.Bits, elementIndex, store.Value));
            }
        }
        var arrayStores = stringSinks.Values.Select(s => s.Store).ToHashSet();
        HashSet<FrameValue> stringReads = [];
        foreach (var (n, state) in inputs)
        {
            var op = body.Instructions[n].Op;
            if (!(op.FlowControl == FlowControl.Cond_Branch || op.Name is "ceq" or "cgt" or "cgt.un" or "clt" or "clt.un" or "stsfld" or "stfld" or "ldfld" or "ldflda" or "ldlen" or "stobj" or "stind.ref" ||
                op.Name!.StartsWith("stelem", StringComparison.Ordinal) && !arrayStores.Contains((ulong)body.Instructions[n].Offset))) continue;
            int count = op.StackBehaviourPop.ToString().Split('_').Length;
            foreach (var value in state.Stack.TakeLast(count))
                if (value?.Kind is "usage" or "formal" or "string choice" or "call term" or "result") stringReads.Add(value);
        }
        foreach (int s in mutatedFieldAddresses)
            if (fields.TryGetValue(s, out var fa) && fa.Access == OpAccess.Read)
                fields[s] = fa with { Access = OpAccess.ReadWrite };
        var contractFlow = body.Blocks();
        var contractFields = fields.OrderBy(p => p.Key).Select(p => p.Value).ToArray();
        var contractCalls = calls.OrderBy(p => p.Key).Select(p => p.Value).ToArray();
        var contractReturns = returns.Values.ToArray();

        List<(long CaseValue, ulong Target, ulong DispatchSite)> cilSwitchCases = [];
        HashSet<ulong> cilSwitchDefaults = [];
        foreach (var (swAt, swMap) in switches)
        {
            long baseOffset = switchBaseOffsets.GetValueOrDefault(swAt);
            cilSwitchDefaults.Add(swMap.Default);
            foreach (var arm in swMap.Arms)
                if (arm.Kind == "case" && arm.Cases is [long idx])
                    cilSwitchCases.Add((baseOffset + idx, arm.Target, swMap.Site));
        }
        foreach (var group in eqBranches.Values.GroupBy(b => b.ExprKey, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            if (items.Select(x => x.CaseValue).Distinct().Count() < 2) continue;
            var dispatchBlockStarts = items.Select(x => contractFlow.FirstOrDefault(b => b.Sites.Contains(x.Site))?.Start ?? ulong.MaxValue).ToHashSet();
            foreach (var item in items)
            {
                cilSwitchCases.Add((item.CaseValue, item.EqualTarget, item.Site));
                if (!dispatchBlockStarts.Contains(item.ElseTarget))
                    cilSwitchDefaults.Add(item.ElseTarget);
            }
        }
        var switchCaseWrites = SwitchFieldWriteParity.ExtractIsolatedCaseWrites(contractFlow, contractFields, contractCalls, type, cilSwitchCases, cilSwitchDefaults);

        List<VectorAxisCompare> vectorAxisCompares = [];
        foreach (var br in vectorBranches.Values)
        {
            var (resolvedRel, isReturnOrGuard) = VectorAxisCompareParity.ResolveBranchPolarity(contractFlow, contractFields, contractCalls, contractReturns, br.Taken, br.Fallthrough, br.Relation);
            vectorAxisCompares.Add(VectorAxisCompareParity.Canonicalize(br.Site, br.LeftSource, br.LeftAxis, br.RightSource, br.RightAxis, resolvedRel, isReturnOrGuard));
        }
        foreach (var ret in vectorReturns.Values)
            vectorAxisCompares.Add(VectorAxisCompareParity.Canonicalize(ret.Site, ret.LeftSource, ret.LeftAxis, ret.RightSource, ret.RightAxis, ret.Relation, true));
        foreach (var (exprSite, expr) in vectorExprCompares)
        {
            if (consumedVectorExprs.Contains(exprSite)) continue;
            vectorAxisCompares.Add(VectorAxisCompareParity.Canonicalize(exprSite, expr.LeftSource, expr.LeftAxis, expr.RightSource, expr.RightAxis, null, false));
        }

        var (collectionAddLiterals, unresolvedCollectionAddTypes, collectionAddPartial, callArgLiterals, unresolvedCallArgSlots, returnConstants, returnConstantsPartial, guardReturnChoices, discardedQueryCalls) = ExtractCilCallLiterals(metadata, names, body, indices, contractCalls, calls, signature.ReturnType, retValues, inputs, body.Regions.Length == 0 && unknowns.Count == 0);

        var cilFlowByStart = contractFlow.ToDictionary(b => b.Start);
        var cilNumericCompares = numericCompares
            .OrderBy(p => p.Key)
            .Select(p => p.Value)
            .Where(nc =>
            {
                if (nc.DirectBoolFieldWrite == null) return true;
                if (!fields.TryGetValue((int)nc.Site, out var storeField)) return false;
                var storeBlock = contractFlow.FirstOrDefault(b => b.Sites.Contains(nc.Site));
                return storeBlock != null && BranchPolarityParity.IsFinalBypassStore(contractFlow, cilFlowByStart, contractFields, storeField, storeBlock.Start);
            })
            .ToArray();

        return contract with { Flow = contractFlow, Initializers = [.. initializers], FloatCuts = [.. floatCuts.Values], FloatBranches = [.. floatBranches.Values], MaskTests = [.. maskTests.Values], StringSinks = [.. stringSinks.Values], StringReads = [.. stringReads], ScalarOperations = [.. scalarOperations.Values], Usages = [.. usages.Values], Operations = [.. operations.Values], Predicates = [.. predicates.Values], BoolGuardBranches = [.. boolGuardBranches.OrderBy(p => p.Key).Select(p => p.Value)], NumericCompares = cilNumericCompares, ArithmeticOps = [.. cilArithmeticOps.Where(p => !invalidatedArithSites.Contains(p.Key)).OrderBy(p => p.Key).Select(p => p.Value)], NullBranches = [.. nullBranches.Values], ElementWrites = [.. elementWrites.OrderBy(p => p.Key).Select(p => p.Value)], ArrayIndexLoads = [.. arrayIndexLoads.OrderBy(p => p.Key).Select(p => p.Value)], SwitchCaseWrites = switchCaseWrites, VectorAxisCompares = [.. vectorAxisCompares], CollectionAddLiterals = collectionAddLiterals, UnresolvedCollectionAddTypes = unresolvedCollectionAddTypes, CollectionAddPartial = collectionAddPartial, CallArgLiterals = callArgLiterals, UnresolvedCallArgSlots = unresolvedCallArgSlots, ReturnConstants = returnConstants, ReturnConstantsPartial = returnConstantsPartial, GuardReturnChoices = guardReturnChoices, DiscardedQueryCalls = discardedQueryCalls, FieldTests = [.. fieldTests.Values], FloatThresholdCompares = [.. floatThresholdCompares.Values], Switches = [.. switches.Values], Delegates = [.. delegates.Values], DelegateInvokes = [.. delegateInvokes.Values], CompleteExtent = body.Regions.Length == 0 && unknowns.Count == 0, OpaqueHandler = body.Regions.Length != 0, WritesReceiver = writesReceiver, HasDoubleToUInt64 = hasDoubleToUInt64, Calls = contractCalls, Fields = contractFields, Returns = contractReturns, Literals = [.. literals.Values], Unknowns = [.. unknowns.Values] };
    }

    static bool CouldBeDouble(FrameValue? val, MethodSignature<string> signature)
    {
        if (val == null) return true;
        if (val.Kind == "integer") return false;
        if (val.Kind == "scalar") return val.Text.EndsWith('d');
        if (val.Kind == "scalar field") return val.Text == "System.Double";
        if (val.Kind == "parameter" && val.Text.StartsWith("arg", StringComparison.Ordinal) &&
            int.TryParse(val.Text.AsSpan(3), CultureInfo.InvariantCulture, out int idx) &&
            (uint)idx < signature.ParameterTypes.Length)
            return signature.ParameterTypes[idx] == "System.Double";
        if (val.Kind == "result")
            return val.Text.EndsWith("->System.Double", StringComparison.Ordinal);
        return true;
    }

    enum LocalTypeKind { External, NonEnum, Int32Enum, OtherEnum }

    static (CollectionAddLiteral[] Literals, string[] UnresolvedTypes, bool Partial, CallArgLiteral[] CallArgLiterals, CallArgSlot[] UnresolvedCallArgSlots, int[] ReturnConstants, bool ReturnConstantsPartial, GuardReturnChoice[] GuardReturnChoices, QueryCallSite[] DiscardedQueryCalls) ExtractCilCallLiterals(
        MetadataReader metadata,
        CallNames names,
        CilBody body,
        Dictionary<int, int> indices,
        CallSite[] calls,
        Dictionary<int, CallSite> callsByOffset,
        string returnType,
        Dictionary<int, FrameValue?> retValues,
        Dictionary<int, State> inputs,
        bool completeNonOpaque)
    {
        var reachable = inputs.Keys.ToHashSet();
        static bool IsKnownNonEnumSystemType(string typeName) => typeName is
            "System.Boolean" or "System.Byte" or "System.SByte" or
            "System.Int16" or "System.UInt16" or "System.UInt32" or
            "System.Int64" or "System.UInt64" or "System.Char" or
            "System.Single" or "System.Double" or "System.Decimal" or
            "System.String" or "System.Object" or "System.IntPtr" or
            "System.UIntPtr" or "System.Void" or "System.Type" or
            "System.Guid" or "System.DateTime" or "System.TimeSpan";

        Dictionary<string, LocalTypeKind>? typeCache = null;
        LocalTypeKind ClassifyLocalType(string typeName)
        {
            typeCache ??= new Dictionary<string, LocalTypeKind>(StringComparer.Ordinal);
            if (typeCache.TryGetValue(typeName, out var cached)) return cached;
            var found = LocalTypeKind.External;
            foreach (var handle in metadata.TypeDefinitions)
            {
                if (names.GetTypeFromDefinition(metadata, handle, 0) != typeName) continue;
                var td = metadata.GetTypeDefinition(handle);
                if (td.BaseType.IsNil || names.Owner(td.BaseType) != "System.Enum")
                {
                    found = LocalTypeKind.NonEnum;
                }
                else
                {
                    found = LocalTypeKind.OtherEnum;
                    foreach (var fieldHandle in td.GetFields())
                    {
                        var fd = metadata.GetFieldDefinition(fieldHandle);
                        if (!metadata.StringComparer.Equals(fd.Name, "value__")) continue;
                        string underlying = fd.DecodeSignature(names, default);
                        found = underlying is "System.Int32" or "System.UInt32" ? LocalTypeKind.Int32Enum : LocalTypeKind.OtherEnum;
                        break;
                    }
                }
                break;
            }
            typeCache[typeName] = found;
            return found;
        }

        List<int>[]? cilPreds = null;
        List<int>[] GetPreds()
        {
            if (cilPreds != null) return cilPreds;
            cilPreds = new List<int>[body.Instructions.Length];
            for (int k = 0; k < cilPreds.Length; k++) cilPreds[k] = [];
            for (int k = 0; k < body.Instructions.Length; k++)
            {
                if (!reachable.Contains(k)) continue;
                var ins = body.Instructions[k];
                foreach (int target in ins.Targets)
                    if (indices.TryGetValue(target, out int targetIdx))
                        cilPreds[targetIdx].Add(k);
                if (ins.Op.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && k + 1 < body.Instructions.Length)
                    cilPreds[k + 1].Add(k);
            }
            return cilPreds;
        }

        bool TryResolveMergedImmediates(ulong site, out List<int> immediates)
        {
            immediates = [];
            if (!indices.TryGetValue((int)site, out int callIdx)) return false;
            var preds = GetPreds();
            if (preds[callIdx].Count < 2) return false;
            foreach (int pred in preds[callIdx])
            {
                int src = pred;
                if (body.Instructions[src].Op == OpCodes.Br || body.Instructions[src].Op == OpCodes.Br_S)
                {
                    if (src == 0 || preds[src].Count != 1 || preds[src][0] != src - 1) return false;
                    src--;
                }
                if (body.Instructions[src].Int32Constant is not int imm) return false;
                immediates.Add(imm);
            }
            return immediates.Count >= 2;
        }

        bool TryResolveLocalMergedReturn(ulong retSite, out List<int> immediates)
        {
            immediates = [];
            if (!indices.TryGetValue((int)retSite, out int retIdx) || retIdx == 0) return false;
            var preds = GetPreds();
            if (preds[retIdx].Count != 1 || preds[retIdx][0] != retIdx - 1) return false;
            if (body.Instructions[retIdx - 1].LoadedLocal is not int localIdx) return false;
            var ldlocPreds = preds[retIdx - 1];
            if (ldlocPreds.Count == 0) return false;
            foreach (int pred in ldlocPreds)
            {
                int src = pred;
                if (body.Instructions[src].Op == OpCodes.Br || body.Instructions[src].Op == OpCodes.Br_S)
                {
                    if (src == 0 || preds[src].Count != 1 || preds[src][0] != src - 1) return false;
                    src--;
                }
                if (body.Instructions[src].StoredLocal != localIdx) return false;
                if (src == 0 || preds[src].Count != 1 || preds[src][0] != src - 1) return false;
                if (body.Instructions[src - 1].Int32Constant is not int imm) return false;
                immediates.Add(imm);
            }
            return immediates.Count != 0;
        }

        HashSet<int> returnConstantSet = [];
        bool returnConstantsPartial = false;
        bool trackReturn = returnType == "System.Int32";
        if (!trackReturn && returnType != "System.Void" && !returnType.StartsWith('!') &&
            !IsKnownNonEnumSystemType(returnType) && returnType.IndexOfAny(['[', '<', '&', '*']) < 0)
        {
            var retKind = ClassifyLocalType(returnType);
            if (retKind == LocalTypeKind.OtherEnum)
                returnConstantsPartial = true;
            else if (retKind != LocalTypeKind.NonEnum)
                trackReturn = true;
        }

        if (trackReturn && reachable.Any(k => body.Instructions[k].Op.FlowControl == FlowControl.Throw))
            returnConstantsPartial = true;

        if (trackReturn && !returnConstantsPartial && retValues.Count != 0)
        {
            foreach (var (retAt, retVal) in retValues)
            {
                if (retVal is { Kind: "integer" } directRet)
                {
                    returnConstantSet.Add(unchecked((int)directRet.Bits));
                    continue;
                }
                if (TryResolveMergedImmediates((ulong)retAt, out var mergedRet))
                {
                    returnConstantSet.UnionWith(mergedRet);
                    continue;
                }
                if (TryResolveLocalMergedReturn((ulong)retAt, out var localMergedRet))
                {
                    returnConstantSet.UnionWith(localMergedRet);
                    continue;
                }
                returnConstantsPartial = true;
                break;
            }
        }
        int[] returnConstants = returnConstantsPartial ? [] : [.. returnConstantSet.Order()];

        List<GuardReturnChoice> guardReturnChoices = [];
        if (completeNonOpaque && trackReturn && calls.Length != 0)
        {
            foreach (var (n, state) in inputs)
            {
                var ins = body.Instructions[n];
                var op = ins.Op;
                if (op != OpCodes.Brfalse && op != OpCodes.Brfalse_S && op != OpCodes.Brtrue && op != OpCodes.Brtrue_S)
                    continue;
                var top = state.Stack.LastOrDefault();
                int callAt = -1;
                bool negated = false;
                if (top is { Kind: "result", Origin: var origin } && origin.StartsWith("call:", StringComparison.Ordinal) &&
                    int.TryParse(origin.AsSpan(5), CultureInfo.InvariantCulture, out int directAt))
                {
                    callAt = directAt;
                }
                else if (top is { Kind: "expression", Text: var expr } && TryParseCeqConst(expr, out string ceqKey, out long ceqVal) &&
                    ceqVal == 0 && ceqKey.StartsWith("call:", StringComparison.Ordinal) &&
                    int.TryParse(ceqKey.AsSpan(5), CultureInfo.InvariantCulture, out int negAt))
                {
                    callAt = negAt;
                    negated = true;
                }
                if (callAt < 0 || !callsByOffset.TryGetValue(callAt, out var guardCall))
                    continue;
                if (guardCall.Candidates is not [var rawGuardCallee] || guardCall.Result?.Type != "System.Boolean")
                    continue;
                if (n + 1 >= body.Instructions.Length || !indices.TryGetValue(ins.Targets[0], out int takenIdx))
                    continue;

                bool isBrTrue = op == OpCodes.Brtrue || op == OpCodes.Brtrue_S;
                if (negated) isBrTrue = !isBrTrue;
                int trueIdx = isBrTrue ? takenIdx : n + 1;
                int falseIdx = isBrTrue ? n + 1 : takenIdx;
                if (TryResolveCilConstReturnArm(body, indices, trueIdx, out int trueVal) &&
                    TryResolveCilConstReturnArm(body, indices, falseIdx, out int falseVal) &&
                    trueVal != falseVal)
                {
                    guardReturnChoices.Add(new((ulong)callAt, CallSite.Signature(rawGuardCallee), trueVal, falseVal));
                }
            }
        }

        List<QueryCallSite> discardedQueryCalls = [];
        if (completeNonOpaque && calls.Length != 0)
        {
            var preds = GetPreds();
            foreach (var call in calls)
            {
                if (call.Candidates is not [var rawCallee])
                    continue;
                if (call.Result is not { Type: var retType } || retType == "System.Void")
                    continue;
                if (!indices.TryGetValue((int)call.Site, out int callIdx))
                    continue;
                var callOp = body.Instructions[callIdx].Op;
                if (callOp != OpCodes.Call && callOp != OpCodes.Callvirt)
                    continue;
                string callee = CallSite.Signature(rawCallee);
                if (!DiscardedQueryParity.IsQueryCallee(callee))
                    continue;
                if (call.Arguments.Any(a => !a.IsImplicit && a.Type.EndsWith('&')))
                    continue;
                if (callIdx + 1 < body.Instructions.Length &&
                    body.Instructions[callIdx + 1].Op == OpCodes.Pop &&
                    preds[callIdx + 1].Count == 1)
                {
                    discardedQueryCalls.Add(new(call.Site, callee));
                }
            }
        }

        if (calls.Length == 0) return ([], [], false, [], [], returnConstants, returnConstantsPartial, [.. guardReturnChoices], [.. discardedQueryCalls]);

        List<CollectionAddLiteral> results = [];
        HashSet<string> unresolvedTypes = new(StringComparer.Ordinal);
        bool partial = false;
        List<CallArgLiteral> argLiterals = [];
        HashSet<CallArgSlot> unresolvedArgSlots = [];

        foreach (var call in calls)
        {
            if (call.Candidates is not [var rawCallee])
                continue;

            if (CollectionAddParity.TryGetCollectionAddElementType(rawCallee, out string? elemType))
            {
                if (elemType == null || elemType.StartsWith('!'))
                {
                    partial = true;
                    continue;
                }

                if (elemType != "System.Int32")
                {
                    if (IsKnownNonEnumSystemType(elemType) || elemType.IndexOfAny(['[', '<', '&', '*']) >= 0)
                        continue;
                    var localKind = ClassifyLocalType(elemType);
                    if (localKind == LocalTypeKind.NonEnum) continue;
                    if (localKind == LocalTypeKind.OtherEnum)
                    {
                        unresolvedTypes.Add(elemType);
                        continue;
                    }
                }

                var valueArg = call.Arguments.FirstOrDefault(a => !a.IsImplicit);
                if (valueArg is { Value: { Kind: "integer" } direct })
                {
                    results.Add(new(call.Site, elemType, unchecked((int)direct.Bits)));
                    continue;
                }

                if (valueArg is { Value: null } && TryResolveMergedImmediates(call.Site, out var merged))
                {
                    foreach (int imm in merged)
                        results.Add(new(call.Site, elemType, imm));
                    continue;
                }

                unresolvedTypes.Add(elemType);
                continue;
            }

            string callee = CallSite.Signature(rawCallee);
            if (TailMergeCallArgParity.IsExcludedCallee(callee))
                continue;

            int formalCount = 0;
            foreach (var a in call.Arguments)
                if (!a.IsImplicit)
                    formalCount++;
            if (formalCount == 0)
                continue;

            int formalSlot = 0;
            foreach (var arg in call.Arguments)
            {
                if (arg.IsImplicit)
                    continue;
                int slotIdx = formalSlot++;
                string argType = arg.Type;
                if (argType.StartsWith('!'))
                {
                    unresolvedArgSlots.Add(new(callee, slotIdx));
                    continue;
                }
                if (argType != "System.Int32")
                {
                    if (IsKnownNonEnumSystemType(argType) || argType.IndexOfAny(['[', '<', '&', '*']) >= 0)
                        continue;
                    var localKind = ClassifyLocalType(argType);
                    if (localKind == LocalTypeKind.NonEnum) continue;
                    if (localKind == LocalTypeKind.OtherEnum)
                    {
                        unresolvedArgSlots.Add(new(callee, slotIdx));
                        continue;
                    }
                }

                if (arg.Value is { Kind: "integer" } directArg)
                {
                    argLiterals.Add(new(call.Site, callee, slotIdx, unchecked((int)directArg.Bits)));
                    continue;
                }

                if (arg.Value == null && slotIdx == formalCount - 1 && TryResolveMergedImmediates(call.Site, out var mergedArg))
                {
                    foreach (int imm in mergedArg)
                        argLiterals.Add(new(call.Site, callee, slotIdx, imm));
                    continue;
                }

                unresolvedArgSlots.Add(new(callee, slotIdx));
            }
        }

        return (
            [.. results],
            [.. unresolvedTypes.Order(StringComparer.Ordinal)],
            partial,
            [.. argLiterals],
            [.. unresolvedArgSlots.OrderBy(s => s.Callee, StringComparer.Ordinal).ThenBy(s => s.ArgSlot)],
            returnConstants,
            returnConstantsPartial,
            [.. guardReturnChoices],
            [.. discardedQueryCalls]);
    }

    static long ParseSwitchBaseOffset(FrameValue? value)
    {
        if (value is not { Kind: "expression", Text: var expr } || !expr.EndsWith(')')) return 0;
        bool isSub = expr.StartsWith("sub(", StringComparison.Ordinal);
        bool isAdd = !isSub && expr.StartsWith("add(", StringComparison.Ordinal);
        if (!isSub && !isAdd) return 0;
        string inner = expr[4..^1];
        int comma = inner.LastIndexOf(',');
        if (comma <= 0 || !long.TryParse(inner.AsSpan(comma + 1), CultureInfo.InvariantCulture, out long k)) return 0;
        return isSub ? k : -k;
    }

    internal static bool TryResolveCilConstReturnArm(CilBody body, Dictionary<int, int> indices, int startIdx, out int value)
    {
        bool TryAdvancePastNopAndBr(int startIdx, out int landedIdx)
        {
            landedIdx = startIdx;
            HashSet<int> seen = [];
            for (int step = 0; step < 16 && (uint)landedIdx < (uint)body.Instructions.Length; step++)
            {
                if (!seen.Add(landedIdx)) return false;
                var op = body.Instructions[landedIdx].Op;
                if (op == OpCodes.Nop) { landedIdx++; continue; }
                if (op == OpCodes.Br || op == OpCodes.Br_S)
                {
                    if (!indices.TryGetValue(body.Instructions[landedIdx].Targets[0], out landedIdx))
                        return false;
                    continue;
                }
                return true;
            }
            return false;
        }

        value = 0;
        if (!TryAdvancePastNopAndBr(startIdx, out int idx)) return false;
        if (body.Instructions[idx].Int32Constant is not int imm) return false;
        if (!TryAdvancePastNopAndBr(idx + 1, out int afterConst)) return false;
        if (body.Instructions[afterConst].Op == OpCodes.Ret)
        {
            value = imm;
            return true;
        }
        if (body.Instructions[afterConst].StoredLocal is int storeLoc)
        {
            if (!TryAdvancePastNopAndBr(afterConst + 1, out int loadIdx)) return false;
            if (body.Instructions[loadIdx].LoadedLocal != storeLoc) return false;
            if (!TryAdvancePastNopAndBr(loadIdx + 1, out int retIdx)) return false;
            if (body.Instructions[retIdx].Op == OpCodes.Ret)
            {
                value = imm;
                return true;
            }
        }
        return false;
    }

    static bool TryParseCeqConst(string expr, out string key, out long value)
    {
        key = "";
        value = 0;
        if (!expr.StartsWith("ceq(", StringComparison.Ordinal) || !expr.EndsWith(')')) return false;
        string inner = expr[4..^1];
        int comma = inner.IndexOf(',');
        if (comma <= 0 || inner.IndexOf(',', comma + 1) >= 0) return false;
        string lhs = inner[..comma], rhs = inner[(comma + 1)..];
        if (long.TryParse(rhs, CultureInfo.InvariantCulture, out value) && !long.TryParse(lhs, CultureInfo.InvariantCulture, out _)) { key = lhs; return true; }
        if (long.TryParse(lhs, CultureInfo.InvariantCulture, out value) && !long.TryParse(rhs, CultureInfo.InvariantCulture, out _)) { key = rhs; return true; }
        return false;
    }

    static string ResolveCilVectorSource(FrameValue? receiver, string origin, FrameValue?[] locals, Dictionary<int, CallSite> calls, int depth = 0)
    {
        if (depth >= 4) return origin;
        FrameValue? source = receiver;
        if (origin.StartsWith("local", StringComparison.Ordinal) && int.TryParse(origin.AsSpan(5), CultureInfo.InvariantCulture, out int locIdx) && (uint)locIdx < (uint)locals.Length)
            source = locals[locIdx];
        if (source is { Kind: "result" } && source.Origin.StartsWith("call:", StringComparison.Ordinal) &&
            int.TryParse(source.Origin.AsSpan(5), CultureInfo.InvariantCulture, out int callAt) &&
            calls.TryGetValue(callAt, out var call) && call.Candidates is [var callee])
        {
            int sep = callee.IndexOf("::", StringComparison.Ordinal);
            int paren = sep >= 0 ? callee.IndexOf('(', sep + 2) : -1;
            string methodName = paren > sep + 2 ? callee[(sep + 2)..paren] : "";
            if (methodName.Length != 0)
            {
                var recvArg = call.Arguments.FirstOrDefault(a => a.Role == "receiver")?.Value;
                if (recvArg != null)
                {
                    string rawRecv = recvArg.Origin.Length != 0 ? recvArg.Origin : recvArg.Text;
                    string resolvedRecv = ResolveCilVectorSource(recvArg, rawRecv, locals, calls, depth + 1);
                    if (resolvedRecv.Length != 0 && resolvedRecv != "?")
                        return resolvedRecv + "." + methodName;
                }
                return methodName;
            }
        }
        return source is { Origin.Length: > 0 } ? source.Origin : origin;
    }

    static bool TryReadVectorOperand(FrameValue? value, Dictionary<ulong, (string Source, string Axis)> vectorReads, out (string Source, string Axis) operand)
    {
        operand = default;
        if (value == null) return false;
        if (value.Kind == "scalar field" && vectorReads.TryGetValue(value.Bits, out operand)) return true;
        if (value is { Kind: "scalar field", Origin.Length: > 0 }) { operand = (value.Origin, ""); return true; }
        if (value is { Kind: "parameter", Text.Length: > 0 }) { operand = (value.Text, ""); return true; }
        if (value is { Kind: "scalar", Text.Length: > 0 }) { operand = (value.Text, ""); return true; }
        return false;
    }

    static void RecordFloatThresholdCompare(Dictionary<int, FloatThresholdCompare> map, int at, ulong site, FrameValue field, FrameValue constant)
    {
        int width = constant.Text.EndsWith('f') ? 4 : 8;
        double value = width == 4 ? BitConverter.UInt32BitsToSingle((uint)constant.Bits) : BitConverter.UInt64BitsToDouble(constant.Bits);
        if (double.IsFinite(value) && value is not (0 or 1 or -1))
            map[at] = new(site, field.Bits, field.Origin, field.Text, width, constant.Bits, constant.Text);
    }

    internal sealed class ReferenceKind : ISignatureTypeProvider<bool, object?>
    {
        public static readonly ReferenceKind Instance = new();
        public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode is PrimitiveTypeCode.Object or PrimitiveTypeCode.String;
        public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => rawTypeKind == 0x12;
        public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => rawTypeKind == 0x12;
        public bool GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => rawTypeKind == 0x12;
        public bool GetSZArrayType(bool elementType) => true;
        public bool GetArrayType(bool elementType, ArrayShape shape) => true;
        public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments) => genericType;
        public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => unmodifiedType;
        public bool GetPinnedType(bool elementType) => elementType;
        public bool GetByReferenceType(bool elementType) => false;
        public bool GetPointerType(bool elementType) => false;
        public bool GetFunctionPointerType(MethodSignature<bool> signature) => false;
        public bool GetGenericMethodParameter(object? genericContext, int index) => false;
        public bool GetGenericTypeParameter(object? genericContext, int index) => false;
    }

    internal static bool TryParseIntegerOffset(FrameValue? value, out string indexOrigin, out int offset, bool includeResults = false)
    {
        indexOrigin = "";
        offset = 0;
        if (value == null) return false;
        if (value.Kind is "parameter" or "scalar field" || includeResults && value.Kind == "result")
        {
            indexOrigin = value.Origin.Length != 0 ? value.Origin : value.Text;
            return indexOrigin.Length != 0;
        }
        if (value.Kind == "expression" && (value.Text.StartsWith("add(", StringComparison.Ordinal) || value.Text.StartsWith("sub(", StringComparison.Ordinal)) && value.Text.EndsWith(')'))
        {
            bool sub = value.Text.StartsWith("sub(", StringComparison.Ordinal);
            string inner = value.Text[4..^1];
            int comma = inner.IndexOf(',');
            if (comma <= 0 || inner.IndexOf(',', comma + 1) >= 0) return false;
            string lhs = inner[..comma], rhs = inner[(comma + 1)..];
            bool IsSimpleIndexOrigin(string s) => includeResults && s.StartsWith("call:", StringComparison.Ordinal) || s.StartsWith("arg", StringComparison.Ordinal) || s.StartsWith("this.", StringComparison.Ordinal) || s.StartsWith("static.", StringComparison.Ordinal);
            if (rhs == "1" && IsSimpleIndexOrigin(lhs)) { indexOrigin = lhs; offset = sub ? -1 : 1; return true; }
            if (!sub && lhs == "1" && IsSimpleIndexOrigin(rhs)) { indexOrigin = rhs; offset = 1; return true; }
        }
        return false;
    }

    static bool TrackedNullOrigin(string? origin) =>
        origin is { Length: > 0 } && (origin.StartsWith("arg", StringComparison.Ordinal) || origin.StartsWith("this.", StringComparison.Ordinal));

    static NullBranch? DetectNullBranch(string shortOp, List<FrameValue?> stack, Dictionary<int, CallSite> calls, HashSet<string> referenceOrigins, ulong site, ulong target, ulong next)
    {
        bool IsNullReferenceOrigin(string? origin) => TrackedNullOrigin(origin) && referenceOrigins.Contains(origin!);
        if (shortOp is "beq" or "bne.un" && stack.Count >= 2)
        {
            var a = stack[^2]; var b = stack[^1];
            string? origin = a?.Kind == "null" && b?.Kind == "receiver" ? b.Origin : b?.Kind == "null" && a?.Kind == "receiver" ? a.Origin : null;
            if (!IsNullReferenceOrigin(origin)) return null;
            return shortOp == "beq" ? new(site, origin!, target, next) : new(site, origin!, next, target);
        }
        if (shortOp is not ("brfalse" or "brtrue") || stack.Count < 1) return null;
        var top = stack[^1];
        if (top is { Kind: "receiver" } && IsNullReferenceOrigin(top.Origin))
            return shortOp == "brfalse" ? new(site, top.Origin, target, next) : new(site, top.Origin, next, target);
        if (top is { Kind: "expression", Text: var expr })
        {
            bool isEq = expr.StartsWith("ceq(", StringComparison.Ordinal);
            bool isNe = !isEq && expr.StartsWith("cgt.un(", StringComparison.Ordinal);
            if ((isEq || isNe) && expr.EndsWith(')'))
            {
                string inner = expr[(isEq ? 4 : 7)..^1];
                int comma = inner.IndexOf(',');
                if (comma > 0 && inner.IndexOf(',', comma + 1) < 0)
                {
                    string lhs = inner[..comma], rhs = inner[(comma + 1)..];
                    string? origin = lhs == "null" ? rhs : rhs == "null" ? lhs : null;
                    if (IsNullReferenceOrigin(origin))
                    {
                        bool branchOnNull = isEq ? shortOp == "brtrue" : shortOp == "brfalse";
                        return branchOnNull ? new(site, origin!, target, next) : new(site, origin!, next, target);
                    }
                }
            }
        }
        if (top is { Kind: "result" } && top.Origin.StartsWith("call:", StringComparison.Ordinal) &&
            int.TryParse(top.Origin.AsSpan(5), out int callAt) && calls.TryGetValue(callAt, out var call) && call.Candidates is [var callee])
        {
            bool isEq = callee.EndsWith("!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal);
            bool isNe = callee.EndsWith("!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal);
            bool isImplicit = callee.EndsWith("!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean", StringComparison.Ordinal);
            string? origin = null;
            if ((isEq || isNe) && call.Arguments is [var first, var second])
                origin = first.Value?.Kind == "null" && second.Value?.Kind == "receiver" ? second.Value.Origin
                    : second.Value?.Kind == "null" && first.Value?.Kind == "receiver" ? first.Value.Origin : null;
            else if (isImplicit && call.Arguments is [{ Value: { Kind: "receiver" } recv }])
                origin = recv.Origin;
            if (IsNullReferenceOrigin(origin))
            {
                bool branchOnNull = isEq ? shortOp == "brtrue" : shortOp == "brfalse";
                return branchOnNull ? new(site, origin!, target, next, true) : new(site, origin!, next, target, true);
            }
        }
        return null;
    }

    static bool CanMutateStructReceiver(string callee)
    {
        int bang = callee.IndexOf('!');
        int sep = callee.IndexOf("::", StringComparison.Ordinal);
        if (bang < 0 || sep <= bang) return true;
        int paren = callee.IndexOf('(', sep + 2);
        string name = paren > sep + 2 ? callee[(sep + 2)..paren] : callee[(sep + 2)..];
        if (name == ".ctor") return true;
        string owner = callee[(bang + 1)..sep];
        if (owner is "System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or
            "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or
            "System.Double" or "System.Char" or "System.Decimal" or "System.IntPtr" or "System.UIntPtr" or
            "System.Enum" or "System.Object" or "System.ValueType")
            return false;
        return name is not ("ToString" or "GetHashCode" or "Equals" or "CompareTo" or "GetType" or "HasFlag") &&
               !name.StartsWith("get_", StringComparison.Ordinal);
    }

    static string? CilRmwDirection(bool isAdd, string fieldType, FrameValue other)
    {
        if (other.Kind == "expression" &&
            (other.Text.StartsWith("neg(", StringComparison.Ordinal) ||
             other.Text.StartsWith("sub(", StringComparison.Ordinal) ||
             other.Text.Contains(",-", StringComparison.Ordinal) ||
             other.Text.Contains("(-", StringComparison.Ordinal)))
            return null;
        if (other.Kind == "integer")
        {
            int width = Slice.RmwIntegerWidth(fieldType);
            return Slice.NormalizeSignedDelta(other.Bits, width != 0 ? width : 8, isAdd);
        }
        if (other.Kind == "scalar")
        {
            double d = other.Text.EndsWith('f')
                ? BitConverter.UInt32BitsToSingle((uint)other.Bits)
                : BitConverter.UInt64BitsToDouble(other.Bits);
            if (double.IsNaN(d) || d == 0.0) return null;
            return (d > 0) == isAdd ? "add" : "sub";
        }
        return isAdd ? "add" : "sub";
    }
}
