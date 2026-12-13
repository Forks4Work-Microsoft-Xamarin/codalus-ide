// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.h and gdscript_analyzer.cpp, tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// The method structure follows Godot's, so later tags can be ported by diff: this file holds the type helpers, the
// member name checks, class inheritance and type resolution; the other GDScriptAnalyzer.*.cs files hold the class
// interface and body, the statements, the expressions, and the constant folding and type checks. Godot's DEBUG_ENABLED
// parts (warnings, unsafe lines) are always in. The engine (ClassDB, the Variant API, ScriptServer, ProjectSettings,
// ResourceLoader) is a GodotApiEnvironment, and other scripts come from the parser's GDScriptCache.
// Not ported: SUGGEST_GODOT4_RENAMES, the editor's "Did you mean…" hints for names renamed since Godot 3.
// TODO(issue): port the Godot 3 rename hints (editor/project_upgrade/renames_map_3_to_4.cpp) for undeclared names.

using Codalus.GDScript.Api;

namespace Codalus.GDScript;

/// <summary>
/// Godot's <c>GDScriptAnalyzer</c>: resolves a parsed script's inheritance, interface and bodies, gives every
/// expression its type (<see cref="Node.GetDatatype"/>), folds constants (<see cref="ExpressionNode.ReducedValue"/>), and
/// reports Godot's analyzer errors and warnings through the parser. Not thread-safe.
/// </summary>
public sealed partial class GDScriptAnalyzer
{
    private const string UnnamedEnum = "<anonymous enum>";
    private const string EnumSeparator = ".";

    private readonly GDScriptParser _parser;
    private readonly GodotApiEnvironment _env;

    private EnumNode? _currentEnum;
    private LambdaNode? _currentLambda;
    private List<LambdaNode> _pendingBodyResolutionLambdas = [];
    private readonly Dictionary<ClassNode, GDScriptParserRef?> _externalClassParserCache = new(ReferenceEqualityComparer.Instance);
    private bool _staticContext;

    /// <summary>
    /// Creates the analyzer of a parsed script. The parser's <see cref="GDScriptParser.Cache"/> gives the engine and the
    /// other scripts; without one, the analyzer uses Godot's class reference and an empty project.
    /// </summary>
    public GDScriptAnalyzer(GDScriptParser parser)
    {
        _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        if (parser.Cache == null)
        {
            var environment = parser.Environment as GodotApiEnvironment
                ?? new GodotApiEnvironment(GodotApi.Load(), new InMemoryGDScriptProject());
            parser.Cache = new GDScriptCache(environment, parser.WarningSettings);
        }
        _env = parser.Cache.Environment;
        parser.Environment = _env;
    }

    /// <summary>The parser whose tree this analyzer resolves.</summary>
    public GDScriptParser Parser => _parser;

    /// <summary>The engine and project the analyzer resolves names in.</summary>
    public GodotApiEnvironment Environment => _env;

    // ---- Type helpers (Godot's static functions at the top of gdscript_analyzer.cpp) ----

    private MethodInfo InfoFromUtilityFunc(string function)
    {
        var info = _env.GetUtilityFunctionInfo(function) ?? new MethodInfo();
        if ((info.Flags & MethodFlags.Vararg) != 0)
        {
            info.Arguments.Clear();
            info.DefaultArguments.Clear();
        }
        return info;
    }

    private static DataType MakeCallableType(MethodInfo info) => new()
    {
        Source = DataType.TypeSource.AnnotatedExplicit,
        TypeKind = DataType.Kind.Builtin,
        BuiltinType = VariantType.Callable,
        IsConstant = true,
        MethodInfo = info.Clone(),
    };

    private static DataType MakeSignalType(MethodInfo info) => new()
    {
        Source = DataType.TypeSource.AnnotatedExplicit,
        TypeKind = DataType.Kind.Builtin,
        BuiltinType = VariantType.Signal,
        IsConstant = true,
        MethodInfo = info.Clone(),
    };

    private static DataType MakeNativeMetaType(string className) => new()
    {
        Source = DataType.TypeSource.AnnotatedExplicit,
        TypeKind = DataType.Kind.Native,
        BuiltinType = VariantType.Object,
        NativeType = className,
        IsConstant = true,
        IsMetaType = true,
    };

    // WARNING: Use this function **only** to create non-GDScript script metatypes. Otherwise, `check_type_compatibility()`
    // may return an incorrect result due to the assumption "A script type cannot be a subtype of a GDScript class".
    private static DataType MakeScriptMetaType(IScriptType? script) => new()
    {
        Source = DataType.TypeSource.AnnotatedExplicit,
        TypeKind = DataType.Kind.Script,
        BuiltinType = VariantType.Object,
        NativeType = script?.InstanceBaseType ?? "",
        ScriptType = script,
        ScriptPath = script?.Path ?? "",
        IsConstant = true,
        IsMetaType = true,
    };

    // In enum types, native_type is used to store the class (native or otherwise) that the enum belongs to.
    // This disambiguates between similarly named enums in base classes or outer classes
    private static DataType MakeEnumType(string enumName, string baseName, bool meta = false)
    {
        var type = new DataType
        {
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Enum,
            BuiltinType = meta ? VariantType.Dictionary : VariantType.Int,
            EnumType = enumName,
            IsConstant = true,
            IsMetaType = meta,
        };

        // For enums, native_type is only used to check compatibility in is_type_compatible()
        // We can set anything readable here for error messages, as long as it uniquely identifies the type of the enum
        type.NativeType = baseName.Length == 0 ? enumName : baseName + EnumSeparator + enumName;

        return type;
    }

    private static DataType MakeClassEnumType(string enumName, ClassNode @class, string scriptPath, bool meta = true)
    {
        var type = MakeEnumType(enumName, @class.Fqcn, meta);

        type.ClassType = @class;
        type.ScriptPath = scriptPath;

        return type;
    }

