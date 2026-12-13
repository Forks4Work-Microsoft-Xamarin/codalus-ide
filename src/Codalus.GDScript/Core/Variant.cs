// The parts of Godot's core (core/variant/variant.h, core/object/object.h, core/object/property_info.h,
// core/object/method_info.h) that the GDScript front end needs, at the tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur. Values match @GlobalScope in Godot's class reference.

using System.Globalization;

namespace Codalus.GDScript;

/// <summary>Godot's <c>Variant::Type</c>.</summary>
public enum VariantType
{
    Nil,
    Bool,
    Int,
    Float,
    String,
    Vector2,
    Vector2I,
    Rect2,
    Rect2I,
    Vector3,
    Vector3I,
    Transform2D,
    Vector4,
    Vector4I,
    Plane,
    Quaternion,
    Aabb,
    Basis,
    Transform3D,
    Projection,
    Color,
    StringName,
    NodePath,
    Rid,
    Object,
    Callable,
    Signal,
    Dictionary,
    Array,
    PackedByteArray,
    PackedInt32Array,
    PackedInt64Array,
    PackedFloat32Array,
    PackedFloat64Array,
    PackedStringArray,
    PackedVector2Array,
    PackedVector3Array,
    PackedColorArray,
    PackedVector4Array,
    /// <summary><c>Variant::VARIANT_MAX</c>.</summary>
    VariantMax,
}

/// <summary>Godot's <c>Variant::Operator</c>.</summary>
public enum VariantOperator
{
    Equal,
    NotEqual,
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
    Add,
    Subtract,
    Multiply,
    Divide,
    Negate,
    Positive,
    Module,
    Power,
    ShiftLeft,
    ShiftRight,
    BitAnd,
    BitOr,
    BitXor,
    BitNegate,
    And,
    Or,
    Xor,
    Not,
    In,
    /// <summary><c>Variant::OP_MAX</c>.</summary>
    Max,
}

/// <summary>Godot's <c>PropertyHint</c>.</summary>
public enum PropertyHint
{
    None = 0,
    Range = 1,
    Enum = 2,
    EnumSuggestion = 3,
    ExpEasing = 4,
    Link = 5,
    Flags = 6,
    Layers2DRender = 7,
    Layers2DPhysics = 8,
    Layers2DNavigation = 9,
    Layers3DRender = 10,
    Layers3DPhysics = 11,
    Layers3DNavigation = 12,
    File = 13,
    Dir = 14,
    GlobalFile = 15,
    GlobalDir = 16,
    ResourceType = 17,
    MultilineText = 18,
    Expression = 19,
    PlaceholderText = 20,
    ColorNoAlpha = 21,
    ObjectId = 22,
    TypeString = 23,
    NodePathToEditedNode = 24,
    ObjectTooBig = 25,
    NodePathValidTypes = 26,
    SaveFile = 27,
    GlobalSaveFile = 28,
    IntIsObjectId = 29,
    IntIsPointer = 30,
    ArrayType = 31,
    LocaleId = 32,
    LocalizableString = 33,
    NodeType = 34,
    HideQuaternionEdit = 35,
    Password = 36,
    LayersAvoidance = 37,
    DictionaryType = 38,
    ToolButton = 39,
    OneShot = 40,
    GroupEnable = 42,
    InputName = 43,
    FilePath = 44,
    Max = 45,
}

/// <summary>Godot's <c>PropertyUsageFlags</c>.</summary>
[Flags]
public enum PropertyUsageFlags
{
    None = 0,
    Storage = 2,
    Editor = 4,
    Internal = 8,
    Checkable = 16,
    Checked = 32,
    Group = 64,
    Category = 128,
    Subgroup = 256,
    ClassIsBitfield = 512,
    NoInstanceState = 1024,
    RestartIfChanged = 2048,
    ScriptVariable = 4096,
    StoreIfNull = 8192,
    UpdateAllIfModified = 16384,
    ScriptDefaultValue = 32768,
    ClassIsEnum = 65536,
    NilIsVariant = 131072,
    Array = 262144,
    AlwaysDuplicate = 524288,
    NeverDuplicate = 1048576,
    HighEndGfx = 2097152,
    NodePathFromSceneRoot = 4194304,
    ResourceNotPersistent = 8388608,
    KeyingIncrements = 16777216,
    DeferredSetResource = 33554432,
    EditorInstantiateObject = 67108864,
    EditorBasicSetting = 134217728,
    ReadOnly = 268435456,
    Secret = 536870912,
    Default = Storage | Editor,
}

