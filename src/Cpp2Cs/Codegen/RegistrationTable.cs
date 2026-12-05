using System.Globalization;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

record TableMethod(IMethodSymbol Symbol, string Signature);
record TableValue(string Kind, string Text, INamedTypeSymbol? Type = null, TableMethod? Function = null, string? Key = null);
record RegistrationTable(string Body, RegistrationEntry[] Entries)
{
    public static RegistrationTable? Prove(Instruction[] operations, ulong allocator, Func<ulong, TableMethod?> methodAt, Func<ulong, Usage?> usageAt, Func<string, INamedTypeSymbol?> typeNamed, Func<INamedTypeSymbol, ulong, IFieldSymbol?> fieldAt, INamedTypeSymbol? ownerType = null, ulong? storageOffset = null, Func<INamedTypeSymbol, ulong, IFieldSymbol?>? staticFieldAt = null)
    {
        if (operations is not [.., { Code: Code.Retnq }] || operations.Length > 16384) return null;
        List<string> source = [];
        List<RegistrationEntry> entries = [];
        Dictionary<Register, TableValue> registers = [];
        Dictionary<int, TableValue> locals = [];
        Dictionary<string, (string Method,string Receiver)> delegates = [];
        Dictionary<string,SortedDictionary<string,int>> captures = [];
        HashSet<string> initialized = [];
        TableValue? pending = null;
        int stack = 0, allocated = 0, staticWrites = 0;
        Register[] args = [Register.RCX, Register.RDX, Register.R8, Register.R9];
        bool Volatile(Register r) => r is Register.RAX or Register.RCX or Register.RDX or Register.R8 or Register.R9 or Register.R10 or Register.R11;
        bool Same(ITypeSymbol? a, ITypeSymbol? b) => SymbolEqualityComparer.Default.Equals(a, b);
        TableValue? Value(Register r) => registers.GetValueOrDefault(r.GetFullRegister());
        foreach (var op in operations[..^1])
        {
            if (op.SegmentPrefix != Register.None) return null;
            if (op.Op0Register == Register.RSP && op.Mnemonic is Mnemonic.Add or Mnemonic.Sub && op.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                long size = unchecked((long)op.GetImmediate(1));
                if (size < 40 || size > 4096 || size % 16 != 8) return null;
                if (op.Mnemonic == Mnemonic.Sub && stack == 0) stack = (int)size;
                else if (op.Mnemonic == Mnemonic.Add && size == stack) { stack = 0; locals.Clear(); }
                else return null;
                continue;
            }
            if (op.FlowControl == FlowControl.Call)
            {
                if (stack == 0) return null;
                if (allocator != 0 && op.NearBranchTarget == allocator)
                {
                    if (pending != null || Value(Register.RCX) is not { Kind: "type", Type: { } type }) return null;
                    pending = new("object", "_recovered" + allocated++, type);
                    registers.Clear(); registers.Add(Register.RAX, pending);
                    continue;
                }
                if (methodAt(op.NearBranchTarget) is not { } callee) return null;
                var method = callee.Symbol;
                string owner = Declarations.Type(method.ContainingType);
                if (method.MethodKind == MethodKind.Constructor)
                {
                    if (pending == null || Value(Register.RCX) != pending || !Same(pending.Type, method.ContainingType)) return null;
                    string expression;
                    if (method.ContainingType.DelegateInvokeMethod is { } invoke && method.Parameters.Length == 2)
                    {
                        var receiver = Value(Register.RDX);
                        if (Value(Register.R8) is not { Kind: "function", Function: { } callback } || receiver == null || !Same(callback.Symbol.ReturnType, invoke.ReturnType) || callback.Symbol.Parameters.Length != invoke.Parameters.Length || callback.Symbol.Parameters.Where((p, i) => !Same(p.Type, invoke.Parameters[i].Type) || p.RefKind != invoke.Parameters[i].RefKind).Any()) return null;
                        string instance;
                        if (callback.Symbol.IsStatic && receiver.Kind == "zero") instance = Declarations.Type(callback.Symbol.ContainingType);
                        else if (!callback.Symbol.IsStatic && initialized.Contains(receiver.Text) && Same(receiver.Type, callback.Symbol.ContainingType)) instance = receiver.Text;
                        else return null;
                        expression = "new " + owner + "(" + instance + "." + Declarations.Id(callback.Symbol.Name) + ")";
                        delegates.Add(pending.Text, (callback.Signature,receiver.Text));
                    }
                    else if (method.Parameters.Length == 0 && method.ContainingType.TypeKind == TypeKind.Class) expression = "new " + owner + "()";
                    else return null;
                    source.Add("var " + pending.Text + " = " + expression + ";");
                    initialized.Add(pending.Text); pending = null;
                }
                else
                {
                    if (pending != null || method.MethodKind != MethodKind.Ordinary || !method.ReturnsVoid || method.Parameters is not [{ Type.SpecialType: SpecialType.System_String }, { Type.TypeKind: TypeKind.Delegate }] || method.Parameters.Any(p => p.RefKind != RefKind.None)) return null;
                    int shift = method.IsStatic ? 0 : 1;
                    if (Value(args[shift]) is not { Kind: "string", Key: { } key } literal || Value(args[shift + 1]) is not { } callback || !Same(callback.Type, method.Parameters[1].Type) || !delegates.TryGetValue(callback.Text, out var function)) return null;
                    if (!method.IsStatic)
                    {
                        if (Value(Register.RCX) is not { } receiver || !initialized.Contains(receiver.Text) || !Same(receiver.Type, method.ContainingType) || method.IsVirtual && !method.IsSealed) return null;
                        owner = receiver.Text;
                    }
                    source.Add(owner + "." + Declarations.Id(method.Name) + "(" + literal.Text + ", " + callback.Text + ");");
                    entries.Add(new(key, function.Method, callee.Signature, RegistrationEntry.CaptureOf(captures.GetValueOrDefault(function.Receiver))));
                }
                registers.Clear();
                continue;
            }
            if (op.Mnemonic == Mnemonic.Xor && op.Op0Register == op.Op1Register && op.Op0Register.GetSize() is 4 or 8 && Volatile(op.Op0Register.GetFullRegister()))
            {
                registers[op.Op0Register.GetFullRegister()] = new("zero", "0"); continue;
            }
            if (op.Code == Code.Lea_r64_m && op.IsIPRelativeMemoryOperand && Volatile(op.Op0Register) && methodAt(op.IPRelativeMemoryAddress) is { } functionPointer)
            {
                registers[op.Op0Register] = new("function", "", Function: functionPointer); continue;
            }
            if (op.Code == Code.Mov_r64_rm64 && Volatile(op.Op0Register))
            {
                TableValue? value = null;
                if (op.Op1Kind == OpKind.Register) value = Value(op.Op1Register);
                else if (op.IsIPRelativeMemoryOperand && usageAt(op.IPRelativeMemoryAddress) is { } slot)
                    value = slot.Kind switch { 1 when typeNamed(slot.Value) is { } type => new("type", "", type), 5 => new("string", SymbolDisplay.FormatLiteral(slot.Value, true), Key: slot.Value), 3 or 6 => new("metadata", ""), _ => null };
                else if (storageOffset == op.MemoryDisplacement64 && op.MemoryIndex == Register.None && Value(op.MemoryBase) is { Kind: "type", Type: { } storageType } && Same(ownerType, storageType)) value = new("storage", "", storageType);
                else if (op.MemoryBase == Register.RSP && op.MemoryIndex == Register.None && op.MemoryDisplacement64 < (ulong)stack) value = locals.GetValueOrDefault((int)op.MemoryDisplacement64);
                if (value == null) return null;
                registers[op.Op0Register] = value; continue;
            }
            if (op.Mnemonic == Mnemonic.Mov && op.Op0Kind == OpKind.Memory && op.MemoryIndex == Register.None && Value(op.MemoryBase) is { Kind: "storage", Type: { } container } && staticFieldAt?.Invoke(container, op.MemoryDisplacement64) is { IsStatic: true, IsVolatile: false, IsConst: false } staticField)
            {
                string? assigned = null;
                if (op.Code == Code.Mov_rm64_r64 && Value(op.Op1Register) is { } storedObject && initialized.Contains(storedObject.Text) && Same(storedObject.Type, staticField.Type)) assigned = storedObject.Text;
                else if (op.Op1Kind is OpKind.Immediate8 or OpKind.Immediate32 or OpKind.Immediate32to64)
                {
                    string type = staticField.Type.SpecialType switch { SpecialType.System_Int32 => "System.Int32", SpecialType.System_Boolean => "System.Boolean", SpecialType.System_Single => "System.Single", SpecialType.System_Int64 => "System.Int64", _ => "" };
                    assigned = Slice.Immediate(type, op.GetImmediate(1), op.MemorySize.GetSize());
                }
                if (assigned == null) return null;
                source.Add(Declarations.Type(container) + "." + Declarations.Id(staticField.Name) + " = " + assigned + ";");
                staticWrites++; continue;
            }
            if (op.Code == Code.Mov_rm64_r64 && Value(op.Op1Register) is { } stored)
            {
                if (op.Op0Kind == OpKind.Register && Volatile(op.Op0Register)) registers[op.Op0Register] = stored;
                else if (op.MemoryBase == Register.RSP && op.MemoryIndex == Register.None && op.MemoryDisplacement64 >= 32 && op.MemoryDisplacement64 % 8 == 0 && stack >= 40 && op.MemoryDisplacement64 <= (ulong)(stack - 8)) locals[(int)op.MemoryDisplacement64] = stored;
                else return null;
                continue;
            }
            if (pending == null && op.Code == Code.Mov_rm32_imm32 && op.Op0Kind == OpKind.Memory && op.MemoryIndex == Register.None && Value(op.MemoryBase) is { Type: { } capture } obj && initialized.Contains(obj.Text) && fieldAt(capture, op.MemoryDisplacement64) is { IsStatic: false, IsReadOnly: false, Type.SpecialType: SpecialType.System_Int32 } field)
            {
                int value = unchecked((int)op.Immediate32);
                if (!captures.TryGetValue(obj.Text,out var values)) captures.Add(obj.Text,values = new(StringComparer.Ordinal));
                values[field.ContainingAssembly.Name + ".dll!" + DeclarationJoin.NativeName(field.ContainingType) + "::" + field.MetadataName] = value;
                source.Add(obj.Text + "." + Declarations.Id(field.Name) + " = " + value.ToString(CultureInfo.InvariantCulture) + ";"); continue;
            }
            return null;
        }
        return stack == 0 && pending == null && (entries.Count != 0 || staticWrites != 0) ? new(" { " + string.Join(' ', source) + " }", entries.ToArray()) : null;
    }
}
