// The engine as the GDScript analyzer asks about it, answered from Godot's class reference (GodotApi) and the project:
// ClassDB (core/object/class_db.cpp), the Variant API (core/variant/variant_call.cpp, variant_construct.cpp,
// variant_utility.cpp), CoreConstants (core/core_constants.cpp), Engine's singletons, ScriptServer's global classes,
// ProjectSettings' autoloads and ResourceLoader, at the tag 4.8-stable. Godot Engine is MIT-licensed:
// Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// The class reference has what ClassDB has for scripts, except whether a class is abstract: that list is taken from the
// GDREGISTER_ABSTRACT_CLASS lines of Godot's register_*_types.cpp files at the same tag.

using System.Globalization;
using Codalus.GDScript.Api;

namespace Codalus.GDScript;

/// <summary>
/// Godot's engine (ClassDB, the Variant API, the global scope) and a project (global classes, autoloads, resources),
/// for the analyzer. One per project; not thread-safe.
/// </summary>
public sealed partial class GodotApiEnvironment : IGodotEnvironment
{
    private readonly Dictionary<(string Class, string Name), MethodInfo?> _methodInfos = [];
    private readonly Dictionary<(VariantType Type, string Name), MethodInfo?> _builtinMethodInfos = [];
    private readonly Dictionary<VariantType, List<MethodInfo>> _constructors = [];
    private readonly Dictionary<string, MethodInfo?> _utilityInfos = new(StringComparer.Ordinal);

    /// <summary>Creates the environment of a project.</summary>
    public GodotApiEnvironment(GodotApi api, IGDScriptProject project)
    {
        Api = api ?? throw new ArgumentNullException(nameof(api));
        Project = project ?? throw new ArgumentNullException(nameof(project));
    }

    /// <summary>Godot's class reference.</summary>
    public GodotApi Api { get; }

    /// <summary>The project.</summary>
    public IGDScriptProject Project { get; }

    /// <summary>Loads scripts by path (the cache sets it, as Godot's ResourceLoader loads a script through GDScriptCache).</summary>
    internal Func<string, IScriptType?>? ScriptLoader { get; set; }

    // ---- ClassDB ----

    private ClassInfo? FindClass(string name) => Api.Find(name) is { Kind: ClassKind.Object } c ? c : null;

    /// <summary>Godot's <c>ClassDB::class_exists()</c>.</summary>
    public bool ClassExists(string className) => FindClass(className) != null;

    /// <summary>Godot's <c>ClassDB::is_class_exposed()</c>: every class of the reference is.</summary>
    public bool IsClassExposed(string className) => FindClass(className) != null;

    /// <summary>Godot's <c>ClassDB::is_parent_class()</c>: true when equal, too.</summary>
    public bool IsParentClass(string className, string parentClass)
    {
        if (className == parentClass)
        {
            return true;
        }
        var c = FindClass(className);
        return c != null && c.IsSubclassOf(parentClass);
    }

    /// <summary>Godot's <c>ClassDB::get_parent_class()</c>, or "".</summary>
    public string GetParentClass(string className) => FindClass(className)?.Base?.Name ?? "";

    /// <summary>Godot's <c>ClassDB::is_abstract()</c> for a native class.</summary>
    public bool IsAbstract(string className) => s_abstractClasses.Contains(className);

    /// <summary>Godot's <c>Engine::has_singleton()</c>.</summary>
    public bool HasSingleton(string name) => FindClass(name) is { IsSingleton: true };

    private IEnumerable<ClassInfo> Chain(string className, bool noInheritance)
    {
        var c = FindClass(className);
        if (c == null)
        {
            yield break;
        }
        if (noInheritance)
        {
            yield return c;
            yield break;
        }
        foreach (var each in c.SelfAndBases())
        {
            yield return each;
        }
    }

    /// <summary>Godot's <c>ClassDB::has_method()</c> (virtual methods included, as in an editor build).</summary>
    public bool ClassHasMethod(string className, string method, bool noInheritance = false) =>
        Chain(className, noInheritance).Any(c => c.GetMethod(method) != null);

    /// <summary>Godot's <c>ClassDB::get_method_info()</c>.</summary>
    public MethodInfo? GetMethodInfo(string className, string method, bool noInheritance = false)
    {
        foreach (var c in Chain(className, noInheritance))
        {
            if (c.GetMethod(method) is { } apiMethod)
            {
                if (!_methodInfos.TryGetValue((c.Name, method), out var info))
                {
                    info = ToMethodInfo(apiMethod, apiMethod.Parameters, apiMethod.ReturnType, MethodFlagsOf(apiMethod));
                    _methodInfos[(c.Name, method)] = info;
                }
                return info?.Clone();
            }
        }
        return null;
    }

