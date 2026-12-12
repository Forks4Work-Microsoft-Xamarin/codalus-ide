// Ported from Godot Engine's modules/gdscript/gdscript_parser.h and gdscript_parser.cpp (GDScriptParser::DataType and the
// parser's error and documentation records), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present
// Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// Godot's DataType is a value type (copied on assignment); this one is a class copied where Godot copies it
// (Node.GetDatatype, SetContainerElementType, Copy). A Ref<Script> becomes an IScriptType, and the engine's ClassDB and
// ScriptServer are reached through IGodotEnvironment, so the language service can answer from Godot's class reference.

namespace Codalus.GDScript;

/// <summary>A script resource as the front end sees one (Godot's <c>Ref&lt;Script&gt;</c>).</summary>
public interface IScriptType
{
    /// <summary>Godot's <c>Script::get_name()</c> (the resource's name).</summary>
    string Name { get; }

    /// <summary>Godot's <c>Object::get_class_name()</c> of the script object, such as "GDScript" or "CSharpScript".</summary>
    string ClassName { get; }

    /// <summary>Godot's <c>Script::get_global_name()</c> (its <c>class_name</c>), or "".</summary>
    string GlobalName { get; }

    /// <summary>Godot's <c>Script::get_instance_base_type()</c>: the native class it extends.</summary>
    string InstanceBaseType { get; }

    /// <summary>Godot's <c>Script::get_base_script()</c>.</summary>
    IScriptType? BaseScript { get; }

    /// <summary>Godot's <c>Resource::get_path()</c>.</summary>
    string Path { get; }

    /// <summary>Godot's <c>Script::inherits_script()</c>.</summary>
    bool InheritsScript(IScriptType script);

    /// <summary>Godot's <c>Script::is_abstract()</c>.</summary>
    bool IsAbstract => false;
}

/// <summary>
/// The parts of the engine the parser asks about (Godot's <c>ClassDB</c>, <c>ScriptServer</c> and
/// <c>ResourceLoader</c>). The analyzer answers from Godot's class reference and the project's scripts.
/// </summary>
public interface IGodotEnvironment
{
    bool ClassExists(string className);

    bool IsClassExposed(string className);

    /// <summary>Godot's <c>ClassDB::is_parent_class(class, inherits)</c>: true when equal, too.</summary>
    bool IsParentClass(string className, string parentClass);

    bool IsGlobalClass(string name);

    string GetGlobalClassNativeBase(string name);

    /// <summary>Godot's <c>ResourceLoader::load(path, "Script")</c>, or null.</summary>
    IScriptType? LoadScript(string path);
}

/// <summary>An environment that knows no engine classes: every class is only its own parent.</summary>
public sealed class EmptyGodotEnvironment : IGodotEnvironment
{
    public static EmptyGodotEnvironment Instance { get; } = new();

    public bool ClassExists(string className) => false;

    public bool IsClassExposed(string className) => false;

    public bool IsParentClass(string className, string parentClass) => className == parentClass;

    public bool IsGlobalClass(string name) => false;

    public string GetGlobalClassNativeBase(string name) => "";

    public IScriptType? LoadScript(string path) => null;
}

/// <summary>Godot's <c>GDScriptParser::DataType</c>.</summary>
public sealed class DataType
{
    public enum Kind
    {
        Builtin,
        Native,
        Script,
        Class, // GDScript.
        Enum, // Enumeration.
        Variant, // Can be any type.
        Resolving, // Currently resolving.
        Unresolved,
    }

    public enum TypeSource
    {
        Undetected, // Can be any type.
        Inferred, // Has inferred type, but still dynamic.
        AnnotatedExplicit, // Has a specific type annotated.
        AnnotatedInferred, // Has a static type but comes from the assigned value.
    }

    public List<DataType> ContainerElementTypes = [];

    public Kind TypeKind = Kind.Unresolved;
    public TypeSource Source = TypeSource.Undetected;

    public bool IsConstant;
    public bool IsReadOnly;
    public bool IsMetaType;
    public bool IsPseudoType; // For global names that can't be used standalone.
    public bool IsCoroutine; // For function calls.

    public VariantType BuiltinType = VariantType.Nil;
    public string NativeType = "";
    public string EnumType = ""; // Enum name or the value name in an enum.
    public IScriptType? ScriptType;
    public string ScriptPath = "";
    public ClassNode? ClassType;

    public MethodInfo MethodInfo = new(); // For callable/signals.
    public OrderedDictionary<string, long> EnumValues = new(StringComparer.Ordinal); // For enums.