    private DataType MakeNativeEnumType(string enumName, string nativeClass, bool meta = true)
    {
        // Find out which base class declared the enum, so the name is always the same even when coming from other contexts.
        var nativeBase = nativeClass;
        while (nativeBase.Length > 0)
        {
            if (_env.HasEnum(nativeBase, enumName, true))
            {
                break;
            }
            nativeBase = _env.GetParentClass(nativeBase);
        }

        var type = MakeEnumType(enumName, nativeBase, meta);
        if (meta)
        {
            // Native enum types are not dictionaries.
            type.BuiltinType = VariantType.Nil;
            type.IsPseudoType = true;
        }

        foreach (var (name, value) in _env.GetEnumConstants(nativeBase, enumName, true))
        {
            type.EnumValues[name] = value;
        }

        return type;
    }

    private DataType MakeBuiltinEnumType(string enumName, VariantType builtinType, bool meta = true)
    {
        var type = MakeEnumType(enumName, Variant.GetTypeName(builtinType), meta);
        if (meta)
        {
            // Built-in enum types are not dictionaries.
            type.BuiltinType = VariantType.Nil;
            type.IsPseudoType = true;
        }

        foreach (var (name, value) in _env.GetBuiltinEnumValues(builtinType, enumName))
        {
            type.EnumValues[name] = value;
        }

        return type;
    }

    private DataType MakeGlobalEnumType(string enumName, string @base, bool meta = true)
    {
        var type = MakeEnumType(enumName, @base, meta);
        if (meta)
        {
            // Global enum types are not dictionaries.
            type.BuiltinType = VariantType.Nil;
            type.IsPseudoType = true;
        }

        foreach (var (name, value) in _env.GetGlobalEnumValues(type.NativeType))
        {
            type.EnumValues[name] = value;
        }

        return type;
    }

    private static DataType MakeBuiltinMetaType(VariantType type) => new()
    {
        Source = DataType.TypeSource.AnnotatedExplicit,
        TypeKind = DataType.Kind.Builtin,
        BuiltinType = type,
        IsConstant = true,
        IsMetaType = true,
    };

    // Godot's GDScript::is_canonically_equal_paths().
    private static bool IsCanonicallyEqualPaths(string a, string b) => GodotString.SimplifyPath(a) == GodotString.SimplifyPath(b);

    private static bool HasExtension(string path, string extension) =>
        string.Equals(GodotString.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);

    // Ref<Script>(value) and Ref<GDScript>(value).
    private static IScriptType? ScriptOf(Variant value) => value.Value is GodotObject { IsScriptResource: true } o ? o.Script : null;

    private static GDScriptResource? GDScriptOf(Variant value) => ScriptOf(value) as GDScriptResource;

    // ---- Member name conflicts ----

