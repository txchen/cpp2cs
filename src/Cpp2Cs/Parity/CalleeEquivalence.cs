using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Cpp2Cs;

static class CalleeEquivalence
{
    public static string NormalizeBcl(string name)
    {
        if (name.StartsWith("netstandard.dll!System.", StringComparison.Ordinal)) return "mscorlib.dll!" + name[16..];
        if (name.StartsWith("System.Core.dll!System.", StringComparison.Ordinal)) return "mscorlib.dll!" + name[16..];
        if (name.StartsWith("System.IO.FileSystem.dll!System.", StringComparison.Ordinal)) return "mscorlib.dll!" + name[25..];
        if (name.StartsWith("System.Private.CoreLib.dll!System.", StringComparison.Ordinal)) return "mscorlib.dll!" + name[27..];
        if (name.StartsWith("System.Runtime.dll!System.", StringComparison.Ordinal)) return "mscorlib.dll!" + name[19..];
        return name;
    }

    internal static bool CanCompareTailMergeCalls(MethodContract original, MethodContract candidate, Func<string, string, bool>? sameVirtualSlot)
    {
        if (candidate.Calls.Any(c => c.Candidates.Length != 1)) return false;

        var nativeCalls = original.Calls.Where(c => c.Candidates.Length == 1).Select(c => CallSite.Signature(c.Candidates[0])).ToHashSet(StringComparer.Ordinal);
        var managedCalls = candidate.Calls.Select(c => CallSite.Signature(c.Candidates[0])).ToHashSet(StringComparer.Ordinal);
        string candidatePrefix = candidate.Identity.Image + "!";
        return managedCalls.All(callee => !callee.StartsWith(candidatePrefix, StringComparison.Ordinal) ||
            nativeCalls.Any(n => n == callee || sameVirtualSlot?.Invoke(n, callee) == true));
    }

    public static void AddConstrainedCalls(CilBody decoded, MetadataReader reader, CallNames names, HashSet<string> calls)
    {
        var instructions = decoded.Instructions;
        for (int n = 1; n < instructions.Length; n++)
        {
            if (instructions[n - 1].Op != OpCodes.Constrained || instructions[n].Op != OpCodes.Callvirt)
                continue;
            if (names.Method(instructions[n].Member) is not { } rawCallee)
                continue;
            string? suffix = NormalizeBcl(rawCallee) switch
            {
                "mscorlib.dll!System.Object::ToString()->System.String" => "::ToString()->System.String",
                "mscorlib.dll!System.Object::GetHashCode()->System.Int32" => "::GetHashCode()->System.Int32",
                "mscorlib.dll!System.Object::Equals(System.Object)->System.Boolean" => "::Equals(System.Object)->System.Boolean",
                _ => null
            };
            if (suffix == null) continue;
            var typeHandle = instructions[n - 1].Member;
            string typeName = names.Owner(typeHandle);
            if (typeName == "?" || typeName.StartsWith('!')) continue;
            var unwrapped = names.TypeInstance(typeHandle).Type;
            string image = names.TypeImage(typeHandle);
            if (unwrapped.Kind == HandleKind.TypeSpecification)
            {
                string uninstantiated = StripGenericArguments(typeName);
                if (IsPrimitiveSystemValueType(uninstantiated))
                {
                    image = "mscorlib.dll";
                    calls.Add($"mscorlib.dll!System.ValueType{suffix}");
                }
                else if (TryResolveTypeHandle(reader, names, uninstantiated, out var resolved))
                {
                    unwrapped = resolved;
                    image = names.TypeImage(resolved);
                }
            }
            calls.Add(ParentingCall.Normalize($"{image}!{typeName}{suffix}"));

            if (unwrapped.Kind == HandleKind.TypeDefinition)
            {
                var td = reader.GetTypeDefinition((TypeDefinitionHandle)unwrapped);
                if (!td.BaseType.IsNil)
                {
                    string baseType = names.Owner(td.BaseType);
                    if (baseType is "System.Enum" or "System.ValueType")
                        calls.Add($"mscorlib.dll!{baseType}{suffix}");
                }
            }
            else if (unwrapped.Kind == HandleKind.TypeReference)
            {
                calls.Add($"mscorlib.dll!System.Enum{suffix}");
                calls.Add($"mscorlib.dll!System.ValueType{suffix}");
            }
        }
    }