    /// <summary>
    /// The class that declares a bound method (Godot's <c>ClassDB::get_method()</c> then
    /// <c>MethodBind::get_instance_class()</c>); empty for a virtual method, which has no method bind.
    /// </summary>
    public string GetMethodClass(string className, string method) =>
        Chain(className, false).Select(c => (Class: c, Method: c.GetMethod(method))).FirstOrDefault(m => m.Method != null) is { Method: { IsVirtual: false } } found
            ? found.Class.Name
            : "";

    /// <summary>Godot's <c>ClassDB::has_signal()</c>.</summary>
    public bool HasSignal(string className, string signal, bool noInheritance = false) =>
        Chain(className, noInheritance).Any(c => c.GetSignal(signal) != null);

    /// <summary>Godot's <c>ClassDB::get_signal()</c>.</summary>
    public MethodInfo? GetSignal(string className, string signal)
    {
        foreach (var c in Chain(className, false))
        {
            if (c.GetSignal(signal) is { } apiSignal)
            {
                var info = new MethodInfo { Name = apiSignal.Name };
                foreach (var p in apiSignal.Parameters)
                {
                    info.Arguments.Add(ToPropertyInfo(p.Type, p.Name));
                }
                return info;
            }
        }
        return null;
    }

    /// <summary>Godot's <c>ClassDB::has_property()</c>.</summary>
    public bool HasProperty(string className, string property, bool noInheritance = false) =>
        Chain(className, noInheritance).Any(c => c.GetProperty(property) != null);

    /// <summary>A native property's type (Godot's getter's return info).</summary>
    public PropertyInfo? GetPropertyInfo(string className, string property)
    {
        foreach (var c in Chain(className, false))
        {
            if (c.GetProperty(property) is { } p)
            {
                return ToPropertyInfo(p.Type, p.Name);
            }
        }
        return null;
    }

    /// <summary>Whether a native property has a setter (Godot's <c>ClassDB::get_property_setter()</c> isn't empty).</summary>
    public bool HasPropertySetter(string className, string property)
    {
        foreach (var c in Chain(className, false))
        {
            if (c.GetProperty(property) is { } p)
            {
                return !string.IsNullOrEmpty(p.Setter) || string.IsNullOrEmpty(p.Getter);
            }
        }
        return false;
    }

    /// <summary>Godot's <c>ClassDB::has_integer_constant()</c>.</summary>
    public bool HasIntegerConstant(string className, string name, bool noInheritance = false) =>
        Chain(className, noInheritance).Any(c => c.GetConstant(name) is { IntegerValue: not null });

    /// <summary>Godot's <c>ClassDB::get_integer_constant()</c>.</summary>
    public long? GetIntegerConstant(string className, string name)
    {
        foreach (var c in Chain(className, false))
        {
            if (c.GetConstant(name) is { IntegerValue: { } value })
            {
                return value;
            }
        }
        return null;
    }

    /// <summary>Godot's <c>ClassDB::get_integer_constant_enum()</c>: the enum of a constant, or "".</summary>
    public string GetIntegerConstantEnum(string className, string name, bool noInheritance = false)
    {
        foreach (var c in Chain(className, noInheritance))
        {
            if (c.GetConstant(name) is { } constant)
            {
                return constant.Enum?.Name ?? "";
            }
        }
        return "";
    }

    /// <summary>Godot's <c>ClassDB::has_enum()</c>.</summary>
    public bool HasEnum(string className, string name, bool noInheritance = false) =>
        Chain(className, noInheritance).Any(c => c.GetEnum(name) != null);

    /// <summary>Godot's <c>ClassDB::get_enum_constants()</c> with their values.</summary>
    public IReadOnlyList<(string Name, long Value)> GetEnumConstants(string className, string name, bool noInheritance = false)
    {
        foreach (var c in Chain(className, noInheritance))
        {
            if (c.GetEnum(name) is { } e)
            {
                return [.. e.Values.Select(v => (v.Name, v.IntegerValue ?? 0))];
            }
        }
        return [];
    }

