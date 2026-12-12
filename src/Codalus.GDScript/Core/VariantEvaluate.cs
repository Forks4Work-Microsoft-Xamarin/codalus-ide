// Ported from Godot Engine's core/variant/variant.cpp (can_convert, can_convert_strict, is_type_shared) and
// variant_op.h (the operator evaluators), tag 4.8-stable. Godot Engine is MIT-licensed:
// Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public static partial class VariantOps
{
    /// <summary>
    /// Godot's <c>Variant::evaluate()</c> on constants. Returns the result; <paramref name="valid"/> is false where Godot's
    /// evaluator fails (no operator for the types, division or modulo by zero, a negative shift), and then the result is
    /// Godot's error text.
    /// </summary>
    public static Variant Evaluate(VariantOperator op, Variant a, Variant b, out bool valid)
    {
        if (!TryGetOperator(op, a.Type, b.Type, out var returnType, out var evaluator))
        {
            valid = false;
            return default;
        }

        valid = true;
        switch (evaluator)
        {
            case Evaluator.AlwaysTrue:
                return true;
            case Evaluator.AlwaysFalse:
                return false;
            case Evaluator.Not:
                return IsOpaque(a) ? Opaque(VariantType.Bool) : !Booleanize(a);
            case Evaluator.And:
            case Evaluator.Or:
            case Evaluator.Xor:
            {
                if (IsOpaque(a) || IsOpaque(b))
                {
                    return Opaque(VariantType.Bool);
                }
                var l = Booleanize(a);
                var r = Booleanize(b);
                return evaluator switch
                {
                    Evaluator.And => l && r,
                    Evaluator.Or => l || r,
                    _ => l != r,
                };
            }
        }

        if (IsOpaque(a) || IsOpaque(b))
        {
            return CheckOpaque(evaluator, returnType, a, b, ref valid);
        }

        switch (evaluator)
        {
            case Evaluator.Equal:
                return ValuesEqual(a, b);
            case Evaluator.NotEqual:
                return !ValuesEqual(a, b);
            case Evaluator.Less:
            case Evaluator.LessEqual:
            case Evaluator.Greater:
            case Evaluator.GreaterEqual:
            {
                var c = Compare(a, b);
                if (c == null)
                {
                    return Opaque(VariantType.Bool);
                }
                return evaluator switch
                {
                    Evaluator.Less => c < 0,
                    Evaluator.LessEqual => c <= 0,
                    Evaluator.Greater => c > 0,
                    _ => c >= 0,
                };
            }
            case Evaluator.StringConcat:
                return a.ToString() + b.ToString();
            case Evaluator.InStringFind:
                return b.ToString().Contains(a.ToString(), StringComparison.Ordinal);
            case Evaluator.InArrayFind:
                return b.Value is GodotArray array && array.Items.Any(item => ValuesEqual(item, a));
            case Evaluator.InDictionaryHas:
                return b.Value is GodotDictionary dictionary && dictionary.Has(a);
            case Evaluator.AddArray:
            {
                var left = (GodotArray)a.Value!;
                var right = (GodotArray)b.Value!;
                var result = new GodotArray();
                if (left.IsTyped && left.ElementType == right.ElementType && left.ElementClassName == right.ElementClassName)
                {
                    result.ElementType = left.ElementType;
                    result.ElementClassName = left.ElementClassName;
                    result.ElementScript = left.ElementScript;
                }
                result.Items.AddRange(left.Items);
                result.Items.AddRange(right.Items);
                return new Variant(VariantType.Array, result);
            }
            case Evaluator.AppendArray:
            {
                var left = (GodotArray)a.Value!;
                var right = (GodotArray)b.Value!;
                var result = new GodotArray { ElementType = left.ElementType };
                result.Items.AddRange(left.Items);
                result.Items.AddRange(right.Items);
                return new Variant(returnType, result);
            }
            case Evaluator.DivNZ:
            case Evaluator.ModNZ:
                if (IsZeroDivisor(b))
                {
                    valid = false;
                    return evaluator == Evaluator.DivNZ ? "Division by zero error" : "Modulo by zero error";
                }
                break;
            case Evaluator.ShiftLeft:
            case Evaluator.ShiftRight:
            {
                var l = (long)a.Value!;
                var r = (long)b.Value!;
                if (l < 0 || r < 0)
                {
                    valid = false;
                    return "Invalid operands for bit shifting. Only positive operands are supported.";
                }
                return evaluator == Evaluator.ShiftLeft ? unchecked(l << (int)(r & 63)) : l >> (int)(r & 63);
            }
            case Evaluator.BitAnd:
                return (long)a.Value! & (long)b.Value!;
            case Evaluator.BitOr:
                return (long)a.Value! | (long)b.Value!;
            case Evaluator.BitXor:
                return (long)a.Value! ^ (long)b.Value!;
            case Evaluator.BitNeg:
                return ~(long)a.Value!;
            case Evaluator.ObjectHasProperty:
            // TODO(issue): port String::sprintf so `"%d" % [1]` folds (and a bad format string is an error, as in Godot).
            case Evaluator.StringFormat:
            case Evaluator.XForm:
            case Evaluator.XFormInv:
                return Opaque(returnType);
        }

        return Arithmetic(evaluator, returnType, a, b);
    }

    // An opaque operand can't fold, but a division by a known zero still fails as in Godot.
    private static Variant CheckOpaque(Evaluator evaluator, VariantType returnType, Variant a, Variant b, ref bool valid)
    {
        if ((evaluator is Evaluator.DivNZ or Evaluator.ModNZ) && !IsOpaque(b) && IsZeroDivisor(b))
        {
            valid = false;
            return evaluator == Evaluator.DivNZ ? "Division by zero error" : "Modulo by zero error";
        }
        return Opaque(returnType);
    }

    private static bool IsZeroDivisor(Variant b) => b.Value switch
    {
        long l => l == 0,
        double d => d == 0,
        GodotStruct s => s.Components.Any(c => c == 0),
        _ => false,
    };

    private static int? Compare(Variant a, Variant b)
    {
        switch (a.Value, b.Value)
        {
            case (long l, long r):
                return l.CompareTo(r);
            case (long l, double r):
                return ((double)l).CompareTo(r);
            case (double l, long r):
                return l.CompareTo(r);
            case (double l, double r):
                return l < r ? -1 : l > r ? 1 : l == r ? 0 : 1;
            case (bool l, bool r):
                return l.CompareTo(r);
            case (string l, string r):
                return string.CompareOrdinal(l, r);
            case (GodotStruct l, GodotStruct r) when l.Components.Length == r.Components.Length:
                for (var i = 0; i < l.Components.Length; i++)
                {
                    if (l.Components[i] != r.Components[i])
                    {
                        return l.Components[i] < r.Components[i] ? -1 : 1;
                    }
                }
                return 0;
            default:
                return null;
        }
    }

    private static Variant Arithmetic(Evaluator evaluator, VariantType returnType, Variant a, Variant b)
    {
        switch (a.Value, b.Value)
        {
            case (long l, long r) when returnType == VariantType.Int:
                return evaluator switch
                {
                    Evaluator.Add => unchecked(l + r),
                    Evaluator.Sub => unchecked(l - r),
                    Evaluator.Mul => unchecked(l * r),
                    Evaluator.DivNZ => r == -1 ? unchecked(-l) : l / r,
                    Evaluator.ModNZ => r == -1 ? 0L : l % r,
                    Evaluator.Pow => (long)Math.Pow(l, r),
                    _ => Opaque(returnType),
                };
            case (long or double, long or double) when returnType == VariantType.Float:
            {
                var l = System.Convert.ToDouble(a.Value, System.Globalization.CultureInfo.InvariantCulture);
                var r = System.Convert.ToDouble(b.Value, System.Globalization.CultureInfo.InvariantCulture);
                return evaluator switch
                {
                    Evaluator.Add => l + r,
                    Evaluator.Sub => l - r,
                    Evaluator.Mul => l * r,
                    Evaluator.Div or Evaluator.DivNZ => l / r,
                    Evaluator.ModNZ => l % r,
                    Evaluator.Pow => Math.Pow(l, r),
                    _ => Opaque(returnType),
                };
            }
            case (long l, null) when evaluator == Evaluator.Neg:
                return unchecked(-l);
            case (double d, null) when evaluator == Evaluator.Neg:
                return -d;
            case (long or double, null) when evaluator == Evaluator.Pos:
                return a;
            case (GodotStruct s, null) when evaluator == Evaluator.Neg:
                return new Variant(a.Type, new GodotStruct([.. s.Components.Select(c => -c)]));
            case (GodotStruct, null) when evaluator == Evaluator.Pos:
                return a;
            case (GodotStruct l, GodotStruct r) when IsComponentWise(a.Type) && l.Components.Length == r.Components.Length && returnType == a.Type:
                return ComponentWise(evaluator, returnType, l.Components, r.Components);
            case (GodotStruct l, long or double) when IsComponentWise(a.Type) && returnType == a.Type:
            {
                var r = System.Convert.ToDouble(b.Value, System.Globalization.CultureInfo.InvariantCulture);
                return ComponentWise(evaluator, returnType, l.Components, [.. l.Components.Select(_ => r)]);
            }
            case (long or double, GodotStruct r) when IsComponentWise(b.Type) && returnType == b.Type:
            {
                var l = System.Convert.ToDouble(a.Value, System.Globalization.CultureInfo.InvariantCulture);
                return ComponentWise(evaluator, returnType, [.. r.Components.Select(_ => l)], r.Components);
            }
        }
        return Opaque(returnType);
    }

    private static bool IsComponentWise(VariantType type) =>
        type is VariantType.Vector2 or VariantType.Vector2I or VariantType.Vector3 or VariantType.Vector3I
            or VariantType.Vector4 or VariantType.Vector4I or VariantType.Color;

    private static Variant ComponentWise(Evaluator evaluator, VariantType type, double[] l, double[] r)
    {
        var integer = IsIntegerVector(type);
        var result = new double[l.Length];
        for (var i = 0; i < l.Length; i++)
        {
            double value;
            switch (evaluator)
            {
                case Evaluator.Add:
                    value = l[i] + r[i];
                    break;
                case Evaluator.Sub:
                    value = l[i] - r[i];
                    break;
                case Evaluator.Mul:
                    value = l[i] * r[i];
                    break;
                case Evaluator.Div:
                case Evaluator.DivNZ:
                    value = integer ? Math.Truncate(l[i] / r[i]) : l[i] / r[i];
                    break;
                case Evaluator.ModNZ:
                    value = l[i] % r[i];
                    break;
                default:
                    return Opaque(type);
            }
            result[i] = integer ? Math.Truncate(value) : value;
        }
        return new Variant(type, new GodotStruct(result));
    }

    /// <summary>Godot's <c>Variant::is_type_shared()</c>: types held by reference.</summary>
    public static bool IsTypeShared(VariantType type) =>
        type is VariantType.Object or VariantType.Dictionary or VariantType.Array || IsPackedArray(type);

    /// <summary>Godot's <c>Variant::can_convert()</c>.</summary>
    public static bool CanConvert(VariantType from, VariantType to)
    {
        if (from == to || to == VariantType.Nil)
        {
            return true;
        }
        if (from == VariantType.Nil)
        {
            return to == VariantType.Object;
        }
        if (to == VariantType.String)
        {
            return from != VariantType.Object;
        }
        return to switch
        {
            VariantType.Bool => from is VariantType.Int or VariantType.Float or VariantType.String,
            VariantType.Int => from is VariantType.Bool or VariantType.Float or VariantType.String,
            VariantType.Float => from is VariantType.Bool or VariantType.Int or VariantType.String,
            _ => CanConvertCommon(from, to),
        };
    }

    /// <summary>Godot's <c>Variant::can_convert_strict()</c>.</summary>
    public static bool CanConvertStrict(VariantType from, VariantType to)
    {
        if (from == to || to == VariantType.Nil)
        {
            return true;
        }
        if (from == VariantType.Nil)
        {
            return to == VariantType.Object;
        }
        return to switch
        {
            VariantType.Bool => from is VariantType.Int or VariantType.Float,
            VariantType.Int => from is VariantType.Bool or VariantType.Float,
            VariantType.Float => from is VariantType.Bool or VariantType.Int,
            VariantType.String => from is VariantType.NodePath or VariantType.StringName,
            _ => CanConvertCommon(from, to),
        };
    }

    private static bool CanConvertCommon(VariantType from, VariantType to) => to switch
    {
        VariantType.Vector2 => from == VariantType.Vector2I,
        VariantType.Vector2I => from == VariantType.Vector2,
        VariantType.Rect2 => from == VariantType.Rect2I,
        VariantType.Rect2I => from == VariantType.Rect2,
        VariantType.Transform2D => from == VariantType.Transform3D,
        VariantType.Vector3 => from == VariantType.Vector3I,
        VariantType.Vector3I => from == VariantType.Vector3,
        VariantType.Vector4 => from == VariantType.Vector4I,
        VariantType.Vector4I => from == VariantType.Vector4,
        VariantType.Quaternion => from == VariantType.Basis,
        VariantType.Basis => from == VariantType.Quaternion,
        VariantType.Transform3D => from is VariantType.Transform2D or VariantType.Quaternion or VariantType.Basis or VariantType.Projection,
        VariantType.Projection => from == VariantType.Transform3D,
        VariantType.Color => from is VariantType.String or VariantType.Int,
        VariantType.Rid => from == VariantType.Object,
        VariantType.Object => false,
        VariantType.StringName => from == VariantType.String,
        VariantType.NodePath => from == VariantType.String,
        VariantType.Array => IsPackedArray(from),
        _ when IsPackedArray(to) => from == VariantType.Array,
        _ => false,
    };

    /// <summary>
    /// Converts a constant to another type as Godot's conversion constructors do, where the port can compute it; else an
    /// opaque value of <paramref name="to"/>.
    /// </summary>
    public static Variant Convert(Variant value, VariantType to)
    {
        if (value.Type == to)
        {
            return value;
        }
        if (IsOpaque(value))
        {
            return Opaque(to);
        }
        switch (to)
        {
            case VariantType.Bool:
                return value.Value switch
                {
                    long l => l != 0,
                    double d => d != 0,
                    string text => text.Length > 0,
                    _ => Opaque(to),
                };
            case VariantType.Int:
                return value.Value switch
                {
                    bool b => b ? 1L : 0L,
                    double d => DoubleToInt(d),
                    string text => GodotString.ToInt(text),
                    _ => Opaque(to),
                };
            case VariantType.Float:
                return value.Value switch
                {
                    bool b => b ? 1.0 : 0.0,
                    long l => (double)l,
                    string text => GodotString.ToFloat(text),
                    _ => Opaque(to),
                };
            case VariantType.String:
                return ToGodotString(value);
            case VariantType.StringName:
                return Variant.FromStringName(value.ToString());
            case VariantType.NodePath:
                return Variant.FromNodePath(value.ToString());
        }
        if (value.Value is GodotStruct s && ComponentCount(to) == s.Components.Length && ComponentCount(to) > 0)
        {
            var integer = IsIntegerVector(to);
            return new Variant(to, new GodotStruct([.. s.Components.Select(c => integer ? Math.Truncate(c) : c)]));
        }
        if (value.Value is GodotArray array && (to == VariantType.Array || IsPackedArray(to)))
        {
            var result = new GodotArray { ElementType = to == VariantType.Array ? VariantType.Nil : PackedElementType(to) };
            result.Items.AddRange(array.Items);
            return new Variant(to, result);
        }
        return Opaque(to);
    }

    private static long DoubleToInt(double d)
    {
        if (double.IsNaN(d))
        {
            return 0;
        }
        if (d >= long.MaxValue)
        {
            return long.MaxValue;
        }
        if (d <= long.MinValue)
        {
            return long.MinValue;
        }
        return (long)d;
    }
}