    public static bool HasEmptyArrayAllocation(CilBody decoded)
    {
        var instructions = decoded.Instructions;
        for (int n = 1; n < instructions.Length; n++)
        {
            if (instructions[n].Op != OpCodes.Newarr) continue;
            var prev = instructions[n - 1];
            if (prev.Op == OpCodes.Ldc_I4_0 || (prev.Op == OpCodes.Ldc_I4 || prev.Op == OpCodes.Ldc_I4_S) && prev.Bits == 0)
                return true;
        }
        return false;
    }

    public static bool Matches(string expected, string expectedBcl, IReadOnlySet<string> candidateCalls, bool hasEmptyArrayAlloc = false)
    {
        if ((TryGetAsyncMoveNextKey(expected, out string? asyncKey) || TryGetAsyncBuilderStartKey(expected, out asyncKey)) &&
            candidateCalls.Any(c => TryGetAsyncBuilderStartKey(c, out string? candidateKey) && candidateKey == asyncKey))
            return true;

        if (TryGetAnonymousTypeCtorKey(expected, out string? anonKey) &&
            candidateCalls.Any(c => TryGetAnonymousTypeCtorKey(c, out string? candidateKey) && candidateKey == anonKey))
            return true;

        if (TryGetClosureCtorKey(expected, out string? closureKey) &&
            candidateCalls.Any(c => TryGetClosureCtorKey(c, out string? candidateKey) && candidateKey == closureKey))
            return true;

        if (IsArrayClear(expectedBcl) && candidateCalls.Any(IsArrayBackedCollectionClear))
            return true;

        if (IsSystemThrowHelper(expectedBcl) && candidateCalls.Any(IsThrowHelperSourceCall))
            return true;

        if (hasEmptyArrayAlloc && IsArrayEmpty(expectedBcl))
            return true;

        if (IsUnityObjectNullOp(expected) && candidateCalls.Any(IsUnityObjectNullOp))
            return true;

        if (TryGetUnityInternalMathType(expected, out string? mathType) &&
            candidateCalls.Any(c => IsPublicUnityMathCall(c, mathType)))
            return true;

        if (IsProfilerCreateMarker(expected) && candidateCalls.Any(IsProfilerMarkerCtor))
            return true;

        return false;
    }

    internal static bool IsAwaitableStart(string callee) =>
        TrySplitCallee(callee, out var image, out var type, out var name) &&
        image is "UnityEngine.CoreModule.dll" or "UnityEngine.dll" &&
        (type.SequenceEqual("UnityEngine.AwaitableAsyncMethodBuilder") ||
         type.StartsWith("UnityEngine.AwaitableAsyncMethodBuilder`1<", StringComparison.Ordinal)) &&
        name.SequenceEqual("Start") && callee.EndsWith("&)->System.Void", StringComparison.Ordinal);

    internal static bool IsAwaitableStartEffect(string callee) =>
        NormalizeBcl(callee) is "mscorlib.dll!System.Threading.Thread::get_CurrentThread()->System.Threading.Thread" or
            "System.Threading.Thread.dll!System.Threading.Thread::get_CurrentThread()->System.Threading.Thread" ||
        TrySplitCallee(callee, out var image, out var type, out var name) &&
        image is "UnityEngine.CoreModule.dll" or "UnityEngine.dll" &&
        type.SequenceEqual("UnityEngine.Awaitable") && name.SequenceEqual("set_CompletionThreadAffinity");

    static bool TryGetAsyncBuilderStartKey(string callee, out string? key)
    {
        key = null;
        if (!TrySplitCallee(callee, out _, out var type, out var methodName))
            return false;
        if (!methodName.SequenceEqual("Start"))
            return false;
        var segment = LastTopLevelTypeSegment(type);
        int gen = segment.IndexOfAny('`', '<');
        if (gen >= 0) segment = segment[..gen];
        if (!segment.StartsWith("Async", StringComparison.Ordinal) ||
            !segment.EndsWith("MethodBuilder", StringComparison.Ordinal))
            return false;

        int startGen = callee.IndexOf("::Start<", StringComparison.Ordinal);
        if (startGen < 0) return false;
        int paren = callee.IndexOf('(', startGen + 8);
        if (paren <= startGen + 8 || callee[paren - 1] != '>')
            return false;
        var stateMachineType = callee.AsSpan(startGen + 8, paren - 1 - (startGen + 8));
        return TryParseStateMachineKey(stateMachineType, out key);
    }