    /// <summary>The native classes, for completion.</summary>
    public IEnumerable<string> NativeClasses => Api.Classes.Where(c => c.Kind == ClassKind.Object).Select(c => c.Name);

    // ---- IGodotEnvironment (ScriptServer, ResourceLoader) ----

    /// <summary>Godot's <c>ScriptServer::is_global_class()</c>.</summary>
    public bool IsGlobalClass(string name) => Project.FindGlobalClass(name) != null;

    /// <summary>Godot's <c>ScriptServer::get_global_class_path()</c>.</summary>
    public string GetGlobalClassPath(string name) => Project.FindGlobalClass(name)?.Path ?? "";

    /// <summary>Godot's <c>ScriptServer::get_global_class_native_base()</c>.</summary>
    public string GetGlobalClassNativeBase(string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = name;
        while (Project.FindGlobalClass(current) is { } global && seen.Add(current))
        {
            current = global.BaseType;
        }
        return ClassExists(current) ? current : "";
    }

    /// <summary>Godot's <c>ResourceLoader::load(path, "Script")</c>.</summary>
    public IScriptType? LoadScript(string path) => ScriptLoader?.Invoke(path);

    /// <summary>Godot's <c>ResourceLoader::get_resource_type()</c>.</summary>
    public string GetResourceType(string path) => Project.GetResourceType(path);

    /// <summary>Godot's <c>ResourceLoader::exists()</c>.</summary>
    public bool ResourceExists(string path) => Project.FileExists(path);

    /// <summary>Godot's <c>ProjectSettings::get_autoload()</c>, or null.</summary>
    public AutoloadInfo? GetAutoload(string name) => Project.FindAutoload(name);

    // ---- The Variant API ----

    private ClassInfo? BuiltinClass(VariantType type) =>
        type is VariantType.Nil or VariantType.VariantMax ? null : Api.Find(Variant.GetTypeName(type)) is { Kind: ClassKind.BuiltIn } c ? c : null;

    /// <summary>Godot's <c>Variant::has_builtin_method()</c>.</summary>
    public bool HasBuiltinMethod(VariantType type, string method) => BuiltinClass(type)?.GetMethod(method) != null;

    /// <summary>Godot's <c>Variant::get_builtin_method_info()</c>.</summary>
    public MethodInfo? GetBuiltinMethodInfo(VariantType type, string method)
    {
        if (!_builtinMethodInfos.TryGetValue((type, method), out var info))
        {
            var apiMethod = BuiltinClass(type)?.GetMethod(method);
            info = apiMethod == null ? null : ToMethodInfo(apiMethod, apiMethod.Parameters, apiMethod.ReturnType, MethodFlagsOf(apiMethod));
            _builtinMethodInfos[(type, method)] = info;
        }
        return info?.Clone();
    }

    /// <summary>Godot's <c>Variant::get_method_list()</c> of a built-in type.</summary>
    public IEnumerable<MethodInfo> GetBuiltinMethodList(VariantType type) =>
        BuiltinClass(type)?.Methods.Select(m => GetBuiltinMethodInfo(type, m.Name)!) ?? [];

    /// <summary>Godot's <c>Variant::has_member()</c> (a built-in type's property, such as <c>Vector2.x</c>).</summary>
    public PropertyInfo? GetBuiltinMember(VariantType type, string name) =>
        BuiltinClass(type)?.GetProperty(name) is { } p ? ToPropertyInfo(p.Type, p.Name) : null;

    /// <summary>A built-in type's properties (Godot's <c>Variant::get_member_list()</c>).</summary>
    public IEnumerable<PropertyInfo> GetBuiltinMembers(VariantType type) =>
        BuiltinClass(type)?.Properties.Select(p => ToPropertyInfo(p.Type, p.Name)) ?? [];

    /// <summary>Godot's <c>Variant::has_constant()</c>.</summary>
    public bool HasBuiltinConstant(VariantType type, string name) =>
        BuiltinClass(type)?.GetConstant(name) is { Enum: null };

    /// <summary>Godot's <c>Variant::get_constant_value()</c>.</summary>
    public Variant GetBuiltinConstantValue(VariantType type, string name)
    {
        var constant = BuiltinClass(type)?.GetConstant(name);
        return constant == null ? default : ParseValue(constant.Value, type);
    }

    /// <summary>A built-in type's constants (not enum values), for completion.</summary>
    public IEnumerable<string> GetBuiltinConstants(VariantType type) =>
        BuiltinClass(type)?.Constants.Where(c => c.Enum == null).Select(c => c.Name) ?? [];

