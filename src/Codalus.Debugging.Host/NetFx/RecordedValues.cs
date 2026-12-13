using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Codalus.Debugging.Recording;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// A type in a recorded method's signature, as the recorded values are read by it (M67a): a primitive, a named type of
/// a module (a struct's bytes are read by its fields), an array, or one that isn't read (a generic parameter, a
/// pointer).
/// </summary>
internal abstract record RecordedType(string Name);

internal sealed record RecordedPrimitive(PrimitiveTypeCode Code, string Name) : RecordedType(Name);

internal sealed record RecordedNamed(string Name, string FullName, MetadataReader Reader, EntityHandle Handle, bool IsValueType) : RecordedType(Name);

internal sealed record RecordedOther(string Name) : RecordedType(Name);

/// <summary>
/// The recorded values of the Codalus debugger's history (M67a, ADR 0122) as the Variables window shows them: numbers,
/// characters and booleans by their type in the method's signature, an enum by its member, a struct by its fields (one
/// level, those whose layout is sequential or explicit), a string by its characters, an array by its length, and an
/// object by its type (the runtime's, from its method table) and an identity number: the same number is the same
/// object.
/// </summary>
internal sealed class RecordedValues(ClrTypeSystem types, Func<ulong, ClrType?> typeOfMethodTable)
{
    private readonly Dictionary<(ulong Address, uint GcCount), int> _identities = [];
    private readonly Dictionary<ulong, string?> _typeNames = [];