/// <summary>Godot's <c>MethodFlags</c>.</summary>
[Flags]
public enum MethodFlags
{
    None = 0,
    Normal = 1,
    Editor = 2,
    Const = 4,
    Virtual = 8,
    Vararg = 16,
    Static = 32,
    ObjectCore = 64,
    VirtualRequired = 128,
    Default = Normal,
}

/// <summary>
/// A value of the types the front end produces: <c>null</c>, <c>bool</c>, <c>int</c> (<see cref="long"/>), <c>float</c>
/// (<see cref="double"/>), <c>String</c>, <c>StringName</c> and <c>NodePath</c> (each a <see cref="string"/> tagged with its
/// type), <c>Dictionary</c> (<see cref="VariantDictionary"/>) and <c>Array</c> (<see cref="List{Variant}"/>). Other
/// types carry whatever object the analyzer gives them. Godot's <c>Variant</c> holds the value itself; this one boxes.
/// </summary>
public readonly struct Variant : IEquatable<Variant>
{
    private readonly object? _value;

    public Variant(VariantType type, object? value)
    {
        Type = type;
        _value = value;
    }

    public VariantType Type { get; }

    public object? Value => _value;

    public static Variant Nil => default;

    public static Variant FromBool(bool value) => new(VariantType.Bool, value);

    public static Variant FromInt(long value) => new(VariantType.Int, value);

    public static Variant FromFloat(double value) => new(VariantType.Float, value);

    public static Variant FromString(string value) => new(VariantType.String, value);

    public static Variant FromStringName(string value) => new(VariantType.StringName, value);

    public static Variant FromNodePath(string value) => new(VariantType.NodePath, value);

    public static implicit operator Variant(bool value) => FromBool(value);

    public static implicit operator Variant(long value) => FromInt(value);

    public static implicit operator Variant(int value) => FromInt(value);

    public static implicit operator Variant(double value) => FromFloat(value);

    public static implicit operator Variant(string value) => FromString(value);

    /// <summary>Godot's <c>operator int64_t()</c> for the types the front end produces.</summary>
    public long AsInt() => _value switch
    {
        long l => l,
        double d => (long)d,
        bool b => b ? 1 : 0,
        string s when Type == VariantType.String => GodotString.ToInt(s),
        _ => 0,
    };

    /// <summary>
    /// Godot's <c>operator String()</c> for the types the front end produces; a value it can't compute
    /// (<see cref="OpaqueValue"/>) reads as an empty string.
    /// </summary>
    public override string ToString() => (Type, _value) switch
    {
        (VariantType.Nil, _) => "<null>",
        (_, OpaqueValue) => "",
        (VariantType.Bool, bool b) => b ? "true" : "false",
        (VariantType.Int, long l) => l.ToString(CultureInfo.InvariantCulture),
        (VariantType.Float, double d) => GodotString.FloatToString(d),
        (VariantType.String or VariantType.StringName or VariantType.NodePath, _) => _value as string ?? "",
        _ => _value?.ToString() ?? "",
    };

    public bool Equals(Variant other) => Type == other.Type && Equals(_value, other._value);

    public override bool Equals(object? obj) => obj is Variant other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Type, _value);

    public static bool operator ==(Variant left, Variant right) => left.Equals(right);

    public static bool operator !=(Variant left, Variant right) => !left.Equals(right);

    /// <summary>Godot's <c>Variant::get_type_name()</c>.</summary>
    public static string GetTypeName(VariantType type) => type switch
    {
        VariantType.Nil => "Nil",
        VariantType.Bool => "bool",
        VariantType.Int => "int",
        VariantType.Float => "float",
        VariantType.String => "String",
        VariantType.Vector2 => "Vector2",
        VariantType.Vector2I => "Vector2i",
        VariantType.Rect2 => "Rect2",
        VariantType.Rect2I => "Rect2i",
        VariantType.Vector3 => "Vector3",
        VariantType.Vector3I => "Vector3i",
        VariantType.Transform2D => "Transform2D",
        VariantType.Vector4 => "Vector4",
        VariantType.Vector4I => "Vector4i",
        VariantType.Plane => "Plane",
        VariantType.Quaternion => "Quaternion",
        VariantType.Aabb => "AABB",
        VariantType.Basis => "Basis",
        VariantType.Transform3D => "Transform3D",
        VariantType.Projection => "Projection",
        VariantType.Color => "Color",
        VariantType.StringName => "StringName",
        VariantType.NodePath => "NodePath",
        VariantType.Rid => "RID",
        VariantType.Object => "Object",
        VariantType.Callable => "Callable",
        VariantType.Signal => "Signal",
        VariantType.Dictionary => "Dictionary",
        VariantType.Array => "Array",
        VariantType.PackedByteArray => "PackedByteArray",
        VariantType.PackedInt32Array => "PackedInt32Array",
        VariantType.PackedInt64Array => "PackedInt64Array",
        VariantType.PackedFloat32Array => "PackedFloat32Array",
        VariantType.PackedFloat64Array => "PackedFloat64Array",
        VariantType.PackedStringArray => "PackedStringArray",
        VariantType.PackedVector2Array => "PackedVector2Array",
        VariantType.PackedVector3Array => "PackedVector3Array",
        VariantType.PackedColorArray => "PackedColorArray",
        VariantType.PackedVector4Array => "PackedVector4Array",
        _ => "",
    };
}

