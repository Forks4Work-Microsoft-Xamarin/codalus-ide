// Ported from Godot Engine's core/variant/variant_utility.cpp (the utility functions' kinds, argument checks and the
// math functions the analyzer folds) and modules/gdscript/gdscript_utility_functions.cpp (GDScript's own utility
// functions), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

using System.Globalization;

namespace Codalus.GDScript;

/// <summary>Godot's <c>Callable::CallError</c>.</summary>
public struct CallError
{
    /// <summary>Godot's <c>Callable::CallError::Error</c>.</summary>
    public enum ErrorKind
    {
        Ok,
        InvalidMethod,
        InvalidArgument,
        TooManyArguments,
        TooFewArguments,
        InstanceIsNull,
        MethodNotConst,
    }

    /// <summary>What went wrong.</summary>
    public ErrorKind Error;

    /// <summary>The argument that's wrong.</summary>
    public int Argument;

    /// <summary>The expected type (as an int), or the expected argument count.</summary>
    public int Expected;
}

/// <summary>Godot's <c>Variant::UtilityFunctionType</c>.</summary>
public enum UtilityFunctionType
{
    Math,
    Random,
    General,
}

public sealed partial class GodotApiEnvironment
{
    private static readonly HashSet<string> s_mathFunctions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "sinh", "cosh", "tanh", "asin", "acos", "atan", "atan2", "asinh", "acosh", "atanh", "sqrt",
        "fmod", "fposmod", "posmod", "floor", "floorf", "floori", "ceil", "ceilf", "ceili", "round", "roundf", "roundi",
        "abs", "absf", "absi", "sign", "signf", "signi", "snapped", "snappedf", "snappedi", "pow", "log", "exp", "is_nan",
        "is_inf", "is_equal_approx", "is_zero_approx", "is_finite", "ease", "step_decimals", "lerp", "lerpf",
        "cubic_interpolate", "cubic_interpolate_angle", "cubic_interpolate_in_time", "cubic_interpolate_angle_in_time",
        "bezier_interpolate", "bezier_derivative", "angle_difference", "lerp_angle", "inverse_lerp", "remap",
        "smoothstep", "move_toward", "rotate_toward", "deg_to_rad", "rad_to_deg", "linear_to_db", "db_to_linear", "wrap",
        "wrapi", "wrapf", "max", "maxi", "maxf", "min", "mini", "minf", "clamp", "clampi", "clampf", "nearest_po2",
        "pingpong",
    };

    private static readonly HashSet<string> s_randomFunctions = new(StringComparer.Ordinal)
    {
        "randomize", "randi", "randf", "randi_range", "randf_range", "randfn", "seed", "rand_from_seed",
    };

    // GDScriptUtilityFunctions: the functions that run at compile time with constant arguments.
    private static readonly HashSet<string> s_constantGDScriptFunctions = new(StringComparer.Ordinal)
    {
        "convert", "type_exists", "char", "ord", "Color8", "len", "is_instance_of",
    };

    /// <summary>Godot's <c>Variant::has_utility_function()</c>.</summary>
    public bool HasUtilityFunction(string name) => Api.GlobalScope.GetMethod(name) != null;

    /// <summary>Godot's <c>Variant::get_utility_function_type()</c>.</summary>
    public static UtilityFunctionType GetUtilityFunctionType(string name) =>
        s_mathFunctions.Contains(name) ? UtilityFunctionType.Math
        : s_randomFunctions.Contains(name) ? UtilityFunctionType.Random
        : UtilityFunctionType.General;

    /// <summary>Godot's <c>Variant::get_utility_function_info()</c>.</summary>
    public MethodInfo? GetUtilityFunctionInfo(string name)
    {
        if (!_utilityInfos.TryGetValue("v:" + name, out var info))
        {
            var method = Api.GlobalScope.GetMethod(name);
            info = method == null ? null : ToMethodInfo(method, method.Parameters, method.ReturnType, MethodFlagsOf(method));
            _utilityInfos["v:" + name] = info;
        }
        return info?.Clone();
    }

    /// <summary>Godot's <c>GDScriptUtilityFunctions::function_exists()</c>.</summary>
    public bool GDScriptFunctionExists(string name) => name is not ("assert" or "preload") && Api.GDScript.GetMethod(name) != null;

    /// <summary>Godot's <c>GDScriptUtilityFunctions::is_function_constant()</c>.</summary>
    public static bool IsGDScriptFunctionConstant(string name) => s_constantGDScriptFunctions.Contains(name);

    /// <summary>Godot's <c>GDScriptUtilityFunctions::get_function_info()</c>.</summary>
    public MethodInfo? GetGDScriptFunctionInfo(string name)
    {
        if (!GDScriptFunctionExists(name))
        {
            return null;
        }
        if (!_utilityInfos.TryGetValue("g:" + name, out var info))
        {
            var method = Api.GDScript.GetMethod(name)!;
            info = ToMethodInfo(method, method.Parameters, method.ReturnType, MethodFlagsOf(method));
            _utilityInfos["g:" + name] = info;
        }
        return info?.Clone();
    }

    /// <summary>The utility functions (Godot's and GDScript's), for completion.</summary>
    public IEnumerable<string> UtilityFunctions =>
        Api.GlobalScope.Methods.Select(m => m.Name).Concat(Api.GDScript.Methods.Select(m => m.Name).Where(GDScriptFunctionExists));

    /// <summary>
    /// Godot's <c>Variant::call_utility_function()</c> on constant arguments, for the math functions the analyzer folds.
    /// The result is computed where the port can, else an opaque value of the function's type; argument errors are Godot's.
    /// </summary>
    public Variant CallUtilityFunction(string name, IReadOnlyList<Variant> args, out CallError error)
    {
        error = default;
        var info = GetUtilityFunctionInfo(name);
        if (info == null)
        {
            error.Error = CallError.ErrorKind.InvalidMethod;
            return default;
        }
        var isVararg = (info.Flags & MethodFlags.Vararg) != 0;
        if (!isVararg && args.Count < info.Arguments.Count)
        {
            error.Error = CallError.ErrorKind.TooFewArguments;
            error.Expected = info.Arguments.Count;
            return default;
        }
        if (!isVararg && args.Count > info.Arguments.Count)
        {
            error.Error = CallError.ErrorKind.TooManyArguments;
            error.Expected = info.Arguments.Count;
            return default;
        }
        if (!isVararg)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var expected = info.Arguments[i].Type;
                if (expected != VariantType.Nil && !VariantOps.CanConvertStrict(args[i].Type, expected))
                {
                    error.Error = CallError.ErrorKind.InvalidArgument;
                    error.Argument = i;
                    error.Expected = (int)expected;
                    return default;
                }
            }
        }

        var converted = new Variant[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            converted[i] = !isVararg && info.Arguments[i].Type != VariantType.Nil ? VariantOps.Convert(args[i], info.Arguments[i].Type) : args[i];
        }
        var returnType = info.ReturnVal.Type;
        return MathFunction(name, converted, returnType, ref error);
    }

    private static readonly string s_numberOrVector = "Argument \"x\" must be \"int\", \"float\", \"Vector2\", \"Vector2i\", \"Vector3\", \"Vector3i\", \"Vector4\", or \"Vector4i\".";

    private static bool IsNumberOrVector(VariantType type) =>
        type is VariantType.Int or VariantType.Float or VariantType.Vector2 or VariantType.Vector2I or VariantType.Vector3
            or VariantType.Vector3I or VariantType.Vector4 or VariantType.Vector4I;

    private static Variant InvalidArgument(ref CallError error, int argument, VariantType expected, string message = "")
    {
        error.Error = CallError.ErrorKind.InvalidArgument;
        error.Argument = argument;
        error.Expected = (int)expected;
        return message.Length > 0 ? (Variant)message : default;
    }

    private static double D(Variant v) => v.Value switch
    {
        long l => l,
        double d => d,
        bool b => b ? 1 : 0,
        _ => double.NaN,
    };

    private static Variant MathFunction(string name, Variant[] a, VariantType returnType, ref CallError error)
    {
        bool AnyOpaque() => a.Any(VariantOps.IsOpaque);

        switch (name)
        {
            case "floor":
            case "ceil":
            case "round":
            case "abs":
            case "sign":
            {
                if (!IsNumberOrVector(a[0].Type))
                {
                    return InvalidArgument(ref error, 0, VariantType.Nil, s_numberOrVector);
                }
                if (AnyOpaque())
                {
                    return VariantOps.Opaque(a[0].Type);
                }
                Func<double, double> f = name switch
                {
                    "floor" => Math.Floor,
                    "ceil" => Math.Ceiling,
                    "round" => x => Math.Round(x, MidpointRounding.AwayFromZero),
                    "abs" => Math.Abs,
                    _ => x => x > 0 ? 1 : x < 0 ? -1 : 0,
                };
                return a[0].Value switch
                {
                    long l => (long)f(l),
                    double d => f(d),
                    GodotStruct s => new Variant(a[0].Type, new GodotStruct([.. s.Components.Select(f)])),
                    _ => VariantOps.Opaque(a[0].Type),
                };
            }
            case "snapped":
                if (!IsNumberOrVector(a[0].Type))
                {
                    return InvalidArgument(ref error, 0, VariantType.Nil, s_numberOrVector);
                }
                if (a[0].Type != a[1].Type)
                {
                    if (a[1].Type is not (VariantType.Int or VariantType.Float))
                    {
                        return InvalidArgument(ref error, 1, VariantType.Nil, "Argument \"step\" must be \"int\" or \"float\".");
                    }
                }
                if (AnyOpaque() || a[0].Type is not (VariantType.Int or VariantType.Float))
                {
                    return VariantOps.Opaque(a[0].Type);
                }
                {
                    var step = D(a[1]);
                    var snapped = step != 0 ? Math.Floor((D(a[0]) / step) + 0.5) * step : D(a[0]);
                    return a[0].Type == VariantType.Int && a[1].Type == VariantType.Int ? (long)snapped : snapped;
                }
            case "lerp":
                if (a[0].Type is not (VariantType.Int or VariantType.Float or VariantType.Vector2 or VariantType.Vector3
                    or VariantType.Vector4 or VariantType.Quaternion or VariantType.Basis or VariantType.Color
                    or VariantType.Transform2D or VariantType.Transform3D))
                {
                    return InvalidArgument(ref error, 0, VariantType.Nil,
                        "Argument \"from\" must be \"int\", \"float\", \"Vector2\", \"Vector3\", \"Vector4\", \"Color\", \"Quaternion\", \"Basis\", \"Transform2D\", or \"Transform3D\".");
                }
                if (a[0].Type != a[1].Type)
                {
                    return InvalidArgument(ref error, 1, a[0].Type);
                }
                if (AnyOpaque() || a[0].Type is not (VariantType.Int or VariantType.Float))
                {
                    return VariantOps.Opaque(a[0].Type is VariantType.Int ? VariantType.Float : a[0].Type);
                }
                return D(a[0]) + ((D(a[1]) - D(a[0])) * D(a[2]));
            case "wrap":
                for (var i = 0; i < 3; i++)
                {
                    if (a[i].Type is not (VariantType.Int or VariantType.Float))
                    {
                        return InvalidArgument(ref error, i, i == 0 ? VariantType.Float : a[0].Type);
                    }
                }
                if (AnyOpaque())
                {
                    return VariantOps.Opaque(a[0].Type);
                }
                if (a[0].Type == VariantType.Int && a[1].Type == VariantType.Int && a[2].Type == VariantType.Int)
                {
                    return WrapI((long)a[0].Value!, (long)a[1].Value!, (long)a[2].Value!);
                }
                return WrapF(D(a[0]), D(a[1]), D(a[2]));
            case "max":
            case "min":
            {
                if (a.Length < 2)
                {
                    error.Error = CallError.ErrorKind.TooFewArguments;
                    error.Expected = 2;
                    return default;
                }
                var best = a[0];
                for (var i = 0; i < a.Length; i++)
                {
                    if (a[i].Type is not (VariantType.Int or VariantType.Float))
                    {
                        return InvalidArgument(ref error, i, VariantType.Float);
                    }
                    if (i == 0)
                    {
                        continue;
                    }
                    if (VariantOps.IsOpaque(a[i]) || VariantOps.IsOpaque(best))
                    {
                        best = VariantOps.Opaque(best.Type);
                        continue;
                    }
                    if (name == "max" ? D(best) < D(a[i]) : D(best) > D(a[i]))
                    {
                        best = a[i];
                    }
                }
                return best;
            }
            case "clamp":
            {
                if (AnyOpaque())
                {
                    return VariantOps.Opaque(a[0].Type);
                }
                var value = a[0];
                var bad = false;
                // Godot: value = x < min ? min : x; then value > max ? max : value, through Variant's operators.
                var less = VariantOps.Evaluate(VariantOperator.Less, value, a[1], out var valid);
                if (!valid)
                {
                    bad = true;
                }
                else if (VariantOps.Booleanize(less))
                {
                    value = a[1];
                }
                var greater = VariantOps.Evaluate(VariantOperator.Greater, value, a[2], out valid);
                if (!valid || bad)
                {
                    return InvalidArgument(ref error, bad ? 1 : 2, a[0].Type);
                }
                if (VariantOps.Booleanize(greater))
                {
                    value = a[2];
                }
                return value;
            }
        }

        if (AnyOpaque() || a.Any(v => v.Value is not (long or double or bool)))
        {
            return VariantOps.Opaque(returnType);
        }

        double R(int i) => D(a[i]);
        long I(int i) => a[i].Value is long l ? l : (long)D(a[i]);

        Variant result = name switch
        {
            "sin" => Math.Sin(R(0)),
            "cos" => Math.Cos(R(0)),
            "tan" => Math.Tan(R(0)),
            "sinh" => Math.Sinh(R(0)),
            "cosh" => Math.Cosh(R(0)),
            "tanh" => Math.Tanh(R(0)),
            "asin" => Math.Asin(Math.Clamp(R(0), -1, 1)),
            "acos" => Math.Acos(Math.Clamp(R(0), -1, 1)),
            "atan" => Math.Atan(R(0)),
            "atan2" => Math.Atan2(R(0), R(1)),
            "asinh" => Math.Asinh(R(0)),
            "acosh" => Math.Acosh(R(0)),
            "atanh" => Math.Atanh(R(0)),
            "sqrt" => Math.Sqrt(R(0)),
            "fmod" => R(0) % R(1),
            "fposmod" => FPosMod(R(0), R(1)),
            "posmod" => I(1) == 0 ? VariantOps.Opaque(VariantType.Int) : PosMod(I(0), I(1)),
            "floorf" => Math.Floor(R(0)),
            "floori" => (long)Math.Floor(R(0)),
            "ceilf" => Math.Ceiling(R(0)),
            "ceili" => (long)Math.Ceiling(R(0)),
            "roundf" => Math.Round(R(0), MidpointRounding.AwayFromZero),
            "roundi" => (long)Math.Round(R(0), MidpointRounding.AwayFromZero),
            "absf" => Math.Abs(R(0)),
            "absi" => I(0) == long.MinValue ? long.MinValue : Math.Abs(I(0)),
            "signf" => R(0) > 0 ? 1.0 : R(0) < 0 ? -1.0 : 0.0,
            "signi" => (long)Math.Sign(I(0)),
            "snappedf" => R(1) != 0 ? Math.Floor((R(0) / R(1)) + 0.5) * R(1) : R(0),
            "snappedi" => R(1) != 0 ? (long)(Math.Floor((R(0) / R(1)) + 0.5) * R(1)) : (long)R(0),
            "pow" => Math.Pow(R(0), R(1)),
            "log" => Math.Log(R(0)),
            "exp" => Math.Exp(R(0)),
            "is_nan" => double.IsNaN(R(0)),
            "is_inf" => double.IsInfinity(R(0)),
            "is_finite" => double.IsFinite(R(0)),
            "is_equal_approx" => IsEqualApprox(R(0), R(1)),
            "is_zero_approx" => Math.Abs(R(0)) < 0.00001,
            "lerpf" => R(0) + ((R(1) - R(0)) * R(2)),
            "inverse_lerp" => (R(2) - R(0)) / (R(1) - R(0)),
            "remap" => R(3) + ((R(4) - R(3)) * ((R(0) - R(1)) / (R(2) - R(1)))),
            "deg_to_rad" => R(0) * (Math.PI / 180.0),
            "rad_to_deg" => R(0) * (180.0 / Math.PI),
            "linear_to_db" => Math.Log(R(0)) * 8.6858896380650365530225783783321,
            "db_to_linear" => Math.Exp(R(0) * 0.11512925464970228420089957273422),
            "wrapi" => WrapI(I(0), I(1), I(2)),
            "wrapf" => WrapF(R(0), R(1), R(2)),
            "maxi" => Math.Max(I(0), I(1)),
            "maxf" => Math.Max(R(0), R(1)),
            "mini" => Math.Min(I(0), I(1)),
            "minf" => Math.Min(R(0), R(1)),
            "clampi" => I(0) < I(1) ? I(1) : I(0) > I(2) ? I(2) : I(0),
            "clampf" => R(0) < R(1) ? R(1) : R(0) > R(2) ? R(2) : R(0),
            "nearest_po2" => NearestPo2(I(0)),
            "move_toward" => Math.Abs(R(1) - R(0)) <= R(2) ? R(1) : R(0) + (Math.Sign(R(1) - R(0)) * R(2)),
            _ => VariantOps.Opaque(returnType),
        };
        return result;
    }

    private static bool IsEqualApprox(double a, double b)
    {
        if (a == b)
        {
            return true;
        }
        var tolerance = 0.00001 * Math.Abs(a);
        if (tolerance < 0.00001)
        {
            tolerance = 0.00001;
        }
        return Math.Abs(a - b) < tolerance;
    }

    private static double FPosMod(double x, double y)
    {
        var value = x % y;
        if ((value < 0 && y > 0) || (value > 0 && y < 0))
        {
            value += y;
        }
        return value;
    }

    private static long PosMod(long x, long y)
    {
        var value = x % y;
        if ((value < 0 && y > 0) || (value > 0 && y < 0))
        {
            value += y;
        }
        return value;
    }

    private static long WrapI(long value, long min, long max)
    {
        var range = max - min;
        return range == 0 ? min : min + ((((value - min) % range) + range) % range);
    }

    private static double WrapF(double value, double min, double max)
    {
        var range = max - min;
        if (Math.Abs(range) < 0.00001)
        {
            return min;
        }
        var result = value - (range * Math.Floor((value - min) / range));
        if (IsEqualApprox(result, max))
        {
            return min;
        }
        return result;
    }

    private static long NearestPo2(long x)
    {
        if (x <= 0)
        {
            return 0;
        }
        x--;
        x |= x >> 1;
        x |= x >> 2;
        x |= x >> 4;
        x |= x >> 8;
        x |= x >> 16;
        x |= x >> 32;
        return x + 1;
    }

    /// <summary>
    /// GDScript's constant utility functions on constant arguments (<c>len</c>, <c>char</c>, <c>ord</c>,
    /// <c>type_exists</c>, <c>convert</c>, <c>Color8</c>, <c>is_instance_of</c>), with Godot's argument errors.
    /// </summary>
    public Variant CallGDScriptFunction(string name, IReadOnlyList<Variant> args, out CallError error)
    {
        error = default;
        var info = GetGDScriptFunctionInfo(name);
        if (info == null)
        {
            error.Error = CallError.ErrorKind.InvalidMethod;
            return default;
        }
        var required = info.Arguments.Count - info.DefaultArguments.Count;
        if ((info.Flags & MethodFlags.Vararg) == 0)
        {
            if (args.Count < required)
            {
                error.Error = CallError.ErrorKind.TooFewArguments;
                error.Expected = required;
                return default;
            }
            if (args.Count > info.Arguments.Count)
            {
                error.Error = CallError.ErrorKind.TooManyArguments;
                error.Expected = info.Arguments.Count;
                return default;
            }
        }
        switch (name)
        {
            case "len":
            {
                var value = args[0];
                if (VariantOps.IsOpaque(value))
                {
                    return VariantOps.Opaque(VariantType.Int);
                }
                switch (value.Value)
                {
                    case string s when value.Type != VariantType.NodePath:
                        return (long)s.Length;
                    case GodotArray array:
                        return (long)array.Items.Count;
                    case GodotDictionary dictionary:
                        return (long)dictionary.Entries.Count;
                }
                if (value.Type == VariantType.NodePath || value.Type == VariantType.Object)
                {
                    return VariantOps.Opaque(VariantType.Int);
                }
                error.Error = CallError.ErrorKind.InvalidArgument;
                error.Argument = 0;
                error.Expected = (int)VariantType.Nil;
                return $"Value of type '{Variant.GetTypeName(value.Type)}' can't provide a length.";
            }
            case "char":
                if (!CheckArgument(args, 0, VariantType.Int, ref error))
                {
                    return default;
                }
                if (VariantOps.IsOpaque(args[0]))
                {
                    return VariantOps.Opaque(VariantType.String);
                }
                if (args[0].AsInt() is var code && (code <= 0 || (code & 0xFFFFF800) == 0xD800 || code > 0x10FFFF))
                {
                    error.Error = CallError.ErrorKind.InvalidArgument;
                    error.Argument = 0;
                    error.Expected = (int)VariantType.Int;
                    return $"{FormatNumber(code)} is not a valid character code.";
                }
                return CharFromCode(args[0].AsInt());
            case "ord":
                if (!CheckArgument(args, 0, VariantType.String, ref error))
                {
                    return default;
                }
                if (VariantOps.IsOpaque(args[0]))
                {
                    return VariantOps.Opaque(VariantType.Int);
                }
                {
                    // Godot's strings hold code points: one character is one, even outside the BMP.
                    var s = args[0].ToString();
                    var isOne = s.Length == 1 ? !char.IsSurrogate(s[0]) : s.Length == 2 && char.IsSurrogatePair(s[0], s[1]);
                    if (!isOne)
                    {
                        error.Error = CallError.ErrorKind.InvalidArgument;
                        error.Argument = 0;
                        error.Expected = (int)VariantType.String;
                        return "Expected a string of length 1 (a character).";
                    }
                    return (long)char.ConvertToUtf32(s, 0);
                }
            case "type_exists":
                if (!CheckArgument(args, 0, VariantType.StringName, ref error))
                {
                    return default;
                }
                return VariantOps.IsOpaque(args[0]) ? VariantOps.Opaque(VariantType.Bool) : ClassExists(args[0].ToString());
            case "convert":
            {
                if (!CheckArgument(args, 1, VariantType.Int, ref error))
                {
                    return default;
                }
                if (VariantOps.IsOpaque(args[1]))
                {
                    return VariantOps.Opaque(VariantType.Nil);
                }
                var type = args[1].AsInt();
                if (type < 0 || type >= (long)VariantType.VariantMax)
                {
                    error.Error = CallError.ErrorKind.InvalidArgument;
                    error.Argument = 1;
                    error.Expected = (int)VariantType.Int;
                    return "Invalid type argument for convert(), use TYPE_* constants.";
                }
                return VariantOps.Convert(args[0], (VariantType)type);
            }
            case "Color8":
            {
                for (var i = 0; i < args.Count; i++)
                {
                    if (!CheckArgument(args, i, VariantType.Int, ref error))
                    {
                        return default;
                    }
                }
                if (args.Any(VariantOps.IsOpaque))
                {
                    return VariantOps.Opaque(VariantType.Color);
                }
                var alpha = args.Count > 3 ? args[3].AsInt() : 255;
                return new Variant(VariantType.Color, new GodotStruct([args[0].AsInt() / 255.0, args[1].AsInt() / 255.0, args[2].AsInt() / 255.0, alpha / 255.0]));
            }
            case "is_instance_of":
                return VariantOps.Opaque(VariantType.Bool);
        }
        return VariantOps.Opaque(info.ReturnVal.Type);
    }

    private static bool CheckArgument(IReadOnlyList<Variant> args, int index, VariantType type, ref CallError error)
    {
        if (index >= args.Count)
        {
            return true;
        }
        // DEBUG_VALIDATE_ARG_TYPE.
        var ok = VariantOps.CanConvertStrict(args[index].Type, type);
        if (!ok)
        {
            error.Error = CallError.ErrorKind.InvalidArgument;
            error.Argument = index;
            error.Expected = (int)type;
        }
        return ok;
    }

    private static string CharFromCode(long code)
    {
        if (code < 0 || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
        {
            return "\uFFFD";
        }
        return char.ConvertFromUtf32((int)code);
    }

    internal static string FormatNumber(long value) => value.ToString(CultureInfo.InvariantCulture);
}