    /// <summary>The method's parameter types, <c>this</c> first when it has one, and its return type; null when its signature can't be read.</summary>
    public static (IReadOnlyList<RecordedType> Parameters, RecordedType Returned)? Signature(ClrModuleInfo info, int methodToken)
    {
        try
        {
            var reader = info.Metadata;
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(methodToken));
            var signature = method.DecodeSignature(new Provider(), null);
            var parameters = new List<RecordedType>();
            if (signature.Header.IsInstance && !signature.Header.HasExplicitThis)
            {
                var declaring = method.GetDeclaringType();
                var name = info.TypeDisplayName(MetadataTokens.GetToken(declaring));
                var valueType = info.IsValueType(MetadataTokens.GetToken(declaring));
                // A struct's this is its address: shown as such.
                parameters.Add(valueType ? new RecordedOther("ref " + name) : new RecordedNamed(name, info.TypeFullName(MetadataTokens.GetToken(declaring)), reader, declaring, false));
            }

            parameters.AddRange(signature.ParameterTypes);
            return (parameters, signature.ReturnType);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidCastException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A recorded value as a variable: its text, its type's name, and its fields' reference (0 when it has none).</summary>
    public (string Text, string? Type, Func<IReadOnlyList<Variable>>? Fields) Format(RecordedValue value, RecordedType? type)
    {
        switch (value.Kind)
        {
            case RecordedValueKind.Null:
                return ("null", type?.Name, null);
            case RecordedValueKind.Missing:
                return ("(not recorded)", type?.Name, null);
            case RecordedValueKind.String:
                var text = Quote(value.Text ?? string.Empty) + (value.IsWhole ? string.Empty : "…");
                return (text, "string", null);
            case RecordedValueKind.Array:
                var element = TypeName(value.MethodTable) is { } arrayName && arrayName.EndsWith(']') ? arrayName[..arrayName.LastIndexOf('[')] : ElementName(type);
                return ("{" + element + "[" + value.Length.ToString(CultureInfo.InvariantCulture) + "]} " + Identity(value), element + "[]", null);
            case RecordedValueKind.Object:
                var objectName = TypeName(value.MethodTable) ?? type?.Name ?? "object";
                return ("{" + objectName + "} " + Identity(value), objectName, null);
            case RecordedValueKind.Struct:
                return Struct(value.Bytes, type);
            default:
                return (Raw(value.Bytes, type), type?.Name, null);
        }
    }

    /// <summary>An object's identity number: the first object shown is #1, and the same object keeps its number.</summary>
    private string Identity(RecordedValue value)
    {
        if (!_identities.TryGetValue((value.Address, value.GcCount), out var number))
        {
            number = _identities.Count + 1;
            _identities[(value.Address, value.GcCount)] = number;
        }

        return "#" + number.ToString(CultureInfo.InvariantCulture);
    }

    private string? TypeName(ulong methodTable)
    {
        if (methodTable == 0)
        {
            return null;
        }

        if (!_typeNames.TryGetValue(methodTable, out var name))
        {
            try
            {
                name = typeOfMethodTable(methodTable) is { } type ? types.Name(type) : null;
            }
            catch (InvalidOperationException)
            {
                name = null;
            }

            _typeNames[methodTable] = name is "?" ? null : name;
        }

        return _typeNames[methodTable];
    }

    private static string ElementName(RecordedType? type) =>
        type?.Name is { } name && name.EndsWith("[]", StringComparison.Ordinal) ? name[..^2] : "?";

    // ------------------------------------------------------------------ bytes

    private static string Raw(byte[] bytes, RecordedType? type) => type switch
    {
        RecordedPrimitive primitive when Primitive(bytes, primitive.Code) is { } text => text,
        RecordedNamed { IsValueType: true } => Hex(bytes),
        _ => Hex(bytes),
    };

    private static string Hex(byte[] bytes)
    {
        if (bytes.Length is 0)
        {
            return "?";
        }

        var value = new StringBuilder("0x");
        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            value.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        return value.ToString();
    }

    private static int SizeOf(PrimitiveTypeCode code) => code switch
    {
        PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => 1,
        PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => 2,
        PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
        PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => IntPtr.Size,
        _ => 0,
    };

    /// <summary>A primitive from the first bytes of <paramref name="bytes"/> (a register's slot holds more); null when there are too few.</summary>
    private static string? Primitive(ReadOnlySpan<byte> bytes, PrimitiveTypeCode code)
    {
        var size = SizeOf(code);
        if (size == 0 || bytes.Length < size)
        {
            return null;
        }

        var invariant = CultureInfo.InvariantCulture;
        return code switch
        {
            PrimitiveTypeCode.Boolean => bytes[0] != 0 ? "true" : "false",
            PrimitiveTypeCode.SByte => ((sbyte)bytes[0]).ToString(invariant),
            PrimitiveTypeCode.Byte => bytes[0].ToString(invariant),
            PrimitiveTypeCode.Char => Quote(((char)BinaryPrimitives.ReadUInt16LittleEndian(bytes)).ToString(), '\''),
            PrimitiveTypeCode.Int16 => BinaryPrimitives.ReadInt16LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.Int32 => BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(bytes).ToString(invariant),
            PrimitiveTypeCode.Single => BinaryPrimitives.ReadSingleLittleEndian(bytes).ToString("R", invariant),
            PrimitiveTypeCode.Double => BinaryPrimitives.ReadDoubleLittleEndian(bytes).ToString("R", invariant),
            _ => "0x" + (size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes)).ToString("X", invariant),
        };
    }

    private static string Quote(string text, char quote = '"')
    {
        var result = new StringBuilder(text.Length + 2).Append(quote);
        foreach (var c in text)
        {
            result.Append(c switch
            {
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ when c == quote => "\\" + c,
                _ => c.ToString(),
            });
        }

        return result.Append(quote).ToString();
    }

    // ------------------------------------------------------------------ structs and enums

    /// <summary>A struct's bytes: an enum by its member, a struct by its fields (when their layout is known), else its type.</summary>
    private (string Text, string? Type, Func<IReadOnlyList<Variable>>? Fields) Struct(byte[] bytes, RecordedType? type)
    {
        if (type is not RecordedNamed named || Definition(named) is not var (info, token))
        {
            return ("{" + (type?.Name ?? "struct") + "}", type?.Name, null);
        }

        if (info.IsEnum(token))
        {
            return (Enum(info, token, bytes) ?? Hex(bytes), named.Name, null);
        }

        if (Layout(info, token) is not { } fields)
        {
            return ("{" + named.Name + "}", named.Name, null);
        }

        return ("{" + named.Name + "}", named.Name, () => [.. fields.Select(f => Field(f, bytes))]);
    }

