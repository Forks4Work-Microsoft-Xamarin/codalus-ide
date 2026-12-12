// The values a constant expression folds to, standing in for Godot's Variant payloads (core/variant/array.h,
// dictionary.h, the math types and Object), tag 4.8-stable. Godot Engine is MIT-licensed:
// Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// The analyzer folds constants as Godot does, but it has no engine to run: numbers, strings, arrays, dictionaries and
// the components of the math types are computed; a value the port can't compute (a transform's product, a formatted
// string, a resource) is an OpaqueValue of the right type, so the analyzer still knows the expression is a constant of
// that type.

using System.Globalization;
using System.Text;

namespace Codalus.GDScript;

/// <summary>A constant of a known type whose value the port doesn't compute.</summary>
public sealed class OpaqueValue
{
    private OpaqueValue()
    {
    }

    /// <summary>The one opaque value.</summary>
    public static OpaqueValue Instance { get; } = new();

    /// <inheritdoc/>
    public override string ToString() => "<constant>";
}

/// <summary>Godot's <c>Array</c> and packed arrays as a constant value.</summary>
public sealed class GodotArray : IEquatable<GodotArray>
{
    /// <summary>The elements.</summary>
    public List<Variant> Items { get; } = [];

    /// <summary>Whether it's read-only (a constant's array is).</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>A typed array's element type (<see cref="VariantType.Nil"/> when untyped).</summary>
    public VariantType ElementType { get; set; } = VariantType.Nil;

    /// <summary>A typed array's element class (for <see cref="VariantType.Object"/>).</summary>
    public string ElementClassName { get; set; } = "";

    /// <summary>A typed array's element script, if any.</summary>
    public object? ElementScript { get; set; }

    /// <summary>Godot's <c>Array::is_typed()</c>.</summary>
    public bool IsTyped => ElementType != VariantType.Nil;