    static bool TryGetAsyncMoveNextKey(string callee, out string? key)
    {
        key = null;
        if (!callee.EndsWith("::MoveNext()->System.Void", StringComparison.Ordinal))
            return false;
        if (!TrySplitCallee(callee, out _, out var type, out _))
            return false;
        return TryParseStateMachineKey(type, out key);
    }

    static bool TryParseStateMachineKey(ReadOnlySpan<char> stateMachineType, out string? key)
    {
        key = null;
        var segment = LastTopLevelTypeSegment(stateMachineType);
        if (!segment.StartsWith("<", StringComparison.Ordinal))
            return false;

        int depth = 0;
        int closeIdx = -1;
        for (int i = 0; i < segment.Length; i++)
        {
            if (segment[i] == '<') depth++;
            else if (segment[i] == '>' && --depth == 0)
            {
                closeIdx = i;
                break;
            }
        }
        if (closeIdx <= 1 || closeIdx + 1 >= segment.Length || segment[closeIdx + 1] != 'd')
            return false;
        var tail = segment[(closeIdx + 2)..];
        if (tail.Length != 0 && !tail.StartsWith("__", StringComparison.Ordinal) && tail[0] is not ('`' or '<'))
            return false;

        var stem = segment[1..closeIdx];
        int pipe = stem.IndexOf('|');
        if (pipe >= 0) stem = stem[..pipe];
        else
        {
            int lambda = stem.IndexOf(">b__", StringComparison.Ordinal);
            if (lambda >= 0) stem = stem[..(lambda + 4)];
        }
        if (stem.Length == 0) return false;

        var enclosing = stateMachineType[..(stateMachineType.Length - segment.Length)];
        if (enclosing.Length > 0 && enclosing[^1] is '+' or '.')
            enclosing = enclosing[..^1];
        string normalizedEnclosing = NormalizeEnclosingType(enclosing);
        key = $"{normalizedEnclosing}::{stem}";
        return true;
    }

    static string NormalizeEnclosingType(ReadOnlySpan<char> enclosing)
    {
        var sb = new System.Text.StringBuilder(enclosing.Length);
        int depth = 0;
        for (int i = 0; i < enclosing.Length; i++)
        {
            char c = enclosing[i];
            if (depth == 0 && c == '<' && i > 0 && enclosing[i - 1] is not ('+' or '.') && (i + 1 >= enclosing.Length || enclosing[i + 1] != '>'))
                depth = 1;
            else if (depth > 0 && c == '<') depth++;
            else if (depth > 0 && c == '>') depth--;
            else if (depth == 0) sb.Append(c);
        }
        string result = sb.ToString();
        int displayIdx = result.IndexOf("<>c__DisplayClass", StringComparison.Ordinal);
        if (displayIdx >= 0)
            result = result[..(displayIdx + "<>c__DisplayClass".Length)];
        return result;
    }

    static bool TryGetAnonymousTypeCtorKey(string callee, out string? key)
    {
        key = null;
        if (!TrySplitCallee(callee, out var image, out var type, out var methodName) || !methodName.SequenceEqual(".ctor"))
            return false;
        var segment = LastTopLevelTypeSegment(type);
        if (!segment.StartsWith("<>f__AnonymousType", StringComparison.Ordinal))
            return false;

        int tick = segment.IndexOf('`');
        ReadOnlySpan<char> arity = "0";
        if (tick >= 0)
        {
            var afterTick = segment[(tick + 1)..];
            int gen = afterTick.IndexOf('<');
            arity = gen >= 0 ? afterTick[..gen] : afterTick;
        }
        int ctorParen = callee.IndexOf("::.ctor(", StringComparison.Ordinal);
        int arrow = ctorParen >= 0 ? callee.IndexOf(")->", ctorParen + 8, StringComparison.Ordinal) : -1;
        if (arrow < 0) return false;
        var paramList = callee.AsSpan(ctorParen + 8, arrow - (ctorParen + 8));
        if (paramList.Contains('!')) return false;

        key = $"{image}!`{arity}({paramList})";
        return true;
    }