    public bool IsSet() => TypeKind != Kind.Resolving && TypeKind != Kind.Unresolved;

    public bool IsResolving() => TypeKind == Kind.Resolving;

    public bool HasNoType() => Source == TypeSource.Undetected;

    public bool IsVariant() => TypeKind is Kind.Variant or Kind.Resolving or Kind.Unresolved;

    public bool IsHardType() => Source > TypeSource.Inferred;

    public DataType AsHardType()
    {
        if (!IsSet() || HasNoType() || IsHardType())
        {
            return Copy();
        }
        return new DataType { Source = TypeSource.AnnotatedInferred, TypeKind = Kind.Variant };
    }

    public string ToStringStrict() => IsHardType() ? ToString() : "Variant";

    /// <summary>A copy, as Godot copies a DataType on assignment.</summary>
    public DataType Copy()
    {
        var copy = (DataType)MemberwiseClone();
        copy.ContainerElementTypes = [.. ContainerElementTypes.Select(t => t.Copy())];
        copy.MethodInfo = MethodInfo.Clone();
        copy.EnumValues = new OrderedDictionary<string, long>(EnumValues, StringComparer.Ordinal);
        return copy;
    }

    // Default DataType for container elements.
    public static DataType GetVariantType() => new() { TypeKind = Kind.Variant, Source = TypeSource.AnnotatedInferred };

    public void SetContainerElementType(int index, DataType type)
    {
        if (index < 0)
        {
            return;
        }
        while (index >= ContainerElementTypes.Count)
        {
            ContainerElementTypes.Add(GetVariantType());
        }
        ContainerElementTypes[index] = type.Copy();
    }

    public int GetContainerElementTypeCount() => ContainerElementTypes.Count;

    public DataType GetContainerElementType(int index) =>
        index < 0 || index >= ContainerElementTypes.Count ? GetVariantType() : ContainerElementTypes[index].Copy();

    public DataType GetContainerElementTypeOrVariant(int index) =>
        index < 0 || index >= ContainerElementTypes.Count ? GetVariantType() : ContainerElementTypes[index].Copy();

    public bool HasContainerElementType(int index) => index >= 0 && index < ContainerElementTypes.Count;

    public bool HasContainerElementTypes() => ContainerElementTypes.Count > 0;

    /// <summary>
    /// Godot's <c>DataType::operator==</c>, which is loose on purpose: a type with no type source, or an inferred one,
    /// equals any type "for parsing purposes". Not C#'s equality, as it isn't transitive.
    /// </summary>
    public bool EqualsType(DataType other)
    {
        if (Source == TypeSource.Undetected || other.Source == TypeSource.Undetected)
        {
            return true; // Can be considered equal for parsing purposes.
        }

        if (Source == TypeSource.Inferred || other.Source == TypeSource.Inferred)
        {
            return true; // Can be considered equal for parsing purposes.
        }

        if (TypeKind != other.TypeKind)
        {
            return false;
        }

        return TypeKind switch
        {
            Kind.Variant => true, // All variants are the same.
            Kind.Builtin => BuiltinType == other.BuiltinType,
            // Enums use native_type to identify the enum and its base class.
            Kind.Native or Kind.Enum => NativeType == other.NativeType,
            Kind.Script => ReferenceEquals(ScriptType, other.ScriptType),
            Kind.Class => ReferenceEquals(ClassType, other.ClassType) || ClassType?.Fqcn == other.ClassType?.Fqcn,
            _ => false,
        };
    }

    public override string ToString()
    {
        switch (TypeKind)
        {
            case Kind.Variant:
                return "Variant";
            case Kind.Builtin:
                if (BuiltinType == VariantType.Nil)
                {
                    return "null";
                }
                if (BuiltinType == VariantType.Array && HasContainerElementType(0))
                {
                    return $"Array[{GetContainerElementType(0)}]";
                }
                if (BuiltinType == VariantType.Dictionary && HasContainerElementTypes())
                {
                    return $"Dictionary[{GetContainerElementTypeOrVariant(0)}, {GetContainerElementTypeOrVariant(1)}]";
                }
                return Variant.GetTypeName(BuiltinType);
            case Kind.Native:
                if (IsMetaType)
                {
                    return "GDScriptNativeClass";
                }
                return NativeType;
            case Kind.Class:
                if (ClassType?.Identifier != null)
                {
                    return ClassType.Identifier.Name;
                }
                return ClassType?.Fqcn ?? "";
            case Kind.Script:
            {
                if (IsMetaType)
                {
                    return ScriptType?.ClassName ?? "";
                }
                var name = ScriptType?.Name ?? "";
                if (name.Length > 0)
                {
                    return name;
                }
                name = ScriptPath;
                if (name.Length > 0)
                {
                    return name;
                }
                return NativeType;
            }
            case Kind.Enum:
                // native_type contains either the native class defining the enum
                // or the fully qualified class name of the script defining the enum
                return GodotString.GetFile(NativeType); // Remove path, keep filename
            case Kind.Resolving:
            case Kind.Unresolved:
                return "<unresolved type>";
        }
        return "<unresolved type>";
    }

