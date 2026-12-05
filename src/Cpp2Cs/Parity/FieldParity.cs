using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class FieldParity
{
    public static Finding[] Compare(MethodContract contract, ulong imageBase, PEReader pe, int token)
    {
        if (!contract.CompleteExtent || contract.OpaqueHandler || contract.Blocks.Length != 1) return [];
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff));
        if (method.RelativeVirtualAddress == 0) return [];
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        if (body.ExceptionRegions.Length != 0) return [];
        var il = body.GetILReader();
        Dictionary<string, List<double>> stores = [];
        while (il.RemainingBytes > 1)
        {
            if (il.ReadByte() != (byte)ILOpCode.Ldarg_0 || il.RemainingBytes < 5) return [];
            var op = (ILOpCode)il.ReadByte();
            if (op == ILOpCode.Call && reader.StringComparer.Equals(method.Name, ".ctor"))
            {
                var target = new CallNames(reader).Method(MetadataTokens.EntityHandle(il.ReadInt32()));
                if (target == null || !target.EndsWith("!System.Object::.ctor()->System.Void", StringComparison.Ordinal)) return [];
                continue;
            }
            if (il.RemainingBytes < 5) return [];
            double? value = op switch
            {
                >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8 => (int)op - (int)ILOpCode.Ldc_i4_0,
                ILOpCode.Ldc_i4_s when il.RemainingBytes >= 6 => il.ReadSByte(),
                ILOpCode.Ldc_i4 when il.RemainingBytes >= 9 => il.ReadInt32(),
                ILOpCode.Ldc_r4 when il.RemainingBytes >= 9 => il.ReadSingle(),
                ILOpCode.Ldc_r8 when il.RemainingBytes >= 13 => il.ReadDouble(),
                _ => null
            };
            if (value == null || il.ReadByte() != (byte)ILOpCode.Stfld) return [];
            var handle = MetadataTokens.EntityHandle(il.ReadInt32());
            if (handle.Kind != HandleKind.FieldDefinition) return [];
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
            if (field.GetDeclaringType() != method.GetDeclaringType()) return [];
            string name = reader.GetString(field.Name);
            if (!stores.TryGetValue(name, out var list)) stores.Add(name, list = []);
            list.Add(value.Value);
        }
        if (il.RemainingBytes != 1 || il.ReadByte() != (byte)ILOpCode.Ret) return [];
        List<Finding> findings = [];
        foreach (var group in contract.Fields.Where(f => f.Receiver == "this" && f.Access == Iced.Intel.OpAccess.Write).GroupBy(f => f.Field))
        {
            var actual = stores.GetValueOrDefault(group.Key) ?? [];
            var expected = group.OrderBy(f => f.Site).ToArray();
            if (expected.Length != actual.Count && actual.Count != 0) continue;
            for (int n = 0; n < expected.Length; n++)
            {
                var field = expected[n];
                if (field.Value == null) continue;
                double before;
                string code;
                if (field.Type == "System.Boolean" && bool.TryParse(field.Value, out bool flag)) { before = flag ? 1 : 0; code = "BOOL_FIELD_WRITE_MISMATCH"; }
                else if (field.Type is "System.Single" or "System.Double" && double.TryParse(field.Value.TrimEnd('f', 'd'), NumberStyles.Float, CultureInfo.InvariantCulture, out before)) code = "FLOAT_FIELD_WRITE_MISMATCH";
                else if (int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer)) { before = integer; code = "INT_FIELD_WRITE_MISMATCH"; }
                else continue;
                if (actual.Count == 0 && before == 0) continue;
                if (actual.Count != 0 && (before.Equals(actual[n]) || code == "FLOAT_FIELD_WRITE_MISMATCH" && Math.Abs(before - actual[n]) <= 0.001)) continue;
                string after = actual.Count == 0 ? "absent" : Managed.Number(actual[n]);
                findings.Add(new(code, "HIGH", $"0x{field.Site - imageBase:X8}", field.Value, after, Reports.Digest(new[] { contract.Key, code, field.Field, n.ToString(CultureInfo.InvariantCulture), field.Value, after }), false));
            }
        }
        return findings.ToArray();
    }
}