    static bool TryGetClosureCtorKey(string callee, out string? key)
    {
        key = null;
        if (!TrySplitCallee(callee, out var image, out var type, out var methodName) || !methodName.SequenceEqual(".ctor"))
            return false;
        var segment = LastTopLevelTypeSegment(type);
        var enclosing = type[..(type.Length - segment.Length)];
        if (segment.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
        {
            key = $"{image}!{enclosing}<>c__DisplayClass";
            return true;
        }
        if (segment.SequenceEqual("<>c") || segment.StartsWith("<>c`", StringComparison.Ordinal))
        {
            key = $"{image}!{enclosing}<>c";
            return true;
        }
        return false;
    }

    static bool IsArrayClear(string bclCallee) =>
        bclCallee.StartsWith("mscorlib.dll!System.Array::Clear(", StringComparison.Ordinal);

    static bool IsSystemThrowHelper(string bclCallee) =>
        bclCallee.StartsWith("mscorlib.dll!System.ThrowHelper::", StringComparison.Ordinal);

    static bool IsThrowHelperSourceCall(string callee)
    {
        string bcl = NormalizeBcl(callee);
        if (!TrySplitCallee(bcl, out var image, out var type, out _))
            return false;
        if (!image.SequenceEqual("mscorlib.dll"))
            return false;
        return type.StartsWith("System.Collections.", StringComparison.Ordinal)
            || type.SequenceEqual("System.Array")
            || type.SequenceEqual("System.String")
            || type.SequenceEqual("System.Buffer")
            || type.StartsWith("System.Span`1<", StringComparison.Ordinal)
            || type.StartsWith("System.ReadOnlySpan`1<", StringComparison.Ordinal)
            || type.StartsWith("System.Memory`1<", StringComparison.Ordinal)
            || type.StartsWith("System.ReadOnlyMemory`1<", StringComparison.Ordinal)
            || type.SequenceEqual("System.MemoryExtensions");
    }

    static bool IsArrayEmpty(string bclCallee) =>
        bclCallee.StartsWith("mscorlib.dll!System.Array::Empty<", StringComparison.Ordinal)
        || bclCallee.StartsWith("mscorlib.dll!System.Array::Empty(", StringComparison.Ordinal);

    static bool IsArrayBackedCollectionClear(string callee)
    {
        if (!callee.EndsWith("::Clear()->System.Void", StringComparison.Ordinal))
            return false;
        if (!TrySplitCallee(callee, out _, out var type, out _))
            return false;
        return type.StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal)
            || type.StartsWith("System.Collections.Generic.Queue`1<", StringComparison.Ordinal)
            || type.StartsWith("System.Collections.Generic.Stack`1<", StringComparison.Ordinal)
            || type.StartsWith("System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal);
    }

    static bool IsUnityObjectNullOp(string callee) =>
        callee.EndsWith("!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal)
        || callee.EndsWith("!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal)
        || callee.EndsWith("!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean", StringComparison.Ordinal);

    static bool TryGetUnityInternalMathType(string callee, out string? mathType)
    {
        mathType = null;
        if (!TrySplitCallee(callee, out _, out var type, out var methodName))
            return false;
        if (!methodName.StartsWith("Internal_", StringComparison.Ordinal))
            return false;
        if (type.SequenceEqual("UnityEngine.Quaternion"))
        {
            mathType = "UnityEngine.Quaternion";
            return true;
        }
        if (type.SequenceEqual("UnityEngine.Matrix4x4"))
        {
            mathType = "UnityEngine.Matrix4x4";
            return true;
        }
        return false;
    }

    static bool IsPublicUnityMathCall(string callee, string? mathType)
    {
        if (mathType == null || !TrySplitCallee(callee, out _, out var type, out var methodName))
            return false;
        return type.SequenceEqual(mathType)
            && !methodName.StartsWith("Internal_", StringComparison.Ordinal)
            && !methodName.StartsWith("op_", StringComparison.Ordinal)
            && !methodName.SequenceEqual(".ctor")
            && !methodName.SequenceEqual(".cctor")
            && !methodName.SequenceEqual("get_identity")
            && !methodName.SequenceEqual("get_zero")
            && !methodName.SequenceEqual("get_Item")
            && !methodName.SequenceEqual("set_Item")
            && !methodName.SequenceEqual("Equals")
            && !methodName.SequenceEqual("GetHashCode")
            && !methodName.SequenceEqual("ToString");
    }

    static bool IsUnityProfilerAssembly(ReadOnlySpan<char> image) =>
        image.SequenceEqual("UnityEngine.CoreModule.dll") ||
        image.SequenceEqual("UnityEngine.dll") ||
        image.SequenceEqual("Unity.Profiling.Core.dll");

    static bool IsProfilerCreateMarker(string callee) =>
        TrySplitCallee(callee, out var image, out var type, out var methodName) &&
        IsUnityProfilerAssembly(image) &&
        type.SequenceEqual("Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility") &&
        methodName.SequenceEqual("CreateMarker");

    static bool IsProfilerMarkerCtor(string callee)
    {
        if (!TrySplitCallee(callee, out var image, out var type, out var methodName) ||
            !IsUnityProfilerAssembly(image) ||
            !type.SequenceEqual("Unity.Profiling.ProfilerMarker") ||
            !methodName.SequenceEqual(".ctor"))
            return false;
        return callee.EndsWith("::.ctor(System.String)->System.Void", StringComparison.Ordinal) ||
            callee.EndsWith("::.ctor(Unity.Profiling.ProfilerCategory,System.String)->System.Void", StringComparison.Ordinal);
    }

    static bool TrySplitCallee(string callee, out ReadOnlySpan<char> image, out ReadOnlySpan<char> type, out ReadOnlySpan<char> methodName)
    {
        image = default;
        type = default;
        methodName = default;
        int bang = callee.IndexOf('!');
        if (bang <= 0) return false;
        int sep = callee.IndexOf("::", bang + 1, StringComparison.Ordinal);
        if (sep <= bang + 1) return false;
        int paren = callee.IndexOf('(', sep + 2);
        if (paren <= sep + 2) return false;
        image = callee.AsSpan(0, bang);
        type = callee.AsSpan(bang + 1, sep - bang - 1);
        var rawMethod = callee.AsSpan(sep + 2, paren - sep - 2);
        int gen = rawMethod.IndexOf('<');
        methodName = gen >= 0 ? rawMethod[..gen] : rawMethod;
        return methodName.Length != 0;
    }

    static ReadOnlySpan<char> LastTopLevelTypeSegment(ReadOnlySpan<char> type)
    {
        int depth = 0;
        int lastSep = -1;
        for (int i = 0; i < type.Length; i++)
        {
            char c = type[i];
            if (c == '<') depth++;
            else if (c == '>' && depth > 0) depth--;
            else if (depth == 0 && c is '.' or '+') lastSep = i;
        }
        return lastSep >= 0 ? type[(lastSep + 1)..] : type;
    }

    static string StripGenericArguments(string typeName)
    {
        int lt = typeName.IndexOf('<');
        return lt >= 0 ? typeName[..lt] : typeName;
    }

    static bool IsPrimitiveSystemValueType(string typeName) => typeName is
        "System.Boolean" or "System.Byte" or "System.SByte" or
        "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or
        "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or
        "System.Char" or "System.IntPtr" or "System.UIntPtr" or "System.Decimal" or
        "System.Guid" or "System.DateTime" or "System.TimeSpan";

    static bool TryResolveTypeHandle(MetadataReader reader, CallNames names, string typeName, out EntityHandle handle)
    {
        foreach (var td in reader.TypeDefinitions)
        {
            if (names.GetTypeFromDefinition(reader, td, 0) == typeName)
            {
                handle = td;
                return true;
            }
        }
        foreach (var tr in reader.TypeReferences)
        {
            if (names.GetTypeFromReference(reader, tr, 0) == typeName)
            {
                handle = tr;
                return true;
            }
        }
        handle = default;
        return false;
    }
}
