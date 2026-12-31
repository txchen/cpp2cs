using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Cpp2Cs;

sealed record ValueCodec(Func<CaseValue, object?> Decode, Func<object?, CaseValue> Encode)
{
    static ValueCodec Create<T>(ValueLayout layout) where T : struct
    {
        if (Unsafe.SizeOf<T>() != layout.Size || RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new InvalidDataException("unknown_layout");
        CaseValue Encode(object? value)
        {
            Span<byte> bytes = stackalloc byte[layout.Size];
            MemoryMarshal.Write(bytes, (T)value!);
            return new(layout.Clean(bytes));
        }
        return new(v => MemoryMarshal.Read<T>(v.Data), Encode);
    }

    static readonly ValueCodec Empty = new(_ => null, _ => new([]));

    public static ValueCodec Bind(Type type, ValueLayout layout, bool classify)
    {
        if (type.FullName != layout.Name || type.IsByRefLike ||
            (layout.Image != null && type.Assembly.GetName().Name != Path.GetFileNameWithoutExtension(layout.Image)))
            throw new InvalidDataException("unknown_layout");
        if (layout.Code == 1) return Empty;
        if (layout.Code == 14 && type == typeof(string))
            return new(v => v.IsNull ? null : v.AsString(), o => o == null ? CaseValue.Null : CaseValue.Text((string)o));
        if (layout.Element is { } element && type.IsArray &&
            (layout.Rank > 1 ? type.GetArrayRank() == layout.Rank : type.IsSZArray))
        {
            var itemType = type.GetElementType()!;
            var codec = Bind(itemType, element, classify);
            object? Decode(CaseValue value)
            {
                if (value.IsNull) return null;
                var items = value.Items!;
                var array = Array.CreateInstance(itemType, value.Shape ?? [items.Length]);
                for (int i = 0; i < items.Length; i++) array.SetValue(codec.Decode(items[i]), value.Indices(i));
                return array;
            }
            CaseValue Encode(object? value)
            {
                if (value == null) return CaseValue.Null;
                var array = (Array)value;
                if (array.Length > 65536 || array.GetType() != type) throw new InvalidOperationException("Unsupported managed array.");
                int[]? shape = null;
                if (layout.Rank > 1)
                {
                    shape = new int[layout.Rank];
                    for (int i = 0; i < shape.Length; i++)
                    {
                        if (array.GetLowerBound(i) != 0) throw new InvalidOperationException("Nonzero array lower bound.");
                        shape[i] = array.GetLength(i);
                        if (shape[i] > 65536) throw new InvalidOperationException("Unsupported managed array dimension.");
                    }
                }
                return new([], array.Cast<object?>().Select(codec.Encode).ToArray(), Shape: shape);
            }
            return new(Decode, Encode);
        }
        if (type.TypeInitializer != null && layout.Image != null) throw new InvalidDataException("global_access");
        if (layout.Composite || layout.Code == 0x12)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            if (layout.Composite ? !type.IsValueType || type.IsAutoLayout || type.IsEnum :
                type.BaseType != typeof(object) || type.IsAbstract || type.IsValueType ||
                type.GetMethod("Finalize", instance, Type.EmptyTypes)?.DeclaringType != typeof(object) ||
                type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Any(f => !f.IsLiteral))
                throw new InvalidDataException("unknown_layout");
            var fields = type.GetFields(instance);
            if (fields.Length != layout.Fields.Length) throw new InvalidDataException("unknown_layout");
            var members = layout.Fields.Select(field =>
            {
                var actual = fields.SingleOrDefault(f => f.Name == field.Name);
                if (actual == null || actual.Attributes.HasFlag(FieldAttributes.HasFieldMarshal) ||
                    layout.Composite && Marshal.OffsetOf(type, field.Name) != field.Offset)
                    throw new InvalidDataException("unknown_layout");
                return (Field: actual, Codec: Bind(actual.FieldType, field.Layout, classify));
            }).ToArray();
            if (layout.Code == 0x12)
            {
                object? Decode(CaseValue value)
                {
                    if (value.IsNull) return null;
                    var obj = RuntimeHelpers.GetUninitializedObject(type);
                    for (int i = 0; i < members.Length; i++)
                        members[i].Field.SetValue(obj, members[i].Codec.Decode(value.Items![i]));
                    return obj;
                }
                CaseValue Encode(object? value)
                {
                    if (value == null) return CaseValue.Null;
                    if (value.GetType() != type) throw new InvalidOperationException("Unexpected managed object type.");
                    return new([], members.Select(m => m.Codec.Encode(m.Field.GetValue(value))).ToArray());
                }
                return new(Decode, Encode);
            }
            if (Marshal.SizeOf(type) != layout.Size) throw new InvalidDataException("unknown_layout");
        }
        else if (!type.IsValueType || (layout.Image == null ? type.Assembly != typeof(int).Assembly :
            !type.IsEnum || (int)Type.GetTypeCode(Enum.GetUnderlyingType(type)) != layout.Code + 1))
            throw new InvalidDataException("unknown_layout");
        if (classify) return Empty;
        var factory = typeof(ValueCodec).GetMethod(nameof(Create), BindingFlags.NonPublic | BindingFlags.Static)!;
        return (ValueCodec)factory.MakeGenericMethod(type).Invoke(null, [layout])!;
    }
}

record ManagedMethod(MethodInfo Method, ValueCodec[] Inputs, ValueCodec Result)
{
    public Observation Run(CaseValue[] data, Leaf leaf)
    {
        object?[] values = data.Select((v, i) => Inputs[i].Decode(v)).ToArray();
        var args = leaf.Instance ? values[1..] : values;
        var result = Result.Encode(Method.Invoke(leaf.Instance ? values[0] : null, args));
        if (leaf.Instance) args.CopyTo(values, 1);
        return new(result, values.Select((v, i) => leaf.Inputs[i].Mutable ? Inputs[i].Encode(v) : data[i]).ToArray());
    }
}