    /// <summary>Godot's <c>Variant::has_enum()</c>.</summary>
    public bool HasBuiltinEnum(VariantType type, string name) => BuiltinClass(type)?.GetEnum(name) != null;

    /// <summary>Godot's <c>Variant::get_enumerations_for_enum()</c> with their values.</summary>
    public IReadOnlyList<(string Name, long Value)> GetBuiltinEnumValues(VariantType type, string name) =>
        BuiltinClass(type)?.GetEnum(name) is { } e ? [.. e.Values.Select(v => (v.Name, v.IntegerValue ?? 0))] : [];

    /// <summary>Godot's <c>Variant::get_enum_for_enumeration()</c>: the enum of a built-in type's constant, or "".</summary>
    public string GetBuiltinEnumForEnumeration(VariantType type, string value) =>
        BuiltinClass(type)?.GetConstant(value)?.Enum?.Name ?? "";

    /// <summary>A built-in type's enums, for completion.</summary>
    public IEnumerable<string> GetBuiltinEnums(VariantType type) => BuiltinClass(type)?.Enums.Select(e => e.Name) ?? [];

    /// <summary>Godot's <c>Variant::get_constructor_list()</c>.</summary>
    public IReadOnlyList<MethodInfo> GetConstructorList(VariantType type)
    {
        if (!_constructors.TryGetValue(type, out var list))
        {
            list = [];
            if (BuiltinClass(type) is { } c)
            {
                foreach (var ctor in c.Constructors)
                {
                    var info = new MethodInfo { Name = Variant.GetTypeName(type) };
                    info.ReturnVal = new PropertyInfo(type, "");
                    foreach (var p in ctor.Parameters)
                    {
                        info.Arguments.Add(ToPropertyInfo(p.Type, p.Name));
                    }
                    list.Add(info);
                }
            }
            _constructors[type] = list;
        }
        return list;
    }