    public string ToPropertyInfoHintString()
    {
        switch (TypeKind)
        {
            case Kind.Builtin:
                return Variant.GetTypeName(BuiltinType);
            case Kind.Native:
                return NativeType;
            case Kind.Script:
                return ScriptType != null && ScriptType.GlobalName.Length > 0 ? ScriptType.GlobalName : NativeType;
            case Kind.Class:
                return ClassType != null && ClassType.GetGlobalName().Length > 0 ? ClassType.GetGlobalName() : NativeType;
            case Kind.Enum:
                return NativeType.Replace("::", ".", StringComparison.Ordinal);
            case Kind.Variant:
                return "Variant";
            default:
                return "Variant"; // Godot: "GDScript bug: Unexpected type kind."
        }
    }

    public PropertyInfo ToPropertyInfo(string name)
    {
        var result = new PropertyInfo { Name = name, Usage = PropertyUsageFlags.None };

        if (!IsHardType())
        {
            result.Usage |= PropertyUsageFlags.NilIsVariant;
            return result;
        }

        switch (TypeKind)
        {
            case Kind.Builtin:
                result.Type = BuiltinType;
                if (BuiltinType == VariantType.Array && HasContainerElementType(0))
                {
                    var elemType = GetContainerElementType(0);
                    if (elemType.IsVariant())
                    {
                        break;
                    }

                    result.Hint = PropertyHint.ArrayType;
                    result.HintString = elemType.ToPropertyInfoHintString();
                }
                else if (BuiltinType == VariantType.Dictionary && HasContainerElementTypes())
                {
                    var keyType = GetContainerElementTypeOrVariant(0);
                    var valueType = GetContainerElementTypeOrVariant(1);
                    if (keyType.IsVariant() && valueType.IsVariant())
                    {
                        break;
                    }

                    result.Hint = PropertyHint.DictionaryType;
                    result.HintString = keyType.ToPropertyInfoHintString() + ";" + valueType.ToPropertyInfoHintString();
                }
                break;
            case Kind.Native:
                result.Type = VariantType.Object;
                result.ClassName = IsMetaType ? "GDScriptNativeClass" : NativeType;
                break;
            case Kind.Script:
                result.Type = VariantType.Object;
                if (IsMetaType)
                {
                    result.ClassName = ScriptType?.ClassName ?? "Script";
                }
                else if (ScriptType != null && ScriptType.GlobalName.Length > 0)
                {
                    result.ClassName = ScriptType.GlobalName;
                }
                else
                {
                    result.ClassName = NativeType;
                }
                break;
            case Kind.Class:
                result.Type = VariantType.Object;
                if (IsMetaType)
                {
                    result.ClassName = "GDScript";
                }
                else if (ClassType != null && ClassType.GetGlobalName().Length > 0)
                {
                    result.ClassName = ClassType.GetGlobalName();
                }
                else
                {
                    result.ClassName = NativeType;
                }
                break;
            case Kind.Enum:
                if (IsMetaType)
                {
                    result.Type = VariantType.Dictionary;
                }
                else
                {
                    result.Type = VariantType.Int;
                    result.Usage |= PropertyUsageFlags.ClassIsEnum;
                    result.ClassName = NativeType.Replace("::", ".", StringComparison.Ordinal);
                }
                break;
            case Kind.Variant:
            case Kind.Resolving:
            case Kind.Unresolved:
                result.Usage |= PropertyUsageFlags.NilIsVariant;
                break;
        }

        return result;
    }