/// <summary>A Godot <c>Dictionary</c> keyed by strings, as the parser builds one (the RPC configuration).</summary>
public sealed class VariantDictionary : Dictionary<string, Variant>
{
    public VariantDictionary()
        : base(StringComparer.Ordinal)
    {
    }
}

/// <summary>Godot's <c>PropertyInfo</c>.</summary>
public sealed class PropertyInfo
{
    public PropertyInfo()
    {
    }

    public PropertyInfo(VariantType type, string name, PropertyHint hint = PropertyHint.None, string hintString = "",
        PropertyUsageFlags usage = PropertyUsageFlags.Default, string className = "")
    {
        Type = type;
        Name = name;
        Hint = hint;
        HintString = hintString;
        Usage = usage;
        ClassName = className;
    }

    public VariantType Type { get; set; } = VariantType.Nil;

    public string Name { get; set; } = "";

    public string ClassName { get; set; } = "";

    public PropertyHint Hint { get; set; } = PropertyHint.None;

    public string HintString { get; set; } = "";

    public PropertyUsageFlags Usage { get; set; } = PropertyUsageFlags.Default;

    public PropertyInfo Clone() => (PropertyInfo)MemberwiseClone();
}

/// <summary>Godot's <c>MethodInfo</c>.</summary>
public sealed class MethodInfo
{
    public MethodInfo()
    {
    }

    public MethodInfo(string name, params PropertyInfo[] arguments)
    {
        Name = name;
        Arguments.AddRange(arguments);
    }

    public string Name { get; set; } = "";

    public PropertyInfo ReturnVal { get; set; } = new();

    public MethodFlags Flags { get; set; } = MethodFlags.Default;

    public List<PropertyInfo> Arguments { get; } = [];

    public List<Variant> DefaultArguments { get; } = [];

    public MethodInfo Clone()
    {
        var copy = new MethodInfo { Name = Name, ReturnVal = ReturnVal.Clone(), Flags = Flags };
        copy.Arguments.AddRange(Arguments.Select(a => a.Clone()));
        copy.DefaultArguments.AddRange(DefaultArguments);
        return copy;
    }
}