    private static bool HasMemberNameConflictInScriptClass(string memberName, ClassNode @class, Node member)
    {
        if (@class.MembersIndices.TryGetValue(memberName, out var index))
        {
            var existing = @class.Members[index];

            if (existing.Type is ClassNode.Member.MemberType.Variable or ClassNode.Member.MemberType.Constant
                or ClassNode.Member.MemberType.Enum or ClassNode.Member.MemberType.EnumValue
                or ClassNode.Member.MemberType.Class or ClassNode.Member.MemberType.Signal)
            {
                return true;
            }
            if (member.Type != NodeType.Function && existing.Type == ClassNode.Member.MemberType.Function)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasMemberNameConflictInNativeType(string memberName, string nativeTypeString)
    {
        if (_env.HasSignal(nativeTypeString, memberName))
        {
            return true;
        }
        if (_env.HasProperty(nativeTypeString, memberName))
        {
            return true;
        }
        if (_env.HasIntegerConstant(nativeTypeString, memberName))
        {
            return true;
        }
        if (memberName == "script")
        {
            return true;
        }

        return false;
    }

    private GodotError CheckNativeMemberNameConflict(string memberName, Node memberNode, string nativeTypeString)
    {
        if (HasMemberNameConflictInNativeType(memberName, nativeTypeString))
        {
            PushError($"Member \"{memberName}\" redefined (original in native class '{nativeTypeString}')", memberNode);
            return GodotError.ParseError;
        }

        if (ClassExists(memberName))
        {
            PushError($"The member \"{memberName}\" shadows a native class.", memberNode);
            return GodotError.ParseError;
        }

        if (GDScriptParser.GetBuiltinType(memberName) < VariantType.VariantMax)
        {
            PushError($"The member \"{memberName}\" cannot have the same name as a builtin type.", memberNode);
            return GodotError.ParseError;
        }

        return GodotError.Ok;
    }

    private GodotError CheckClassMemberNameConflict(ClassNode classNode, string memberName, Node memberNode)
    {
        // TODO check outer classes for static members only
        var currentDataType = classNode.BaseType;
        while (currentDataType != null && currentDataType.TypeKind == DataType.Kind.Class && currentDataType.ClassType != null)
        {
            var currentClassNode = currentDataType.ClassType;
            if (HasMemberNameConflictInScriptClass(memberName, currentClassNode, memberNode))
            {
                var parentClassName = currentClassNode.Fqcn;
                if (currentClassNode.Identifier != null)
                {
                    parentClassName = currentClassNode.Identifier.Name;
                }
                PushError($"The member \"{memberName}\" already exists in parent class {parentClassName}.", memberNode);
                return GodotError.ParseError;
            }
            currentDataType = currentClassNode.BaseType;
        }

        // No need for native class recursion because Node exposes all Object's properties.
        if (currentDataType != null && currentDataType.TypeKind == DataType.Kind.Native)
        {
            if (currentDataType.NativeType.Length > 0)
            {
                return CheckNativeMemberNameConflict(memberName, memberNode, currentDataType.NativeType);
            }
        }

        return GodotError.Ok;
    }

    private void GetClassNodeCurrentScopeClasses(ClassNode? node, List<ClassNode> list, Node? source)
    {
        if (node == null)
        {
            return;
        }

        if (list.Contains(node))
        {
            return;
        }

        list.Add(node);

        // TODO: Try to solve class inheritance if not yet resolving.

        // Prioritize node base type over its outer class
        if (node.BaseType.ClassType != null)
        {
            // TODO: 'ensure_cached_external_parser_for_class()' is only necessary because 'resolve_class_inheritance()' is not getting called here.
            EnsureCachedExternalParserForClass(node.BaseType.ClassType, node, "Trying to fetch classes in the current scope", source);
            GetClassNodeCurrentScopeClasses(node.BaseType.ClassType, list, source);
        }

        if (node.Outer != null)
        {
            // TODO: 'ensure_cached_external_parser_for_class()' is only necessary because 'resolve_class_inheritance()' is not getting called here.
            EnsureCachedExternalParserForClass(node.Outer, node, "Trying to fetch classes in the current scope", source);
            GetClassNodeCurrentScopeClasses(node.Outer, list, source);
        }
    }

    // ---- Inheritance ----

    private GodotError ResolveClassInheritance(ClassNode @class, Node? source = null)
    {
        if (source == null && _parser.HasClass(@class))
        {
            source = @class;
        }

        var parserRef = EnsureCachedExternalParserForClass(@class, null, "Trying to resolve class inheritance", source);
        try
        {
            return ResolveClassInheritanceInner(@class, source, parserRef);
        }
        finally
        {
            for (var lookClass = @class; lookClass != null; lookClass = lookClass.BaseType.ClassType)
            {
                EnsureCachedExternalParserForClass(lookClass.BaseType.ClassType, lookClass, "Trying to resolve class inheritance", source);
            }
        }
    }

    private GodotError ResolveClassInheritanceInner(ClassNode @class, Node? source, GDScriptParserRef? parserRef)
    {
        if (@class.BaseType.IsResolving())
        {
            PushError($"Could not resolve class \"{TypeFromMetatype(@class.GetDatatype())}\": Cyclic reference.", source);
            return GodotError.ParseError;
        }

        if (!@class.BaseType.HasNoType())
        {
            // Already resolved.
            return GodotError.Ok;
        }

        if (!_parser.HasClass(@class))
        {
            if (parserRef == null)
            {
                // Error already pushed.
                return GodotError.ParseError;
            }

            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (err != GodotError.Ok)
            {
                PushError($"Could not parse script \"{@class.GetDatatype().ScriptPath}\": {GodotErrors.GetName(err)}.", source);
                return GodotError.ParseError;
            }

            var otherAnalyzer = parserRef.GetAnalyzer();
            var otherParser = parserRef.GetParser();

            var errorCount = otherParser.ErrorList.Count;
            otherAnalyzer.ResolveClassInheritance(@class);
            if (otherParser.ErrorList.Count > errorCount)
            {
                PushError($"Could not resolve inheritance for class \"{@class.Fqcn}\".", source);
                return GodotError.ParseError;
            }

            return GodotError.Ok;
        }

        var previousClass = _parser.CurrentClass;
        _parser.CurrentClass = @class;

        if (@class.Identifier != null)
        {
            var className = @class.Identifier.Name;
            if (GDScriptParser.GetBuiltinType(className) < VariantType.VariantMax)
            {
                PushError($"Class \"{className}\" hides a built-in type.", @class.Identifier);
            }
            else if (ClassExists(className))
            {
                PushError($"Class \"{className}\" hides a native class.", @class.Identifier);
            }
            else if (_env.IsGlobalClass(className) && (!IsCanonicallyEqualPaths(_env.GetGlobalClassPath(className), _parser.ScriptPath) || @class != _parser.Head))
            {
                PushError($"Class \"{className}\" hides a global script class.", @class.Identifier);
            }
            else if (_env.GetAutoload(className) is { IsSingleton: true })
            {
                PushError($"Class \"{className}\" hides an autoload singleton.", @class.Identifier);
            }
        }

        @class.BaseType = new DataType { TypeKind = DataType.Kind.Resolving };

        // Set datatype for class.
        var classType = new DataType
        {
            IsConstant = true,
            IsMetaType = true,
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Class,
            ClassType = @class,
            ScriptPath = _parser.ScriptPath,
            BuiltinType = VariantType.Object,
        };
        @class.SetDatatype(classType);

        DataType result;
        if (!@class.ExtendsUsed)
        {
            result = new DataType
            {
                Source = DataType.TypeSource.AnnotatedInferred,
                TypeKind = DataType.Kind.Native,
                BuiltinType = VariantType.Object,
                NativeType = "RefCounted",
            };
        }
        else
        {
            DataType @base = new();

            var extendsIndex = 0;

            if (@class.ExtendsPath.Length > 0)
            {
                if (GodotString.IsRelativePath(@class.ExtendsPath))
                {
                    @class.ExtendsPath = GodotString.SimplifyPath(GodotString.PathJoin(GodotString.GetBaseDir(classType.ScriptPath), @class.ExtendsPath));
                }
                if (!HasExtension(@class.ExtendsPath, "gd"))
                {
                    // Godot starts this error on the extends' end line.
                    PushError($"\"{@class.ExtendsPath}\" is not a GDScript.", @class, ExtendsRange(@class) with { StartLine = @class.ExtendsEndLine });
                    return GodotError.ParseError;
                }
                var extParser = _parser.GetDependedParserFor(@class.ExtendsPath);
                if (extParser == null)
                {
                    PushError($"Could not resolve super class path \"{@class.ExtendsPath}\".", @class);
                    return GodotError.ParseError;
                }

                var err = extParser.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
                if (err != GodotError.Ok)
                {
                    PushError($"Could not resolve super class inheritance from \"{@class.ExtendsPath}\".", @class);
                    return err;
                }

                if (!_parser.IsTool() && extParser.GetParser().IsTool())
                {
                    _parser.PushWarning(ExtendsRange(@class), GDScriptWarning.Code.MissingTool);
                }

                @base = extParser.GetParser().Head!.GetDatatype();
            }
            else
            {
                if (@class.Extends.Count == 0)
                {
                    PushError("Could not resolve an empty super class path.", @class);
                    return GodotError.ParseError;
                }
                var id = @class.Extends[extendsIndex++];
                var name = id.Name;
                @base.Source = DataType.TypeSource.AnnotatedExplicit;

                if (_env.IsGlobalClass(name))
                {
                    var basePath = _env.GetGlobalClassPath(name);

                    if (IsCanonicallyEqualPaths(basePath, _parser.ScriptPath))
                    {
                        @base = _parser.Head!.GetDatatype();
                    }
                    else if (HasExtension(basePath, "gd"))
                    {
                        var baseParser = _parser.GetDependedParserFor(basePath);
                        if (baseParser == null)
                        {
                            PushError($"Could not resolve super class \"{name}\".", id);
                            return GodotError.ParseError;
                        }

                        var err = baseParser.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
                        if (err != GodotError.Ok)
                        {
                            PushError($"Could not resolve super class inheritance from \"{name}\".", id);
                            return err;
                        }

                        if (!_parser.IsTool() && baseParser.GetParser().IsTool())
                        {
                            _parser.PushWarning(ExtendsRange(@class), GDScriptWarning.Code.MissingTool);
                        }

                        @base = baseParser.GetParser().Head!.GetDatatype();
                    }
                    else
                    {
                        PushError($"Global class {name} is not a GDScript.", id);
                        return GodotError.ParseError;
                    }
                }
                else if (_env.GetAutoload(name) is { IsSingleton: true } info)
                {
                    if (!HasExtension(info.Path, "gd"))
                    {
                        PushError($"Singleton {info.Name} is not a GDScript.", id);
                        return GodotError.ParseError;
                    }

                    var infoParser = _parser.GetDependedParserFor(info.Path);
                    if (infoParser == null)
                    {
                        PushError($"Could not parse singleton from \"{info.Path}\".", id);
                        return GodotError.ParseError;
                    }

                    var err = infoParser.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
                    if (err != GodotError.Ok)
                    {
                        PushError($"Could not resolve super class inheritance from \"{name}\".", id);
                        return err;
                    }

                    if (!_parser.IsTool() && infoParser.GetParser().IsTool())
                    {
                        _parser.PushWarning(ExtendsRange(@class), GDScriptWarning.Code.MissingTool);
                    }

                    @base = infoParser.GetParser().Head!.GetDatatype();
                }
                else if (ClassExists(name))
                {
                    if (_env.HasSingleton(name))
                    {
                        PushError($"Cannot inherit native class \"{name}\" because it is an engine singleton.", id);
                        return GodotError.ParseError;
                    }
                    @base.TypeKind = DataType.Kind.Native;
                    @base.BuiltinType = VariantType.Object;
                    @base.NativeType = name;
                }
                else
                {
                    // Look for other classes in script.
                    var found = false;
                    var scriptClasses = new List<ClassNode>();
                    GetClassNodeCurrentScopeClasses(@class, scriptClasses, id);
                    // Classes can't inherit from their own members or themselves.
                    scriptClasses.Remove(@class);
                    foreach (var lookClass in scriptClasses)
                    {
                        if (lookClass.Identifier != null && lookClass.Identifier.Name == name)
                        {
                            if (!lookClass.GetDatatype().IsSet())
                            {
                                var err = ResolveClassInheritance(lookClass, id);
                                if (err != GodotError.Ok)
                                {
                                    return err;
                                }
                            }
                            @base = lookClass.GetDatatype();
                            found = true;
                            break;
                        }
                        if (lookClass.HasMember(name))
                        {
                            ResolveClassMember(lookClass, name, id);
                            var member = lookClass.GetMember(name);
                            var memberDatatype = member.GetDatatype();

                            switch (member.Type)
                            {
                                case ClassNode.Member.MemberType.Class:
                                    break; // OK.
                                case ClassNode.Member.MemberType.Constant:
                                    if (memberDatatype.TypeKind == DataType.Kind.Script)
                                    {
                                        PushError($"{name} is not a GDScript.", id);
                                        return GodotError.ParseError;
                                    }
                                    if (memberDatatype.TypeKind != DataType.Kind.Class)
                                    {
                                        PushError($"Constant \"{name}\" is not a preloaded script or class.", id);
                                        return GodotError.ParseError;
                                    }
                                    break;
                                default:
                                    PushError($"Cannot use {member.GetTypeName()} \"{name}\" in extends chain.", id);
                                    return GodotError.ParseError;
                            }

                            if (memberDatatype.ClassType == @class)
                            {
                                if (@class.Extends.Count == 1)
                                {
                                    PushError("Cyclic inheritance.", id);
                                }
                                else
                                {
                                    PushError("Classes can not inherit from their own members.", id);
                                }
                                return GodotError.ParseError;
                            }

                            @base = memberDatatype;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        PushError($"Could not find base class \"{name}\".", id);
                        return GodotError.ParseError;
                    }
                }
            }

            for (var index = extendsIndex; index < @class.Extends.Count; index++)
            {
                var id = @class.Extends[index];

                if (@base.TypeKind != DataType.Kind.Class)
                {
                    PushError($"Cannot get nested types for extension from non-GDScript type \"{@base}\".", id);
                    return GodotError.ParseError;
                }

                ReduceIdentifierFromBase(id, @base);
                var idType = id.GetDatatype();

                if (!idType.IsSet())
                {
                    PushError($"Could not find nested type \"{id.Name}\".", id);
                    return GodotError.ParseError;
                }
                else if (idType.TypeKind != DataType.Kind.Class)
                {
                    if (idType.TypeKind == DataType.Kind.Script)
                    {
                        PushError($"{id.Name} is not a GDScript.", id);
                    }
                    else
                    {
                        PushError($"Identifier \"{id.Name}\" is not a preloaded script or class.", id);
                    }
                    return GodotError.ParseError;
                }
                else if (idType.ClassType == @class)
                {
                    if (index == @class.Extends.Count - 1)
                    {
                        PushError("Cyclic inheritance.", id);
                    }
                    else
                    {
                        PushError("Classes can not inherit from their own members.", id);
                    }
                    return GodotError.ParseError;
                }

                @base = idType;
            }

            result = @base;
        }

        if (!result.IsSet() || result.HasNoType())
        {
            // TODO: More specific error messages.
            PushError($"Could not resolve inheritance for class \"{(@class.Identifier == null ? "<main>" : @class.Identifier.Name)}\".", @class);
            return GodotError.ParseError;
        }

        // Check for cyclic inheritance.
        var baseClass = result.ClassType;
        while (baseClass != null)
        {
            if (baseClass.Fqcn == @class.Fqcn)
            {
                PushError("Cyclic inheritance.", @class);
                return GodotError.ParseError;
            }
            baseClass = baseClass.BaseType.ClassType;
        }

        @class.BaseType = result.Copy();
        classType.NativeType = result.NativeType;
        @class.SetDatatype(classType);

        // Apply annotations.
        foreach (var annotation in @class.Annotations)
        {
            ResolveAnnotation(annotation);
            annotation.Apply(_parser, @class, @class.Outer);
        }

        _parser.CurrentClass = previousClass;

        return GodotError.Ok;
    }

    private GodotError ResolveClassInheritance(ClassNode @class, bool recursive)
    {
        var err = ResolveClassInheritance(@class);
        if (err != GodotError.Ok)
        {
            return err;
        }

        if (recursive)
        {
            for (var i = 0; i < @class.Members.Count; i++)
            {
                if (@class.Members[i].Type == ClassNode.Member.MemberType.Class)
                {
                    var innerErr = ResolveClassInheritance(@class.Members[i].MClass, true);
                    if (innerErr != GodotError.Ok && err == GodotError.Ok)
                    {
                        err = innerErr;
                    }
                }
            }
        }

        return err;
    }

    // ---- Types ----

    private DataType ResolveDatatype(TypeNode? type)
    {
        var badType = new DataType { TypeKind = DataType.Kind.Variant, Source = DataType.TypeSource.Inferred };

        if (type == null)
        {
            return badType;
        }

        if (type.GetDatatype().IsResolving())
        {
            PushError("Could not resolve datatype: Cyclic reference.", type);
            return badType;
        }

        if (!type.GetDatatype().HasNoType())
        {
            return type.GetDatatype();
        }

        type.SetDatatype(new DataType { TypeKind = DataType.Kind.Resolving });

        var result = new DataType { Source = DataType.TypeSource.AnnotatedExplicit };

        if (type.TypeChain.Count == 0)
        {
            // void.
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = VariantType.Nil;
            type.SetDatatype(result);
            return result;
        }

        var firstId = type.TypeChain[0];
        var first = firstId.Name;
        var typeFound = false;

        if (firstId.Suite != null && firstId.Suite.HasLocal(first))
        {
            var local = firstId.Suite.GetLocal(first);
            if (local.Type == SuiteNode.Local.LocalType.Constant)
            {
                result = local.GetDatatype();
                if (!result.IsSet())
                {
                    // Don't try to resolve it as the constant can be declared below.
                    PushError($"Local constant \"{first}\" is not resolved at this point.", firstId);
                    return badType;
                }
                if (result.IsMetaType)
                {
                    typeFound = true;
                }
                else if (ScriptOf(local.Constant!.Initializer!.ReducedValue) is { } script)
                {
                    if (script is GDScriptResource gdscript)
                    {
                        var parserRef = _parser.GetDependedParserFor(gdscript.ScriptPath);
                        if (parserRef == null || parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved) != GodotError.Ok)
                        {
                            PushError($"Could not parse script from \"{gdscript.ScriptPath}\".", firstId);
                            return badType;
                        }
                        result = parserRef.GetParser().Head!.GetDatatype();
                    }
                    else
                    {
                        result = MakeScriptMetaType(script);
                    }
                    typeFound = true;
                }
                else
                {
                    PushError($"Local constant \"{first}\" is not a valid type.", firstId);
                    return badType;
                }
            }
            else
            {
                PushError($"Local {local.GetName()} \"{first}\" cannot be used as a type.", firstId);
                return badType;
            }
        }

        if (!typeFound)
        {
            if (first == "Variant")
            {
                if (type.TypeChain.Count == 2)
                {
                    // May be nested enum.
                    var enumName = type.TypeChain[1].Name;
                    var qualifiedName = first + EnumSeparator + type.TypeChain[1].Name;
                    if (_env.IsGlobalEnum(qualifiedName))
                    {
                        result = MakeGlobalEnumType(enumName, first, true);
                        return result;
                    }
                    else
                    {
                        PushError($"Name \"{enumName}\" is not a nested type of \"Variant\".", type.TypeChain[1]);
                        return badType;
                    }
                }
                else if (type.TypeChain.Count > 2)
                {
                    PushError("Variant only contains enum types, which do not have nested types.", type.TypeChain[2]);
                    return badType;
                }
                result.TypeKind = DataType.Kind.Variant;
            }
            else if (GDScriptParser.GetBuiltinType(first) < VariantType.VariantMax)
            {
                // Built-in types.
                var builtinType = GDScriptParser.GetBuiltinType(first);

                if (type.TypeChain.Count == 2)
                {
                    // May be nested enum.
                    var enumName = type.TypeChain[1].Name;
                    if (_env.HasBuiltinEnum(builtinType, enumName))
                    {
                        result = MakeBuiltinEnumType(enumName, builtinType, true);
                        return result;
                    }
                    else
                    {
                        PushError($"Name \"{enumName}\" is not a nested type of \"{first}\".", type.TypeChain[1]);
                        return badType;
                    }
                }
                else if (type.TypeChain.Count > 2)
                {
                    PushError("Built-in types only contain enum types, which do not have nested types.", type.TypeChain[2]);
                    return badType;
                }

                result.TypeKind = DataType.Kind.Builtin;
                result.BuiltinType = builtinType;

                if (builtinType == VariantType.Array)
                {
                    var containerType = TypeFromMetatype(ResolveDatatype(type.GetContainerTypeOrNull(0)));
                    if (containerType.TypeKind != DataType.Kind.Variant)
                    {
                        containerType.IsConstant = false;
                        result.SetContainerElementType(0, containerType);
                    }
                }
                if (builtinType == VariantType.Dictionary)
                {
                    var keyType = TypeFromMetatype(ResolveDatatype(type.GetContainerTypeOrNull(0)));
                    if (keyType.TypeKind != DataType.Kind.Variant)
                    {
                        keyType.IsConstant = false;
                        result.SetContainerElementType(0, keyType);
                    }
                    var valueType = TypeFromMetatype(ResolveDatatype(type.GetContainerTypeOrNull(1)));
                    if (valueType.TypeKind != DataType.Kind.Variant)
                    {
                        valueType.IsConstant = false;
                        result.SetContainerElementType(1, valueType);
                    }
                }
            }
            else if (ClassExists(first))
            {
                // Native engine classes.
                result.TypeKind = DataType.Kind.Native;
                result.BuiltinType = VariantType.Object;
                result.NativeType = first;
            }
            else if (_env.IsGlobalClass(first))
            {
                if (IsCanonicallyEqualPaths(_parser.ScriptPath, _env.GetGlobalClassPath(first)))
                {
                    result = _parser.Head!.GetDatatype();
                }
                else
                {
                    var path = _env.GetGlobalClassPath(first);
                    if (HasExtension(path, "gd"))
                    {
                        var parserRef = _parser.GetDependedParserFor(path);
                        if (parserRef == null || parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved) != GodotError.Ok)
                        {
                            PushError($"Could not parse global class \"{first}\" from \"{_env.GetGlobalClassPath(first)}\".", type);
                            return badType;
                        }
                        result = parserRef.GetParser().Head!.GetDatatype();
                    }
                    else
                    {
                        result = MakeScriptMetaType(_env.LoadScript(path));
                    }
                }
            }
            else if (_env.GetAutoload(first) is { IsSingleton: true } autoload)
            {
                var scriptPath = "";
                var resourceType = _env.GetResourceType(autoload.Path);
                if (resourceType == "PackedScene")
                {
                    // Try to get script from scene if possible.
                    scriptPath = _env.Project.GetSceneRootScript(autoload.Path) ?? "";
                }
                else if (resourceType == "GDScript")
                {
                    scriptPath = autoload.Path;
                }
                if (scriptPath.Length == 0)
                {
                    return badType;
                }
                var parserRef = _parser.GetDependedParserFor(scriptPath);
                if (parserRef == null)
                {
                    PushError($"The referenced autoload \"{first}\" (from \"{scriptPath}\") could not be loaded.", type);
                    return badType;
                }
                if (parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved) != GodotError.Ok)
                {
                    PushError($"Could not parse singleton \"{first}\" from \"{scriptPath}\".", type);
                    return badType;
                }
                result = parserRef.GetParser().Head!.GetDatatype();
            }
            else if (_env.HasEnum(_parser.CurrentClass!.BaseType.NativeType, first))
            {
                // Native enum in current class.
                result = MakeNativeEnumType(first, _parser.CurrentClass.BaseType.NativeType);
            }
            else if (_env.IsGlobalEnum(first))
            {
                if (type.TypeChain.Count > 1)
                {
                    PushError("Enums cannot contain nested types.", type.TypeChain[1]);
                    return badType;
                }
                result = MakeGlobalEnumType(first, "");
            }
            else
            {
                // Classes in current scope.
                var scriptClasses = new List<ClassNode>();
                var found = false;
                GetClassNodeCurrentScopeClasses(_parser.CurrentClass, scriptClasses, type);
                foreach (var scriptClass in scriptClasses)
                {
                    if (found)
                    {
                        break;
                    }

                    if (scriptClass.Identifier != null && scriptClass.Identifier.Name == first)
                    {
                        result = scriptClass.GetDatatype();
                        break;
                    }
                    if (scriptClass.MembersIndices.ContainsKey(first))
                    {
                        ResolveClassMember(scriptClass, first, type);

                        var member = scriptClass.GetMember(first);
                        switch (member.Type)
                        {
                            case ClassNode.Member.MemberType.Class:
                            case ClassNode.Member.MemberType.Enum:
                                result = member.GetDatatype();
                                found = true;
                                break;
                            case ClassNode.Member.MemberType.Constant:
                                if (member.GetDatatype().IsMetaType)
                                {
                                    result = member.GetDatatype();
                                    found = true;
                                    break;
                                }
                                else if (member.Constant.Initializer != null && ScriptOf(member.Constant.Initializer.ReducedValue) is { } script)
                                {
                                    if (script is GDScriptResource gdscript)
                                    {
                                        var parserRef = _parser.GetDependedParserFor(gdscript.ScriptPath);
                                        if (parserRef == null || parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved) != GodotError.Ok)
                                        {
                                            PushError($"Could not parse script from \"{gdscript.ScriptPath}\".", type);
                                            return badType;
                                        }
                                        result = parserRef.GetParser().Head!.GetDatatype();
                                    }
                                    else
                                    {
                                        result = MakeScriptMetaType(script);
                                    }
                                    found = true;
                                    break;
                                }
                                PushError($"\"{first}\" is a {member.GetTypeName()}, so it can't be used as a type.", type);
                                return badType;
                            default:
                                PushError($"\"{first}\" is a {member.GetTypeName()}, so it can't be used as a type.", type);
                                return badType;
                        }
                    }
                }
            }
        }