    /// <inheritdoc/>
    public bool Equals(GodotArray? other)
    {
        if (other is null || other.Items.Count != Items.Count)
        {
            return false;
        }
        for (var i = 0; i < Items.Count; i++)
        {
            if (!VariantOps.ValuesEqual(Items[i], other.Items[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GodotArray other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Items.Count;

    /// <inheritdoc/>
    public override string ToString() => "[" + string.Join(", ", Items.Select(VariantOps.Stringify)) + "]";
}

/// <summary>Godot's <c>Dictionary</c> as a constant value.</summary>
public sealed class GodotDictionary : IEquatable<GodotDictionary>
{
    /// <summary>The entries, in insertion order.</summary>
    public List<KeyValuePair<Variant, Variant>> Entries { get; } = [];

    /// <summary>Whether it's read-only (a constant's dictionary is).</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>A typed dictionary's key type (<see cref="VariantType.Nil"/> when untyped).</summary>
    public VariantType KeyType { get; set; } = VariantType.Nil;

    /// <summary>A typed dictionary's key class.</summary>
    public string KeyClassName { get; set; } = "";

    /// <summary>A typed dictionary's key script, if any.</summary>
    public object? KeyScript { get; set; }

    /// <summary>A typed dictionary's value type (<see cref="VariantType.Nil"/> when untyped).</summary>
    public VariantType ValueType { get; set; } = VariantType.Nil;

    /// <summary>A typed dictionary's value class.</summary>
    public string ValueClassName { get; set; } = "";

    /// <summary>A typed dictionary's value script, if any.</summary>
    public object? ValueScript { get; set; }

    /// <summary>Godot's <c>Dictionary::is_typed()</c>.</summary>
    public bool IsTyped => KeyType != VariantType.Nil || ValueType != VariantType.Nil;

    /// <summary>Godot's <c>Dictionary::has()</c>.</summary>
    public bool Has(Variant key) => IndexOf(key) >= 0;

    /// <summary>Godot's <c>Dictionary::getptr()</c>.</summary>
    public bool TryGetValue(Variant key, out Variant value)
    {
        var index = IndexOf(key);
        value = index >= 0 ? Entries[index].Value : default;
        return index >= 0;
    }

    /// <summary>Sets a key (Godot's <c>operator[]</c>).</summary>
    public void Set(Variant key, Variant value)
    {
        var index = IndexOf(key);
        if (index >= 0)
        {
            Entries[index] = new KeyValuePair<Variant, Variant>(Entries[index].Key, value);
        }
        else
        {
            Entries.Add(new KeyValuePair<Variant, Variant>(key, value));
        }
    }

    private int IndexOf(Variant key)
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            if (VariantOps.KeysEqual(Entries[i].Key, key))
            {
                return i;
            }
        }
        return -1;
    }

    /// <inheritdoc/>
    public bool Equals(GodotDictionary? other)
    {
        if (other is null || other.Entries.Count != Entries.Count)
        {
            return false;
        }
        foreach (var (key, value) in Entries)
        {
            if (!other.TryGetValue(key, out var otherValue) || !VariantOps.ValuesEqual(value, otherValue))
            {
                return false;
            }
        }
        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GodotDictionary other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Entries.Count;

    /// <inheritdoc/>
    public override string ToString() =>
        Entries.Count == 0 ? "{  }" : "{ " + string.Join(", ", Entries.Select(e => VariantOps.Stringify(e.Key) + ": " + VariantOps.Stringify(e.Value))) + " }";
}

/// <summary>A math type's value (vectors, rectangles, colors, transforms…) as its components.</summary>
public sealed class GodotStruct : IEquatable<GodotStruct>
{
    /// <summary>Creates a value from its components.</summary>
    public GodotStruct(double[] components)
    {
        Components = components;
    }

    /// <summary>The components, in Godot's member order (<c>x, y</c>; <c>r, g, b, a</c>; a rectangle's position, then size).</summary>
    public double[] Components { get; }

    /// <inheritdoc/>
    public bool Equals(GodotStruct? other) => other is not null && Components.AsSpan().SequenceEqual(other.Components);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GodotStruct other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Components.Length;

    /// <inheritdoc/>
    public override string ToString() =>
        "(" + string.Join(", ", Components.Select(c => GodotString.FloatToString(c))) + ")";
}

/// <summary>An object a constant holds: a script or another resource, or a native class (GDScriptNativeClass).</summary>
public sealed class GodotObject
{
    /// <summary>The object's class, such as "GDScript", "PackedScene" or "GDScriptNativeClass".</summary>
    public required string ClassName { get; init; }

    /// <summary>The object's script: the script itself for a script resource, else the script attached to it.</summary>
    public IScriptType? Script { get; init; }

    /// <summary>Whether the object is a script resource (Godot's <c>Ref&lt;Script&gt;(value).is_valid()</c>).</summary>
    public bool IsScriptResource { get; init; }

    /// <summary>The native class a <c>GDScriptNativeClass</c> stands for.</summary>
    public string NativeClassName { get; init; } = "";

    /// <summary>The resource's path, for a loaded resource.</summary>
    public string Path { get; init; } = "";

    /// <inheritdoc/>
    public override string ToString() => Path.Length > 0 ? $"<{ClassName}:{Path}>" : $"<{ClassName}>";
}

/// <summary>Helpers on constant values.</summary>
public static partial class VariantOps
{
    /// <summary>A constant of <paramref name="type"/> whose value isn't computed.</summary>
    public static Variant Opaque(VariantType type) => type switch
    {
        VariantType.Nil => default,
        _ => new Variant(type, OpaqueValue.Instance),
    };

    /// <summary>Whether a value is one the port doesn't compute.</summary>
    public static bool IsOpaque(Variant value) => value.Value is OpaqueValue;

    /// <summary>The number of components of a math type, or 0.</summary>
    public static int ComponentCount(VariantType type) => type switch
    {
        VariantType.Vector2 or VariantType.Vector2I => 2,
        VariantType.Vector3 or VariantType.Vector3I => 3,
        VariantType.Rect2 or VariantType.Rect2I or VariantType.Vector4 or VariantType.Vector4I or VariantType.Plane
            or VariantType.Quaternion or VariantType.Color => 4,
        VariantType.Transform2D or VariantType.Aabb => 6,
        VariantType.Basis => 9,
        VariantType.Transform3D => 12,
        VariantType.Projection => 16,
        _ => 0,
    };

    /// <summary>Whether the math type has integer components.</summary>
    public static bool IsIntegerVector(VariantType type) =>
        type is VariantType.Vector2I or VariantType.Vector3I or VariantType.Vector4I or VariantType.Rect2I;

    /// <summary>Whether the type is one of the packed arrays.</summary>
    public static bool IsPackedArray(VariantType type) => type >= VariantType.PackedByteArray && type < VariantType.VariantMax;

    /// <summary>A packed array's element type.</summary>
    public static VariantType PackedElementType(VariantType type) => type switch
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

    /// <summary>The default value of a type (Godot's <c>Variant::construct</c> with no arguments).</summary>
    public static Variant DefaultValue(VariantType type)
    {
        switch (type)
        {
            case VariantType.Nil:
                return default;
            case VariantType.Bool:
                return false;
            case VariantType.Int:
                return 0L;
            case VariantType.Float:
                return 0.0;
            case VariantType.String:
                return "";
            case VariantType.StringName:
                return Variant.FromStringName("");
            case VariantType.NodePath:
                return Variant.FromNodePath("");
            case VariantType.Array:
                return new Variant(type, new GodotArray());
            case VariantType.Dictionary:
                return new Variant(type, new GodotDictionary());
            case VariantType.Object:
                return default;
        }
        if (IsPackedArray(type))
        {
            return new Variant(type, new GodotArray { ElementType = PackedElementType(type) });
        }
        var count = ComponentCount(type);
        if (count > 0)
        {
            var components = new double[count];
            switch (type)
            {
                case VariantType.Quaternion:
                    components[3] = 1;
                    break;
                case VariantType.Color:
                    components[3] = 1;
                    break;
                case VariantType.Transform2D:
                    components[0] = components[3] = 1;
                    break;
                case VariantType.Basis:
                    components[0] = components[4] = components[8] = 1;
                    break;
                case VariantType.Transform3D:
                    components[0] = components[4] = components[8] = 1;
                    break;
                case VariantType.Projection:
                    components[0] = components[5] = components[10] = components[15] = 1;
                    break;
            }
            return new Variant(type, new GodotStruct(components));
        }
        return Opaque(type);
    }

    /// <summary>Godot's <c>Variant::is_zero()</c> negated (<c>booleanize</c>).</summary>
    public static bool Booleanize(Variant value) => value.Value switch
    {
        null => false,
        OpaqueValue => true,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0,
        GodotArray a => a.Items.Count > 0,
        GodotDictionary d => d.Entries.Count > 0,
        GodotStruct s => !s.Equals((GodotStruct?)DefaultValue(value.Type).Value),
        _ => true,
    };

    /// <summary>Equality of two constants as Godot's <c>==</c> on the same types, numbers compared across int and float.</summary>
    public static bool ValuesEqual(Variant a, Variant b)
    {
        if (a.Value is long la && b.Value is double db)
        {
            return la == db;
        }
        if (a.Value is double da && b.Value is long lb)
        {
            return da == lb;
        }
        if (IsStringLike(a.Type) && IsStringLike(b.Type) && a.Type != VariantType.NodePath && b.Type != VariantType.NodePath)
        {
            return a.ToString() == b.ToString();
        }
        return a.Type == b.Type && Equals(a.Value, b.Value);
    }

    // Dictionary keys: String and StringName are the same key, other types are compared strictly.
    internal static bool KeysEqual(Variant a, Variant b)
    {
        if (IsStringLike(a.Type) && IsStringLike(b.Type) && a.Type != VariantType.NodePath && b.Type != VariantType.NodePath)
        {
            return a.ToString() == b.ToString();
        }
        return a.Type == b.Type && Equals(a.Value, b.Value);
    }

    internal static bool IsStringLike(VariantType type) =>
        type is VariantType.String or VariantType.StringName or VariantType.NodePath;

    /// <summary>A value as Godot's <c>str()</c> writes it inside a container (strings quoted).</summary>
    public static string Stringify(Variant value) => value.Type switch
    {
        VariantType.String => "\"" + value + "\"",
        VariantType.StringName => "&\"" + value + "\"",
        VariantType.NodePath => "^\"" + value + "\"",
        _ => value.ToString(),
    };

    /// <summary>A value as Godot's <c>String(Variant)</c> writes it.</summary>
    public static string ToGodotString(Variant value) => value.Value switch
    {
        null => "<null>",
        GodotStruct s when IsIntegerVector(value.Type) =>
            "(" + string.Join(", ", s.Components.Select(c => ((long)c).ToString(CultureInfo.InvariantCulture))) + ")",
        _ => value.ToString(),
    };

    internal static string JoinComponents(IEnumerable<double> components, bool integer)
    {
        var builder = new StringBuilder();
        foreach (var c in components)
        {
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }
            builder.Append(integer ? ((long)c).ToString(CultureInfo.InvariantCulture) : GodotString.FloatToString(c));
        }
        return builder.ToString();
    }
}
