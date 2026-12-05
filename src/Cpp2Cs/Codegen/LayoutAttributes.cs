using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class LayoutAttributes
{
    public static string Type(INamedTypeSymbol type)
    {
        if (type.ContainingModule.GetMetadata() is not { } module || type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return "";
        var reader = module.GetMetadataReader();
        var definition = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(type.MetadataToken & 0xffffff));
        var layout = definition.GetLayout();
        var kind = definition.Attributes & TypeAttributes.LayoutMask;
        var charset = definition.Attributes & TypeAttributes.StringFormatMask;
        if (kind == (type.TypeKind == TypeKind.Struct ? TypeAttributes.SequentialLayout : TypeAttributes.AutoLayout) && layout.IsDefault && charset == TypeAttributes.AnsiClass) return "";
        const string prefix = "global::System.Runtime.InteropServices.";
        string name = kind switch { TypeAttributes.ExplicitLayout => "Explicit", TypeAttributes.SequentialLayout => "Sequential", _ => "Auto" };
        string encoding = charset switch { TypeAttributes.AutoClass => "Auto", TypeAttributes.UnicodeClass => "Unicode", TypeAttributes.AnsiClass => "Ansi", _ => throw new InvalidDataException("Unsupported layout character set.") };
        return "[" + prefix + "StructLayout(" + prefix + "LayoutKind." + name + ", CharSet = " + prefix + "CharSet." + encoding + (layout.IsDefault ? "" : $", Pack = {layout.PackingSize}, Size = {layout.Size}") + ")] ";
    }

    public static string Field(IFieldSymbol field, string target = "")
    {
        if (field.ContainingModule.GetMetadata() is not { } module) return "";
        var definition = module.GetMetadataReader().GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(field.MetadataToken & 0xffffff));
        int offset = definition.GetOffset();
        return (offset < 0 ? "" : $"[{target}global::System.Runtime.InteropServices.FieldOffset({offset})] ") + (((int)definition.Attributes & 0x80) == 0 ? "" : $"[{target}global::System.NonSerialized] ");
    }
}