        if (!result.IsSet())
        {
            PushError($"Could not find type \"{first}\" in the current scope.", type);
            return badType;
        }

        if (type.TypeChain.Count > 1)
        {
            if (result.TypeKind == DataType.Kind.Class)
            {
                for (var i = 1; i < type.TypeChain.Count; i++)
                {
                    var @base = result.Copy();
                    ReduceIdentifierFromBase(type.TypeChain[i], @base);
                    result = type.TypeChain[i].GetDatatype();
                    if (!result.IsSet())
                    {
                        PushError($"Could not find type \"{type.TypeChain[i].Name}\" under base \"{@base}\".", type.TypeChain[1]);
                        return badType;
                    }
                    else if (!result.IsMetaType || !result.IsConstant)
                    {
                        PushError($"Member \"{type.TypeChain[i].Name}\" under base \"{@base}\" is not a valid type.", type.TypeChain[1]);
                        return badType;
                    }
                }
            }
            else if (result.TypeKind == DataType.Kind.Native)
            {
                // Only enums allowed for native.
                if (_env.HasEnum(result.NativeType, type.TypeChain[1].Name))
                {
                    if (type.TypeChain.Count > 2)
                    {
                        PushError("Enums cannot contain nested types.", type.TypeChain[2]);
                        return badType;
                    }
                    else
                    {
                        result = MakeNativeEnumType(type.TypeChain[1].Name, result.NativeType);
                    }
                }
                else
                {
                    PushError($"Could not find type \"{type.TypeChain[1].Name}\" in \"{first}\".", type.TypeChain[1]);
                    return badType;
                }
            }
            else
            {
                PushError($"Could not find nested type \"{type.TypeChain[1].Name}\" under base \"{result}\".", type.TypeChain[1]);
                return badType;
            }
        }