    /// <summary>
    /// Godot's <c>Variant::construct()</c> on constants: the first constructor with as many arguments whose types
    /// convert strictly. False when none matches (Godot's <c>CALL_ERROR_INVALID_METHOD</c>).
    /// </summary>
    public bool Construct(VariantType type, IReadOnlyList<Variant> args, out Variant value)
    {
        value = default;
        if (args.Count == 0)
        {
            value = VariantOps.DefaultValue(type);
            return true;
        }
        foreach (var ctor in GetConstructorList(type))
        {
            if (ctor.Arguments.Count != args.Count)
            {
                continue;
            }
            var match = true;
            for (var i = 0; i < args.Count; i++)
            {
                if (!VariantOps.CanConvertStrict(args[i].Type, ctor.Arguments[i].Type))
                {
                    match = false;
                    break;
                }
            }
            if (!match)
            {
                continue;
            }
            value = ConstructValue(type, args);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Godot's <c>Variant::construct()</c> with its call error: <c>CALL_ERROR_INVALID_METHOD</c> when no constructor
    /// takes that many arguments, else the last argument the last such constructor rejected.
    /// </summary>
    public Variant ConstructChecked(VariantType type, IReadOnlyList<Variant> args, out CallError error)
    {
        error = new CallError { Error = CallError.ErrorKind.InvalidMethod };
        if (args.Count == 0)
        {
            error.Error = CallError.ErrorKind.Ok;
            return VariantOps.DefaultValue(type);
        }
        if (args.Count == 1 && args[0].Type == type)
        {
            error.Error = CallError.ErrorKind.Ok;
            return args[0];
        }
        foreach (var ctor in GetConstructorList(type))
        {
            if (ctor.Arguments.Count != args.Count)
            {
                continue;
            }
            error = new CallError { Error = CallError.ErrorKind.Ok };
            for (var i = 0; i < args.Count; i++)
            {
                var expected = ctor.Arguments[i].Type;
                if (ctor.Arguments[i].Usage.HasFlag(PropertyUsageFlags.NilIsVariant))
                {
                    continue;
                }
                if (!VariantOps.CanConvertStrict(args[i].Type, expected))
                {
                    error = new CallError { Error = CallError.ErrorKind.InvalidArgument, Argument = i, Expected = (int)expected };
                }
            }
            if (error.Error == CallError.ErrorKind.Ok)
            {
                return ConstructValue(type, args);
            }
        }
        return default;
    }

    private static Variant ConstructValue(VariantType type, IReadOnlyList<Variant> args)
    {
        if (args.Count == 1)
        {
            return VariantOps.Convert(args[0], type);
        }
        var count = VariantOps.ComponentCount(type);
        if (count > 0 && args.All(a => a.Value is long or double))
        {
            var components = args.Select(a => System.Convert.ToDouble(a.Value, CultureInfo.InvariantCulture)).ToList();
            if (type == VariantType.Color && components.Count == 3)
            {
                components.Add(1);
            }
            if (components.Count == count)
            {
                var integer = VariantOps.IsIntegerVector(type);
                return new Variant(type, new GodotStruct([.. components.Select(c => integer ? Math.Truncate(c) : c)]));
            }
        }
        if (count > 0 && args.All(a => a.Value is GodotStruct or long or double))
        {
            var components = new List<double>();
            foreach (var a in args)
            {
                if (a.Value is GodotStruct s)
                {
                    components.AddRange(s.Components);
                }
                else
                {
                    components.Add(System.Convert.ToDouble(a.Value, CultureInfo.InvariantCulture));
                }
            }
            if (components.Count == count)
            {
                var integer = VariantOps.IsIntegerVector(type);
                return new Variant(type, new GodotStruct([.. components.Select(c => integer ? Math.Truncate(c) : c)]));
            }
        }
        return VariantOps.Opaque(type);
    }

    // ---- CoreConstants and the language's globals ----

    /// <summary>Godot's <c>CoreConstants::is_global_constant()</c>.</summary>
    public bool IsGlobalConstant(string name) => Api.GlobalScope.GetConstant(name) is { IntegerValue: not null };

    /// <summary>Godot's <c>CoreConstants::get_global_constant_value()</c>.</summary>
    public long GetGlobalConstantValue(string name) => Api.GlobalScope.GetConstant(name)?.IntegerValue ?? 0;

    /// <summary>Godot's <c>CoreConstants::get_global_constant_enum()</c>: the constant's enum, or "".</summary>
    public string GetGlobalConstantEnum(string name) => Api.GlobalScope.GetConstant(name)?.Enum?.Name ?? "";

    /// <summary>Godot's <c>CoreConstants::is_global_enum()</c>.</summary>
    public bool IsGlobalEnum(string name) => Api.GlobalScope.GetEnum(name) != null;

    /// <summary>Godot's <c>CoreConstants::get_enum_values()</c>.</summary>
    public IReadOnlyList<(string Name, long Value)> GetGlobalEnumValues(string name) =>
        Api.GlobalScope.GetEnum(name) is { } e ? [.. e.Values.Select(v => (v.Name, v.IntegerValue ?? 0))] : [];

    /// <summary>The global scope's enums and constants, for completion.</summary>
    public IEnumerable<string> GlobalConstants => Api.GlobalScope.Constants.Select(c => c.Name);

    /// <summary>The global enums, for completion.</summary>
    public IEnumerable<string> GlobalEnums => Api.GlobalScope.Enums.Select(e => e.Name);

    /// <summary>
    /// Godot's <c>GDScriptLanguage::has_any_global_constant()</c> for names that aren't classes: <c>PI</c>, <c>TAU</c>,
    /// <c>INF</c> and <c>NAN</c>.
    /// </summary>
    public bool HasLanguageConstant(string name) => name is "PI" or "TAU" or "INF" or "NAN";

    /// <summary>The value of <c>PI</c>, <c>TAU</c>, <c>INF</c> or <c>NAN</c>.</summary>
    public static Variant GetLanguageConstant(string name) => name switch
    {
        "PI" => Math.PI,
        "TAU" => Math.Tau,
        "INF" => double.PositiveInfinity,
        "NAN" => double.NaN,
        _ => default,
    };

    // ---- Conversions from the class reference ----

    private static MethodFlags MethodFlagsOf(ApiMethod method)
    {
        var flags = MethodFlags.Normal;
        if (method.IsConst)
        {
            flags |= MethodFlags.Const;
        }
        if (method.IsVararg)
        {
            flags |= MethodFlags.Vararg;
        }
        if (method.IsStatic)
        {
            flags |= MethodFlags.Static;
        }
        if (method.IsVirtual)
        {
            flags |= MethodFlags.Virtual;
        }
        if (method.IsRequired)
        {
            flags |= MethodFlags.VirtualRequired;
        }
        return flags;
    }

    private MethodInfo ToMethodInfo(ApiMember member, IReadOnlyList<ApiParameter> parameters, ApiType returnType, MethodFlags flags)
    {
        var info = new MethodInfo { Name = member.Name, Flags = flags, ReturnVal = ToPropertyInfo(returnType, "") };
        foreach (var p in parameters)
        {
            var argument = ToPropertyInfo(p.Type, p.Name);
            info.Arguments.Add(argument);
            if (p.DefaultValue != null)
            {
                info.DefaultArguments.Add(ParseValue(p.DefaultValue, argument.Type));
            }
        }
        return info;
    }

    /// <summary>A type of the class reference as Godot's <c>PropertyInfo</c>.</summary>
    public PropertyInfo ToPropertyInfo(ApiType type, string name)
    {
        ArgumentNullException.ThrowIfNull(type);
        switch (type.Kind)
        {
            case ApiTypeKind.Void:
                return new PropertyInfo(VariantType.Nil, name);
            case ApiTypeKind.Variant:
            case ApiTypeKind.NativePointer:
                return new PropertyInfo(VariantType.Nil, name, usage: PropertyUsageFlags.Default | PropertyUsageFlags.NilIsVariant);
            case ApiTypeKind.Enum:
                return new PropertyInfo(VariantType.Int, name, PropertyHint.None, "", PropertyUsageFlags.Default | PropertyUsageFlags.ClassIsEnum, type.EnumName ?? "");
            case ApiTypeKind.Bitfield:
                return new PropertyInfo(VariantType.Int, name, PropertyHint.None, "", PropertyUsageFlags.Default | PropertyUsageFlags.ClassIsBitfield, type.EnumName ?? "");
            case ApiTypeKind.TypedArray:
                return new PropertyInfo(VariantType.Array, name, PropertyHint.ArrayType, HintName(type.ElementType!));
            case ApiTypeKind.TypedDictionary:
                return new PropertyInfo(VariantType.Dictionary, name, PropertyHint.DictionaryType, HintName(type.KeyType!) + ";" + HintName(type.ElementType!));
        }
        var builtin = BuiltinTypeByName(type.Name);
        if (builtin != VariantType.VariantMax)
        {
            return new PropertyInfo(builtin, name);
        }
        return new PropertyInfo(VariantType.Object, name, className: type.Name);
    }

    private static string HintName(ApiType type) => type.Kind switch
    {
        ApiTypeKind.Variant => "Variant",
        ApiTypeKind.Enum or ApiTypeKind.Bitfield => "int",
        _ => type.Name,
    };

    /// <summary>A built-in type by name (Nil and Object too), or <see cref="VariantType.VariantMax"/>.</summary>
    public static VariantType BuiltinTypeByName(string name)
    {
        if (name == "Object")
        {
            return VariantType.VariantMax;
        }
        if (name == "Nil")
        {
            return VariantType.Nil;
        }
        return GDScriptParser.GetBuiltinType(name);
    }

    /// <summary>A value as the class reference writes it (<c>10</c>, <c>"text"</c>, <c>Vector2(0, 0)</c>, <c>null</c>).</summary>
    public static Variant ParseValue(string text, VariantType type)
    {
        ArgumentNullException.ThrowIfNull(text);
        switch (type)
        {
            case VariantType.Bool:
                return text == "true";
            case VariantType.Int:
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : VariantOps.Opaque(type);
            case VariantType.Float:
                return text switch
                {
                    "inf" => double.PositiveInfinity,
                    "-inf" => double.NegativeInfinity,
                    "nan" => double.NaN,
                    _ => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : VariantOps.Opaque(type),
                };
            case VariantType.String:
            case VariantType.StringName:
            case VariantType.NodePath:
            {
                var s = text;
                if (s.StartsWith('&') || s.StartsWith('^'))
                {
                    s = s[1..];
                }
                if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
                {
                    s = s[1..^1];
                }
                return new Variant(type, s);
            }
            case VariantType.Nil:
                return text == "null" ? default : VariantOps.Opaque(VariantType.Nil);
            case VariantType.Object:
                return default;
        }
        var count = VariantOps.ComponentCount(type);
        if (count > 0)
        {
            var open = text.IndexOf('(', StringComparison.Ordinal);
            if (open > 0 && text.EndsWith(')'))
            {
                var parts = text[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var components = new List<double>();
                foreach (var part in parts)
                {
                    var value = part switch
                    {
                        "inf" => double.PositiveInfinity,
                        "-inf" => double.NegativeInfinity,
                        "nan" => double.NaN,
                        _ => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN,
                    };
                    components.Add(value);
                }
                if (components.Count == count)
                {
                    return new Variant(type, new GodotStruct([.. components]));
                }
            }
            return VariantOps.DefaultValue(type);
        }
        if (type == VariantType.Array || type == VariantType.Dictionary || VariantOps.IsPackedArray(type))
        {
            return VariantOps.DefaultValue(type);
        }
        return VariantOps.Opaque(type);
    }

    // Godot 4.8's GDREGISTER_ABSTRACT_CLASS classes (core, scene, servers, editor, modules and platform/web): the classes
    // of the API file, which has the modules' and platforms' class references too.
    private static readonly HashSet<string> s_abstractClasses = new(StringComparer.Ordinal)
    {
        "AccessibilityServer", "AnimationMixer", "AnimationNodeObserver", "AudioEffectSpectrumAnalyzerInstance",
        "AudioStreamGeneratorPlayback", "AudioStreamPlaybackInteractive", "AudioStreamPlaybackPlaylist",
        "AudioStreamPlaybackPolyphonic", "AudioStreamPlaybackSynchronized", "BaseMaterial3D", "CSGPrimitive3D",
        "CSGShape3D", "CanvasItem", "ChainIK3D", "CollisionObject2D", "CollisionObject3D", "CompressedTextureLayered",
        "DirAccess", "DisplayServer", "ENetPacketPeer", "EditorDebuggerSession", "EditorExportPlatform",
        "EditorExportPlatformAppleEmbedded", "EditorExportPlatformPC", "EditorExportPreset", "EditorFileSystem",
        "EditorInterface", "EditorResourcePreview", "EditorToaster", "EditorUndoRedoManager", "FileAccess",
        "FileSystemDock", "Font", "GDExtensionManager", "GPUParticlesAttractor3D", "GPUParticlesCollision3D",
        "GodotInstance", "IKModifier3D", "IP", "ImageFormatLoader", "ImageTextureLayered", "Input", "InputEvent",
        "InputEventFromWindow", "InputEventGesture", "InputEventMouse", "InputEventWithModifiers",
        "InstancePlaceholder", "IterateIK3D", "JavaScriptBridge", "JavaScriptObject", "Joint2D", "Joint3D", "Light2D",
        "Light3D", "Lightmapper", "LineBase3D", "MultiplayerAPI", "MultiplayerPeer", "NavigationServer2D",
        "NavigationServer3D", "Node3DGizmo", "Noise", "Occluder3D", "OpenXRBindingModifier", "OpenXRCompositionLayer",
        "OpenXRFutureResult", "OpenXRHapticBase", "OpenXRInteractionProfileEditorBase", "PackedDataContainerRef",
        "PacketPeer", "PhysicsBody2D", "PhysicsBody3D", "PhysicsDirectBodyState2D", "PhysicsDirectBodyState3D",
        "PhysicsDirectSpaceState2D", "PhysicsDirectSpaceState3D", "PhysicsServer2D", "PhysicsServer3D",
        "PlaceholderTextureLayered", "RenderData", "RenderSceneBuffers", "RenderSceneData", "RenderingDevice",
        "RenderingServer", "ResourceImporter", "ResourceUID", "ScenePaint2DEditor", "SceneState", "SceneTreeTimer",
        "Script", "ScriptEditor", "ScriptEditorBase", "ScriptLanguage", "ScrollBar", "Separator", "Shader", "Shape2D",
        "Shape3D", "SkinReference", "Slider", "SocketServer", "SpriteBase3D", "StreamPeer", "StreamPeerSocket",
        "TLSOptions", "TextServer", "TextureLayeredRD", "TileSetSource", "TreeItem", "Tweener", "Viewport",
        "VisualShaderNode", "VisualShaderNodeConstant", "VisualShaderNodeGroupBase", "VisualShaderNodeOutput",
        "VisualShaderNodeParameter", "VisualShaderNodeParticleEmitter", "VisualShaderNodeResizableBase",
        "VisualShaderNodeSample3D", "VisualShaderNodeTextureParameter", "VisualShaderNodeVarying",
        "VisualShaderNodeVectorBase", "WebRTCDataChannel", "WebXRInterface", "WorkerThreadPool", "XRInterface",
        "XRTracker",
    };
}