    private Variable Field((string Name, int Offset, RecordedType Type) field, byte[] bytes)
    {
        var slice = field.Offset < bytes.Length ? bytes[field.Offset..] : [];
        if (field.Type is RecordedPrimitive primitive)
        {
            return new Variable(field.Name, Primitive(slice, primitive.Code) ?? "?", field.Type.Name, 0);
        }

        if (field.Type is RecordedNamed named && Definition(named) is var (info, token) && info.IsEnum(token))
        {
            return new Variable(field.Name, Enum(info, token, slice) ?? Hex(slice), named.Name, 0);
        }

        return new Variable(field.Name, "{" + field.Type.Name + "}", field.Type.Name, 0);
    }

    /// <summary>An enum's value by its member's name (or members', for flags), else its number.</summary>
    private static string? Enum(ClrModuleInfo info, int token, ReadOnlySpan<byte> bytes)
    {
        var fields = info.Fields(token);
        var underlying = fields.FirstOrDefault(f => !f.IsStatic)?.TypeName switch
        {
            "sbyte" => PrimitiveTypeCode.SByte,
            "byte" => PrimitiveTypeCode.Byte,
            "short" => PrimitiveTypeCode.Int16,
            "ushort" => PrimitiveTypeCode.UInt16,
            "uint" => PrimitiveTypeCode.UInt32,
            "long" => PrimitiveTypeCode.Int64,
            "ulong" => PrimitiveTypeCode.UInt64,
            _ => PrimitiveTypeCode.Int32,
        };
        if (Primitive(bytes, underlying) is not { } number || !decimal.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        var members = fields.Where(f => f.IsLiteral && f.Constant is not null)
            .Select(f => (f.Name, Value: Convert.ToDecimal(f.Constant, CultureInfo.InvariantCulture)))
            .ToList();
        var name = info.TypeDisplayName(token);
        if (members.FirstOrDefault(m => m.Value == value) is { Name: { } exact })
        {
            return name + "." + exact;
        }

        // Flags: the members whose bits make it up.
        if (value > 0 && info.TypeHasAttribute(token, "System.FlagsAttribute"))
        {
            var bits = (ulong)value;
            var parts = members.Where(m => m.Value > 0 && ((ulong)m.Value & bits) == (ulong)m.Value).ToList();
            if (parts.Aggregate(0UL, (all, m) => all | (ulong)m.Value) == bits)
            {
                return string.Join(" | ", parts.Select(m => name + "." + m.Name));
            }
        }

        return number;
    }

    /// <summary>
    /// A struct's fields and their offsets, when the runtime lays it out as written (sequential or explicit, with no
    /// reference: a struct holding one is laid out as the runtime likes) and its fields are primitives, enums or such
    /// structs; null otherwise.
    /// </summary>
    private List<(string Name, int Offset, RecordedType Type)>? Layout(ClrModuleInfo info, int token, int depth = 0)
    {
        if (depth > 4)
        {
            return null;
        }

        var definition = info.Metadata.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.EntityHandle(token));
        var layout = definition.Attributes & System.Reflection.TypeAttributes.LayoutMask;
        if (layout == System.Reflection.TypeAttributes.AutoLayout)
        {
            return null;
        }

        var result = new List<(string, int, RecordedType)>();
        var offset = 0;
        foreach (var handle in definition.GetFields())
        {
            var field = info.Metadata.GetFieldDefinition(handle);
            if ((field.Attributes & FieldAttributes.Static) != 0)
            {
                continue;
            }

            RecordedType type;
            try
            {
                type = field.DecodeSignature(new Provider(), null);
            }
            catch (BadImageFormatException)
            {
                return null;
            }

            if (Size(type, depth) is not var (size, alignment))
            {
                return null;
            }

            offset = layout == System.Reflection.TypeAttributes.ExplicitLayout ? field.GetOffset() : (offset + alignment - 1) / alignment * alignment;
            result.Add((info.Metadata.GetString(field.Name), offset, type));
            offset += size;
        }

        return result;
    }