        if (type.ContainerTypes.Count > 0)
        {
            if (result.BuiltinType == VariantType.Array)
            {
                if (type.ContainerTypes.Count != 1)
                {
                    PushError("Typed arrays require exactly one collection element type.", type);
                    return badType;
                }
            }
            else if (result.BuiltinType == VariantType.Dictionary)
            {
                if (type.ContainerTypes.Count != 2)
                {
                    PushError("Typed dictionaries require exactly two collection element types.", type);
                    return badType;
                }
            }
            else
            {
                PushError("Only arrays and dictionaries can specify collection element types.", type);
                return badType;
            }
        }

        type.SetDatatype(result);
        return result;
    }

    // ---- External parsers ----

    private GDScriptParserRef? EnsureCachedExternalParserForClass(ClassNode? @class, ClassNode? fromClass, string context, Node? source)
    {
        // Delicate piece of code that intentionally doesn't use the GDScript cache or `get_depended_parser_for`.
        // Search dependencies for the parser that owns `p_class` and make a cache entry for it.
        // Required for how we store pointers to classes owned by other parser trees and need to call `resolve_class_member` and such on the same parser tree.
        // Since https://github.com/godotengine/godot/pull/94871 there can technically be multiple parsers for the same script in the same parser tree.
        // Even if unlikely, getting the wrong parser could lead to strange undefined behavior without errors.

        if (@class == null)
        {
            return null;
        }

        if (_externalClassParserCache.TryGetValue(@class, out var cached))
        {
            return cached;
        }

        if (_parser.HasClass(@class))
        {
            return null;
        }

        fromClass ??= _parser.Head;

        GDScriptParserRef? parserRef = null;
        for (var lookClass = fromClass; lookClass != null; lookClass = lookClass.BaseType.ClassType)
        {
            if (_parser.HasClass(lookClass))
            {
                parserRef = FindCachedExternalParserForClass(@class, _parser);
                if (parserRef != null)
                {
                    break;
                }
            }

            if (_externalClassParserCache.TryGetValue(lookClass, out var lookRef))
            {
                parserRef = FindCachedExternalParserForClass(@class, lookRef);
                if (parserRef != null)
                {
                    break;
                }
            }

            var lookClassScriptPath = lookClass.GetDatatype().ScriptPath;
            if (_parser.GetDependedParsers().TryGetValue(lookClassScriptPath, out var dependedRef))
            {
                parserRef = FindCachedExternalParserForClass(@class, dependedRef);
                if (parserRef != null)
                {
                    break;
                }
            }
        }

        if (parserRef == null)
        {
            PushError($"Parser bug (please report): Could not find external parser for class \"{@class.Fqcn}\". ({context})", source);
            // A null parser will be inserted into the cache, so this error won't spam for the same class.
            // This is ok, the values of external_class_parser_cache are not assumed to be valid references.
        }

        _externalClassParserCache[@class] = parserRef;
        return parserRef;
    }

    private static GDScriptParserRef? FindCachedExternalParserForClass(ClassNode @class, GDScriptParserRef? dependantParser)
    {
        if (dependantParser == null)
        {
            return null;
        }

        if (dependantParser.GetAnalyzer()._externalClassParserCache.TryGetValue(@class, out var cached) && cached != null)
        {
            // Silently ensure it's parsed.
            cached.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (cached.GetParser().HasClass(@class))
            {
                return cached;
            }
        }

        if (dependantParser.GetParser().HasClass(@class))
        {
            return dependantParser;
        }

        // Silently ensure it's parsed.
        dependantParser.RaiseStatus(GDScriptParserRef.Status.Parsed);
        return FindCachedExternalParserForClass(@class, dependantParser.GetParser());
    }

    private static GDScriptParserRef? FindCachedExternalParserForClass(ClassNode @class, GDScriptParser? dependantParser)
    {
        if (dependantParser == null)
        {
            return null;
        }

        var scriptPath = @class.GetDatatype().ScriptPath;
        if (dependantParser.GetDependedParsers().TryGetValue(scriptPath, out var parserRef) && parserRef != null)
        {
            // Silently ensure it's parsed.
            parserRef.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (parserRef.GetParser().HasClass(@class))
            {
                return parserRef;
            }
        }

        return null;
    }

    private GDScriptResource? GetDependedShallowScript(string path, out GodotError error)
    {
        // To keep a local cache of the parser for resolving external nodes later.
        _parser.GetDependedParserFor(path);
        return _parser.Cache!.GetShallowScript(path, out error, _parser.ScriptPath);
    }

    // ---- Errors and unsafe lines ----

    private void PushError(string message, Node? origin)
    {
        MarkNodeUnsafe(origin);
        _parser.AnalyzerPushError(message, origin);
    }

    private void PushError(string message, Node? origin, SourceRange range)
    {
        MarkNodeUnsafe(origin);
        _parser.AnalyzerPushError(message, range);
    }

    // A class's "extends <CLASS_NAME>" (Godot passes its extends_start_line, ... extends_end_column).
    private static SourceRange ExtendsRange(ClassNode @class) =>
        new(@class.ExtendsStartLine, @class.ExtendsStartColumn, @class.ExtendsEndLine, @class.ExtendsEndColumn, @class.ExtendsStartOffset, @class.ExtendsEndOffset);

    private void MarkNodeUnsafe(Node? node)
    {
        if (node == null)
        {
            return;
        }

        for (var i = node.StartLine; i <= node.EndLine; i++)
        {
            _parser.AddUnsafeLine(i);
        }
    }

    private static void DowngradeNodeTypeSource(Node node)
    {
        IdentifierNode? identifier = null;
        if (node.Type == NodeType.Identifier)
        {
            identifier = (IdentifierNode)node;
        }
        else if (node.Type == NodeType.Subscript)
        {
            var subscript = (SubscriptNode)node;
            if (subscript.IsAttribute)
            {
                identifier = subscript.Attribute;
            }
        }
        if (identifier == null)
        {
            return;
        }

        Node? source = identifier.Source switch
        {
            IdentifierNode.IdentifierSource.MemberVariable => identifier.VariableSource,
            IdentifierNode.IdentifierSource.FunctionParameter => identifier.ParameterSource,
            IdentifierNode.IdentifierSource.LocalVariable => identifier.VariableSource,
            IdentifierNode.IdentifierSource.LocalIterator => identifier.BindSource,
            _ => null,
        };
        if (source == null)
        {
            return;
        }

        source.SetDatatype(new DataType { TypeKind = DataType.Kind.Variant });
    }

    private void MarkLambdaUseSelf()
    {
        var lambda = _currentLambda;
        while (lambda != null)
        {
            lambda.UseSelf = true;
            lambda = lambda.ParentLambda;
        }
    }

    private void ResolvePendingLambdaBodies()
    {
        if (_pendingBodyResolutionLambdas.Count == 0)
        {
            return;
        }

        var previousLambda = _currentLambda;
        var previousStaticContext = _staticContext;

        var lambdas = _pendingBodyResolutionLambdas;
        _pendingBodyResolutionLambdas = [];

        foreach (var lambda in lambdas)
        {
            _currentLambda = lambda;
            _staticContext = lambda.Function!.IsStatic;

            ResolveFunctionBody(lambda.Function, true);

            var capturesAmount = lambda.Captures.Count;
            if (capturesAmount > 0)
            {
                // Create space for lambda parameters.
                // At the beginning to not mess with optional parameters.
                var function = lambda.Function;
                var parameters = new List<ParameterNode>(function.Parameters.Count + capturesAmount);
                function.ParametersIndices.Clear();

                // Add captures as extra parameters at the beginning.
                for (var i = 0; i < lambda.Captures.Count; i++)
                {
                    var capture = lambda.Captures[i];
                    var captureParam = new ParameterNode
                    {
                        Identifier = capture,
                        Usages = capture.Usages,
                        StartLine = capture.StartLine,
                        StartColumn = capture.StartColumn,
                        EndLine = capture.EndLine,
                        EndColumn = capture.EndColumn,
                        StartOffset = capture.StartOffset,
                        EndOffset = capture.EndOffset,
                    };
                    _parser.LinkNode(captureParam);
                    captureParam.SetDatatype(capture.GetDatatype());

                    parameters.Add(captureParam);
                    function.ParametersIndices[capture.Name] = i;
                }
                for (var i = 0; i < function.Parameters.Count; i++)
                {
                    parameters.Add(function.Parameters[i]);
                    function.ParametersIndices[function.Parameters[i].Identifier!.Name] = i + capturesAmount;
                }
                function.Parameters = parameters;
            }
        }

        _currentLambda = previousLambda;
        _staticContext = previousStaticContext;
    }

    /// <summary>Godot's <c>class_exists()</c>: a native class that exists and is exposed.</summary>
    public bool ClassExists(string className) => _env.ClassExists(className) && _env.IsClassExposed(className);

    // ---- Entry points ----

    /// <summary>Godot's <c>resolve_inheritance()</c>.</summary>
    public GodotError ResolveInheritance() => _parser.Head == null ? GodotError.ParseError : ResolveClassInheritance(_parser.Head, true);

    /// <summary>Godot's <c>resolve_interface()</c>.</summary>
    public GodotError ResolveInterface()
    {
        if (_parser.Head != null)
        {
            ResolveClassInterface(_parser.Head, true);
        }
        return _parser.ErrorList.Count == 0 ? GodotError.Ok : GodotError.ParseError;
    }

    /// <summary>Godot's <c>resolve_body()</c>.</summary>
    public GodotError ResolveBody()
    {
        if (_parser.Head != null)
        {
            ResolveClassBody(_parser.Head, true);
        }

        // Apply here, after all `@warning_ignore`s have been resolved and applied.
        _parser.ApplyPendingWarnings();

        return _parser.ErrorList.Count == 0 ? GodotError.Ok : GodotError.ParseError;
    }

    /// <summary>Godot's <c>resolve_dependencies()</c>.</summary>
    public GodotError ResolveDependencies()
    {
        foreach (var (_, parserRef) in _parser.GetDependedParsers().ToList())
        {
            if (parserRef == null)
            {
                return GodotError.ParseError;
            }
            parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
        }

        return _parser.ErrorList.Count == 0 ? GodotError.Ok : GodotError.ParseError;
    }

    /// <summary>Godot's <c>analyze()</c>: clears the parser's errors, then resolves everything.</summary>
    public GodotError Analyze()
    {
        _parser.ErrorList.Clear();

        var err = ResolveInheritance();
        if (err != GodotError.Ok)
        {
            return err;
        }

        ResolveInterface();
        err = ResolveBody();
        if (err != GodotError.Ok)
        {
            return err;
        }

        return ResolveDependencies();
    }
}