    private static VariantType VariantTypeToTypedArrayElementType(VariantType type) => type switch
    {
        VariantType.PackedByteArray or VariantType.PackedInt32Array or VariantType.PackedInt64Array => VariantType.Int,
        VariantType.PackedFloat32Array or VariantType.PackedFloat64Array => VariantType.Float,
        VariantType.PackedStringArray => VariantType.String,
        VariantType.PackedVector2Array => VariantType.Vector2,
        VariantType.PackedVector3Array => VariantType.Vector3,
        VariantType.PackedColorArray => VariantType.Color,
        VariantType.PackedVector4Array => VariantType.Vector4,
        _ => VariantType.Nil,
    };

    public bool IsTypedContainerType() =>
        TypeKind == Kind.Builtin && VariantTypeToTypedArrayElementType(BuiltinType) != VariantType.Nil;

    public DataType GetTypedContainerType() => new()
    {
        TypeKind = Kind.Builtin,
        BuiltinType = VariantTypeToTypedArrayElementType(BuiltinType),
    };

    /// <summary>
    /// Godot's <c>can_reference</c>. Godot finds an inner class's script in GDScriptCache; without compiled scripts, two
    /// GDScript classes are compared by their syntax trees (the class or one of its bases is the other).
    /// </summary>
    public bool CanReference(DataType other, IGodotEnvironment environment)
    {
        if (other.IsMetaType)
        {
            return false;
        }
        if (BuiltinType != other.BuiltinType)
        {
            return false;
        }
        if (BuiltinType != VariantType.Object)
        {
            return true;
        }

        if (NativeType.Length == 0)
        {
            return true;
        }
        if (other.NativeType.Length == 0)
        {
            return false;
        }
        if (NativeType != other.NativeType && !environment.IsParentClass(other.NativeType, NativeType))
        {
            return false;
        }

        if (TypeKind == Kind.Class && ScriptType == null)
        {
            if (other.TypeKind != Kind.Class || other.ClassType == null)
            {
                return other.ScriptType == null ? false : true;
            }
            for (var current = other.ClassType; current != null; current = current.BaseType.ClassType)
            {
                if (ReferenceEquals(current, ClassType) || (ClassType != null && current.Fqcn == ClassType.Fqcn))
                {
                    return true;
                }
                if (current.BaseType.TypeKind != Kind.Class)
                {
                    break;
                }
            }
            return false;
        }

        var script = ScriptType;
        var scriptOther = other.ScriptType;
        if (script == null)
        {
            return true;
        }
        if (scriptOther == null)
        {
            return false;
        }
        if (!ReferenceEquals(script, scriptOther) && !scriptOther.InheritsScript(script))
        {
            return false;
        }

        return true;
    }
}

/// <summary>Godot's <c>GDScriptParser::ParserError</c>.</summary>
public sealed record ParserError(string Message, int StartLine, int StartColumn, int EndLine, int EndColumn)
{
    /// <summary>The 0-based UTF-16 offset of the error's start (not in Godot).</summary>
    public int StartOffset { get; init; }

    /// <summary>The 0-based UTF-16 offset of the error's end (not in Godot).</summary>
    public int EndOffset { get; init; }
}

/// <summary>
/// A range of the source, which Godot passes as its start and end lines and columns (<c>p_start_line</c>,
/// <c>p_start_column</c>, <c>p_end_line</c>, <c>p_end_column</c>), with the UTF-16 offsets this port keeps.
/// </summary>
public readonly record struct SourceRange(int StartLine, int StartColumn, int EndLine, int EndColumn, int StartOffset, int EndOffset)
{
    /// <summary>A node's extents.</summary>
    public static SourceRange Of(Node node) => new(node.StartLine, node.StartColumn, node.EndLine, node.EndColumn, node.StartOffset, node.EndOffset);

    /// <summary>A token's extents.</summary>
    public static SourceRange Of(Token token) => new(token.StartLine, token.StartColumn, token.EndLine, token.EndColumn, token.StartOffset, token.EndOffset);
}

/// <summary>Godot's <c>GDScriptParser::ClassDocData</c> (an editor build's documentation comment of a class).</summary>
public sealed class ClassDocData
{
    public string Brief = "";
    public string Description = "";
    public List<(string Title, string Link)> Tutorials = [];
    public bool IsDeprecated;
    public string DeprecatedMessage = "";
    public bool IsExperimental;
    public string ExperimentalMessage = "";
}

/// <summary>Godot's <c>GDScriptParser::MemberDocData</c> (an editor build's documentation comment of a member).</summary>
public sealed class MemberDocData
{
    public string Description = "";
    public bool IsDeprecated;
    public string DeprecatedMessage = "";
    public bool IsExperimental;
    public string ExperimentalMessage = "";
}