    /// <summary>A field type's size and alignment, for those whose layout is known.</summary>
    private (int Size, int Alignment)? Size(RecordedType type, int depth)
    {
        if (type is RecordedPrimitive primitive)
        {
            var size = SizeOf(primitive.Code);
            return size == 0 ? null : (size, size);
        }

        if (type is RecordedNamed { IsValueType: true } named && Definition(named) is var (info, token))
        {
            if (info.IsEnum(token))
            {
                var underlying = info.Fields(token).FirstOrDefault(f => !f.IsStatic)?.TypeName;
                var size = underlying switch
                {
                    "sbyte" or "byte" => 1,
                    "short" or "ushort" => 2,
                    "long" or "ulong" => 8,
                    _ => 4,
                };
                return (size, size);
            }

            if (Layout(info, token, depth + 1) is { Count: > 0 } fields)
            {
                var alignment = fields.Max(f => Size(f.Type, depth + 1)?.Alignment ?? 1);
                var end = fields.Max(f => f.Offset + (Size(f.Type, depth + 1)?.Size ?? 0));
                return ((end + alignment - 1) / alignment * alignment, alignment);
            }
        }

        return null;
    }

    /// <summary>A named type's definition: in its own module, or in the loaded module that defines a type of its name.</summary>
    private (ClrModuleInfo Info, int Token)? Definition(RecordedNamed named)
    {
        if (named.Handle.Kind == HandleKind.TypeDefinition)
        {
            var info = types.Modules.FirstOrDefault(m => ReferenceEquals(m.Info.Metadata, named.Reader)).Info;
            return info is null ? null : (info, MetadataTokens.GetToken(named.Handle));
        }

        foreach (var (_, module) in types.Modules)
        {
            if (module.FindType(named.FullName) is var token and not 0)
            {
                return (module, token);
            }
        }

        return null;
    }

    /// <summary>Reads a signature's types as <see cref="RecordedType"/>s.</summary>
    private sealed class Provider : ISignatureTypeProvider<RecordedType, object?>
    {
        public RecordedType GetPrimitiveType(PrimitiveTypeCode typeCode) => new RecordedPrimitive(typeCode, SignatureNames.Instance.GetPrimitiveType(typeCode));

        public RecordedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var definition = reader.GetTypeDefinition(handle);
            var full = definition.Namespace.IsNil ? reader.GetString(definition.Name) : reader.GetString(definition.Namespace) + "." + reader.GetString(definition.Name);
            return new RecordedNamed(SignatureNames.Instance.GetTypeFromDefinition(reader, handle, rawTypeKind), full, reader, handle, rawTypeKind == (byte)SignatureTypeKind.ValueType);
        }

        public RecordedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var reference = reader.GetTypeReference(handle);
            var full = reference.Namespace.IsNil ? reader.GetString(reference.Name) : reader.GetString(reference.Namespace) + "." + reader.GetString(reference.Name);
            return new RecordedNamed(SignatureNames.Instance.GetTypeFromReference(reader, handle, rawTypeKind), full, reader, handle, rawTypeKind == (byte)SignatureTypeKind.ValueType);
        }

        public RecordedType GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public RecordedType GetSZArrayType(RecordedType elementType) => new RecordedOther(elementType.Name + "[]");

        public RecordedType GetArrayType(RecordedType elementType, ArrayShape shape) => new RecordedOther(elementType.Name + "[" + new string(',', Math.Max(0, shape.Rank - 1)) + "]");

        public RecordedType GetByReferenceType(RecordedType elementType) => new RecordedOther("ref " + elementType.Name);

        public RecordedType GetPointerType(RecordedType elementType) => new RecordedOther(elementType.Name + "*");

        public RecordedType GetGenericInstantiation(RecordedType genericType, ImmutableArray<RecordedType> typeArguments) =>
            new RecordedOther(genericType.Name + "<" + string.Join(", ", typeArguments.Select(t => t.Name)) + ">");

        public RecordedType GetGenericTypeParameter(object? genericContext, int index) => new RecordedOther("!" + index.ToString(CultureInfo.InvariantCulture));

        public RecordedType GetGenericMethodParameter(object? genericContext, int index) => new RecordedOther("!!" + index.ToString(CultureInfo.InvariantCulture));

        public RecordedType GetFunctionPointerType(MethodSignature<RecordedType> signature) => new RecordedOther("delegate*");

        public RecordedType GetModifiedType(RecordedType modifier, RecordedType unmodifiedType, bool isRequired) => unmodifiedType;

        public RecordedType GetPinnedType(RecordedType elementType) => elementType;
    }
}
