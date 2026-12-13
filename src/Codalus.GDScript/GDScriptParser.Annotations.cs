// Ported from Godot Engine's modules/gdscript/gdscript_parser.cpp (annotation registration, validation and the annotation
// functions), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// The parser applies @tool, @icon, @static_unload, @abstract (on the script) and @warning_ignore_start/restore itself;
// Godot's analyzer resolves the other annotations' arguments and applies them through AnnotationNode.Apply. Engine
// questions (ClassDB, ScriptServer, ResourceLoader) go to the parser's IGodotEnvironment. Godot's DEBUG_ENABLED and
// TOOLS_ENABLED branches are always in.

namespace Codalus.GDScript;

public sealed partial class GDScriptParser
{
    // MultiplayerAPI::RPCMode and MultiplayerPeer::TransferMode.
    private const long RpcModeAnyPeer = 1;
    private const long RpcModeAuthority = 2;
    private const long TransferModeUnreliable = 0;
    private const long TransferModeUnreliableOrdered = 1;
    private const long TransferModeReliable = 2;

    /// <summary>Godot's <c>valid_annotations</c>: every annotation GDScript knows, by name (with its <c>@</c>).</summary>
    internal static readonly IReadOnlyDictionary<string, AnnotationInfo> ValidAnnotations = RegisterAnnotations();

    private static Dictionary<string, AnnotationInfo> RegisterAnnotations()
    {
        var annotations = new Dictionary<string, AnnotationInfo>(StringComparer.Ordinal);

        void Register(MethodInfo info, AnnotationInfo.TargetKind targetKinds, Func<GDScriptParser, AnnotationNode, Node?, ClassNode?, bool> apply,
            Variant[]? defaultArguments = null, bool isVararg = false)
        {
            info.DefaultArguments.AddRange(defaultArguments ?? []);
            if (isVararg)
            {
                info.Flags |= MethodFlags.Vararg;
            }
            annotations.Add(info.Name, new AnnotationInfo { Info = info, Apply = apply, Target = targetKinds });
        }

        static PropertyInfo Arg(VariantType type, string name) => new(type, name);

        static Func<GDScriptParser, AnnotationNode, Node?, ClassNode?, bool> Export(PropertyHint hint, VariantType type) =>
            (p, a, t, c) => p.ExportAnnotations(a, t, c, hint, type);

        static Func<GDScriptParser, AnnotationNode, Node?, ClassNode?, bool> ExportGroup(PropertyUsageFlags usage) =>
            (p, a, t, c) => p.ExportGroupAnnotations(a, t, c, usage);

        const AnnotationInfo.TargetKind Variable = AnnotationInfo.TargetKind.Variable;

        // Script annotations.
        Register(new MethodInfo("@tool"), AnnotationInfo.TargetKind.Script, static (p, a, t, c) => p.ToolAnnotation(a, t, c));
        Register(new MethodInfo("@icon", Arg(VariantType.String, "icon_path")), AnnotationInfo.TargetKind.Script, static (p, a, t, c) => p.IconAnnotation(a, t, c));
        Register(new MethodInfo("@static_unload"), AnnotationInfo.TargetKind.Script, static (p, a, t, c) => p.StaticUnloadAnnotation(a, t, c));
        Register(new MethodInfo("@abstract"), AnnotationInfo.TargetKind.Script | AnnotationInfo.TargetKind.Class | AnnotationInfo.TargetKind.Function, static (p, a, t, c) => p.AbstractAnnotation(a, t, c));
        // Onready annotation.
        Register(new MethodInfo("@onready"), Variable, static (p, a, t, c) => p.OnreadyAnnotation(a, t, c));
        // Export annotations.
        Register(new MethodInfo("@export"), Variable, Export(PropertyHint.None, VariantType.Nil));
        Register(new MethodInfo("@export_enum", Arg(VariantType.String, "names")), Variable, Export(PropertyHint.Enum, VariantType.Nil), [], true);
        Register(new MethodInfo("@export_file", Arg(VariantType.String, "filter")), Variable, Export(PropertyHint.File, VariantType.String), [""], true);
        Register(new MethodInfo("@export_file_path", Arg(VariantType.String, "filter")), Variable, Export(PropertyHint.FilePath, VariantType.String), [""], true);
        Register(new MethodInfo("@export_dir"), Variable, Export(PropertyHint.Dir, VariantType.String));
        Register(new MethodInfo("@export_global_file", Arg(VariantType.String, "filter")), Variable, Export(PropertyHint.GlobalFile, VariantType.String), [""], true);
        Register(new MethodInfo("@export_global_dir"), Variable, Export(PropertyHint.GlobalDir, VariantType.String));
        Register(new MethodInfo("@export_multiline", Arg(VariantType.String, "hint")), Variable, Export(PropertyHint.MultilineText, VariantType.String), [""], true);
        Register(new MethodInfo("@export_placeholder", Arg(VariantType.String, "placeholder")), Variable, Export(PropertyHint.PlaceholderText, VariantType.String));
        Register(new MethodInfo("@export_range", Arg(VariantType.Float, "min"), Arg(VariantType.Float, "max"), Arg(VariantType.Float, "step"), Arg(VariantType.String, "extra_hints")), Variable, Export(PropertyHint.Range, VariantType.Float), [1.0, ""], true);
        Register(new MethodInfo("@export_exp_easing", Arg(VariantType.String, "hints")), Variable, Export(PropertyHint.ExpEasing, VariantType.Float), [""], true);
        Register(new MethodInfo("@export_color_no_alpha"), Variable, Export(PropertyHint.ColorNoAlpha, VariantType.Color));
        Register(new MethodInfo("@export_node_path", Arg(VariantType.String, "type")), Variable, Export(PropertyHint.NodePathValidTypes, VariantType.NodePath), [""], true);
        Register(new MethodInfo("@export_flags", Arg(VariantType.String, "names")), Variable, Export(PropertyHint.Flags, VariantType.Int), [], true);
        Register(new MethodInfo("@export_flags_2d_render"), Variable, Export(PropertyHint.Layers2DRender, VariantType.Int));
        Register(new MethodInfo("@export_flags_2d_physics"), Variable, Export(PropertyHint.Layers2DPhysics, VariantType.Int));
        Register(new MethodInfo("@export_flags_2d_navigation"), Variable, Export(PropertyHint.Layers2DNavigation, VariantType.Int));
        Register(new MethodInfo("@export_flags_3d_render"), Variable, Export(PropertyHint.Layers3DRender, VariantType.Int));
        Register(new MethodInfo("@export_flags_3d_physics"), Variable, Export(PropertyHint.Layers3DPhysics, VariantType.Int));
        Register(new MethodInfo("@export_flags_3d_navigation"), Variable, Export(PropertyHint.Layers3DNavigation, VariantType.Int));
        Register(new MethodInfo("@export_flags_avoidance"), Variable, Export(PropertyHint.LayersAvoidance, VariantType.Int));
        Register(new MethodInfo("@export_storage"), Variable, static (p, a, t, c) => p.ExportStorageAnnotation(a, t, c));
        Register(new MethodInfo("@export_custom",
                new PropertyInfo(VariantType.Int, "hint", PropertyHint.None, "", PropertyUsageFlags.ClassIsEnum, "PropertyHint"),
                Arg(VariantType.String, "hint_string"),
                new PropertyInfo(VariantType.Int, "usage", PropertyHint.None, "", PropertyUsageFlags.ClassIsBitfield, "PropertyUsageFlags")),
            Variable, static (p, a, t, c) => p.ExportCustomAnnotation(a, t, c), [(long)PropertyUsageFlags.Default]);
        Register(new MethodInfo("@export_tool_button", Arg(VariantType.String, "text"), Arg(VariantType.String, "icon")), Variable, static (p, a, t, c) => p.ExportToolButtonAnnotation(a, t, c), [""]);
        // Export grouping annotations.
        Register(new MethodInfo("@export_category", Arg(VariantType.String, "name")), AnnotationInfo.TargetKind.Standalone, ExportGroup(PropertyUsageFlags.Category));
        Register(new MethodInfo("@export_group", Arg(VariantType.String, "name"), Arg(VariantType.String, "prefix")), AnnotationInfo.TargetKind.Standalone, ExportGroup(PropertyUsageFlags.Group), [""]);
        Register(new MethodInfo("@export_subgroup", Arg(VariantType.String, "name"), Arg(VariantType.String, "prefix")), AnnotationInfo.TargetKind.Standalone, ExportGroup(PropertyUsageFlags.Subgroup), [""]);
        // Warning annotations.
        Register(new MethodInfo("@warning_ignore", Arg(VariantType.String, "warning")), AnnotationInfo.TargetKind.ClassLevel | AnnotationInfo.TargetKind.Statement, static (p, a, t, c) => p.WarningIgnoreAnnotation(a, t, c), [], true);
        Register(new MethodInfo("@warning_ignore_start", Arg(VariantType.String, "warning")), AnnotationInfo.TargetKind.Standalone, static (p, a, t, c) => p.WarningIgnoreRegionAnnotations(a, t, c), [], true);
        Register(new MethodInfo("@warning_ignore_restore", Arg(VariantType.String, "warning")), AnnotationInfo.TargetKind.Standalone, static (p, a, t, c) => p.WarningIgnoreRegionAnnotations(a, t, c), [], true);
        // Networking.
        Register(new MethodInfo("@rpc", Arg(VariantType.String, "mode"), Arg(VariantType.String, "sync"), Arg(VariantType.String, "transfer_mode"), Arg(VariantType.Int, "transfer_channel")),
            AnnotationInfo.TargetKind.Function, static (p, a, t, c) => p.RpcAnnotation(a, t, c), ["authority", "call_remote", "reliable", 0L]);

        return annotations;
    }

    private bool ValidateAnnotationArguments(AnnotationNode annotation)
    {
        if (!ValidAnnotations.TryGetValue(annotation.Name, out var annotationInfo))
        {
            InternalErrors.Add($"Annotation \"{annotation.Name}\" not found to validate.");
            return false;
        }

        var info = annotationInfo.Info;

        if ((info.Flags & MethodFlags.Vararg) == 0 && annotation.Arguments.Count > info.Arguments.Count)
        {
            PushError($"Annotation \"{annotation.Name}\" requires at most {info.Arguments.Count} arguments, but {annotation.Arguments.Count} were given.");
            return false;
        }

        if (annotation.Arguments.Count < info.Arguments.Count - info.DefaultArguments.Count)
        {
            PushError($"Annotation \"{annotation.Name}\" requires at least {info.Arguments.Count - info.DefaultArguments.Count} arguments, but {annotation.Arguments.Count} were given.");
            return false;
        }

        // Some annotations need to be resolved and applied in the parser.
        if (annotation.Name is "@icon" or "@warning_ignore_start" or "@warning_ignore_restore")
        {
            for (var i = 0; i < annotation.Arguments.Count; i++)
            {
                var argument = annotation.Arguments[i];

                if (argument.Type != NodeType.Literal)
                {
                    PushError($"Argument {i + 1} of annotation \"{annotation.Name}\" must be a string literal.", argument);
                    return false;
                }

                var value = ((LiteralNode)argument).Value;

                if (value.Type != VariantType.String)
                {
                    PushError($"Argument {i + 1} of annotation \"{annotation.Name}\" must be a string literal.", argument);
                    return false;
                }

                annotation.ResolvedArguments.Add(value);
            }
        }

        // For other annotations, see `GDScriptAnalyzer::resolve_annotation()`.

        return true;
    }

    private bool ToolAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (_isTool)
        {
            PushError("\"@tool\" annotation can only be used once.", annotation);
            return false;
        }
        _isTool = true;
        return true;
    }

    private bool IconAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not ClassNode classNode)
        {
            InternalErrors.Add("\"@icon\" annotation can only be applied to classes.");
            return false;
        }
        if (annotation.ResolvedArguments.Count == 0)
        {
            InternalErrors.Add("Condition \"p_annotation->resolved_arguments.is_empty()\" is true.");
            return false;
        }

        var path = annotation.ResolvedArguments[0].ToString();

        if (classNode.IconPath.Length > 0)
        {
            PushError("\"@icon\" annotation can only be used once.", annotation);
            return false;
        }
        if (path.Length == 0)
        {
            PushError("\"@icon\" annotation argument must contain the path to the icon.", annotation.Arguments[0]);
            return false;
        }

        classNode.IconPath = path;

        if (path.Length == 0 || GodotString.IsAbsolutePath(path))
        {
            classNode.SimplifiedIconPath = GodotString.SimplifyPath(path);
        }
        else
        {
            // Godot's is_relative_path() is !is_absolute_path(), so its last branch is unreachable.
            classNode.SimplifiedIconPath = GodotString.SimplifyPath(GodotString.PathJoin(GodotString.GetBaseDir(_scriptPath), path));
        }

        return true;
    }

    private bool StaticUnloadAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not ClassNode classNode)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to classes.");
            return false;
        }
        if (classNode.AnnotatedStaticUnload)
        {
            PushError($"\"{annotation.Name}\" annotation can only be used once per script.", annotation);
            return false;
        }
        classNode.AnnotatedStaticUnload = true;
        return true;
    }

    private bool AbstractAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        // NOTE: Use `p_target`, **not** `p_class`, because when `p_target` is a class then `p_class` refers to the outer class.
        if (target is ClassNode classNode)
        {
            if (classNode.IsAbstract)
            {
                PushError("\"@abstract\" annotation can only be used once per class.", annotation);
                return false;
            }
            classNode.IsAbstract = true;
            return true;
        }
        if (target is FunctionNode functionNode)
        {
            if (functionNode.IsStatic)
            {
                PushError("\"@abstract\" annotation cannot be applied to static functions.", annotation);
                return false;
            }
            if (functionNode.IsAbstract)
            {
                PushError("\"@abstract\" annotation can only be used once per function.", annotation);
                return false;
            }
            functionNode.IsAbstract = true;
            return true;
        }
        InternalErrors.Add("\"@abstract\" annotation can only be applied to classes and functions.");
        return false;
    }

    private bool OnreadyAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not VariableNode variable)
        {
            InternalErrors.Add("\"@onready\" annotation can only be applied to class variables.");
            return false;
        }

        if (_currentClass != null && !Environment.IsParentClass(_currentClass.GetDatatype().NativeType, "Node"))
        {
            PushError("\"@onready\" can only be used in classes that inherit \"Node\".", annotation);
            return false;
        }

        if (variable.IsStatic)
        {
            PushError("\"@onready\" annotation cannot be applied to a static variable.", annotation);
            return false;
        }
        if (variable.Onready)
        {
            PushError("\"@onready\" annotation can only be used once per variable.", annotation);
            return false;
        }
        variable.Onready = true;
        _currentClass!.OnreadyUsed = true;
        return true;
    }

    private static string GetAnnotationErrorString(string annotationName, IReadOnlyList<VariantType> expectedTypes, DataType providedType)
    {
        var types = new List<string>();
        foreach (var type in expectedTypes)
        {
            types.Add(Variant.GetTypeName(type));
            types.Add("Array[" + Variant.GetTypeName(type) + "]");
            switch (type)
            {
                case VariantType.Int:
                    types.Add("PackedByteArray");
                    types.Add("PackedInt32Array");
                    types.Add("PackedInt64Array");
                    break;
                case VariantType.Float:
                    types.Add("PackedFloat32Array");
                    types.Add("PackedFloat64Array");
                    break;
                case VariantType.String:
                    types.Add("PackedStringArray");
                    break;
                case VariantType.Vector2:
                    types.Add("PackedVector2Array");
                    break;
                case VariantType.Vector3:
                    types.Add("PackedVector3Array");
                    break;
                case VariantType.Color:
                    types.Add("PackedColorArray");
                    break;
                case VariantType.Vector4:
                    types.Add("PackedVector4Array");
                    break;
                default:
                    break;
            }
        }

        var text = "";
        if (types.Count == 1)
        {
            text = GodotString.Quote(types[0]);
        }
        else if (types.Count == 2)
        {
            text = GodotString.Quote(types[0]) + " or " + GodotString.Quote(types[1]);
        }
        else if (types.Count >= 3)
        {
            text = GodotString.Quote(types[0]);
            for (var i = 1; i < types.Count - 1; i++)
            {
                text += ", " + GodotString.Quote(types[i]);
            }
            text += ", or " + GodotString.Quote(types[^1]);
        }

        return $"\"{annotationName}\" annotation requires a variable of type {text}, but type \"{providedType}\" was given instead.";
    }

    private string FindNarrowestNativeOrGlobalClass(DataType type)
    {
        switch (type.TypeKind)
        {
            case DataType.Kind.Native:
                if (type.IsMetaType)
                {
                    return "Object"; // `GDScriptNativeClass` is not an exposed class.
                }
                return type.NativeType;
            case DataType.Kind.Script:
            {
                var script = type.ScriptType ?? Environment.LoadScript(type.ScriptPath);

                if (type.IsMetaType)
                {
                    return script != null ? script.ClassName : "Script";
                }
                if (script == null)
                {
                    return type.NativeType;
                }
                if (script.GlobalName.Length > 0)
                {
                    return script.GlobalName;
                }

                var baseScript = script.BaseScript;
                if (baseScript == null)
                {
                    return script.InstanceBaseType;
                }

                var baseType = new DataType
                {
                    TypeKind = DataType.Kind.Script,
                    BuiltinType = VariantType.Object,
                    NativeType = baseScript.InstanceBaseType,
                    ScriptType = baseScript,
                    ScriptPath = baseScript.Path,
                };

                return FindNarrowestNativeOrGlobalClass(baseType);
            }
            case DataType.Kind.Class:
                if (type.IsMetaType)
                {
                    return "GDScript";
                }
                if (type.ClassType == null)
                {
                    return type.NativeType;
                }
                if (type.ClassType.GetGlobalName().Length > 0)
                {
                    return type.ClassType.GetGlobalName();
                }
                return FindNarrowestNativeOrGlobalClass(type.ClassType.BaseType);
            default:
                InternalErrors.Add("Method/function failed.");
                return "";
        }
    }

    private bool ExportAnnotations(AnnotationNode annotation, Node? target, ClassNode? @class, PropertyHint hint, VariantType exportedType)
    {
        if (target is not VariableNode variable)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to variables.");
            return false;
        }
        if (@class == null)
        {
            InternalErrors.Add("Parameter \"p_class\" is null.");
            return false;
        }

        if (variable.IsStatic)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be applied to a static variable.", annotation);
            return false;
        }
        if (variable.Exported)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be used with another \"@export\" annotation.", annotation);
            return false;
        }

        variable.Exported = true;

        variable.ExportInfo.Type = exportedType;
        variable.ExportInfo.Hint = hint;

        var hintString = "";
        for (var i = 0; i < annotation.ResolvedArguments.Count; i++)
        {
            var argString = annotation.ResolvedArguments[i].ToString();

            if (annotation.Name != "@export_placeholder")
            {
                if (argString.Length == 0)
                {
                    PushError($"Argument {i + 1} of annotation \"{annotation.Name}\" is empty.", annotation.Arguments[i]);
                    return false;
                }
                if (argString.Contains(',', StringComparison.Ordinal))
                {
                    PushError($"Argument {i + 1} of annotation \"{annotation.Name}\" contains a comma. Use separate arguments instead.", annotation.Arguments[i]);
                    return false;
                }
            }

            // WARNING: Do not merge with the previous `if` because there `!=`, not `==`!
            if (annotation.Name == "@export_flags")
            {
                const long maxFlags = 32;
                var t = argString.Split(':', 2);
                if (t[0].Length == 0)
                {
                    PushError($"Invalid argument {i + 1} of annotation \"@export_flags\": Expected flag name.", annotation.Arguments[i]);
                    return false;
                }
                if (t.Length == 2)
                {
                    if (t[1].Length == 0)
                    {
                        PushError($"Invalid argument {i + 1} of annotation \"@export_flags\": Expected flag value.", annotation.Arguments[i]);
                        return false;
                    }
                    if (!GodotString.IsValidInt(t[1]))
                    {
                        PushError($"Invalid argument {i + 1} of annotation \"@export_flags\": The flag value must be a valid integer.", annotation.Arguments[i]);
                        return false;
                    }
                    var value = GodotString.ToInt(t[1]);
                    if (value < 1 || value >= (1L << (int)maxFlags))
                    {
                        PushError($"Invalid argument {i + 1} of annotation \"@export_flags\": The flag value must be at least 1 and at most 2 ** {maxFlags} - 1.", annotation.Arguments[i]);
                        return false;
                    }
                }
                else if (i >= maxFlags)
                {
                    PushError($"Invalid argument {i + 1} of annotation \"@export_flags\": Starting from argument {maxFlags + 1}, the flag value must be specified explicitly.", annotation.Arguments[i]);
                    return false;
                }
            }
            else if (annotation.Name == "@export_node_path")
            {
                var nativeClass = argString;
                if (Environment.IsGlobalClass(argString))
                {
                    nativeClass = Environment.GetGlobalClassNativeBase(argString);
                }
                if (!Environment.ClassExists(nativeClass) || !Environment.IsClassExposed(nativeClass))
                {
                    PushError($"Invalid argument {i + 1} of annotation \"@export_node_path\": The class \"{argString}\" was not found in the global scope.", annotation.Arguments[i]);
                    return false;
                }
                else if (!Environment.IsParentClass(nativeClass, "Node"))
                {
                    PushError($"Invalid argument {i + 1} of annotation \"@export_node_path\": The class \"{argString}\" does not inherit \"Node\".", annotation.Arguments[i]);
                    return false;
                }
            }

            if (i > 0)
            {
                hintString += ",";
            }
            hintString += argString;
        }
        variable.ExportInfo.HintString = hintString;

        // This is called after the analyzer is done finding the type, so this should be set here.
        var exportType = variable.GetDatatype();

        // Use initializer type if specified type is `Variant`.
        if (exportType.IsVariant() && variable.Initializer != null && variable.Initializer.Datatype.IsSet())
        {
            exportType = variable.Initializer.GetDatatype();
            exportType.Source = DataType.TypeSource.Inferred;
        }

        var originalExportTypeBuiltin = exportType.BuiltinType;

        // Process array and packed array annotations on the element type.
        var isArray = false;
        if (exportType.BuiltinType == VariantType.Array && exportType.HasContainerElementType(0))
        {
            isArray = true;
            exportType = exportType.GetContainerElementType(0);
        }
        else if (exportType.IsTypedContainerType())
        {
            isArray = true;
            exportType = exportType.GetTypedContainerType();
            exportType.Source = variable.Datatype.Source;
        }

        var isDict = false;
        if (exportType.BuiltinType == VariantType.Dictionary && exportType.HasContainerElementTypes())
        {
            isDict = true;
            var innerType = exportType.GetContainerElementTypeOrVariant(1);
            exportType = exportType.GetContainerElementTypeOrVariant(0);
            exportType.SetContainerElementType(0, innerType); // Store earlier extracted value within key to separately parse after.
        }

        var useDefaultVariableTypeCheck = true;

        if (annotation.Name == "@export_range")
        {
            if (exportType.BuiltinType == VariantType.Int)
            {
                variable.ExportInfo.Type = VariantType.Int;
            }
        }
        else if (annotation.Name == "@export_multiline")
        {
            useDefaultVariableTypeCheck = false;

            if (exportType.BuiltinType != VariantType.String && exportType.BuiltinType != VariantType.Dictionary)
            {
                PushError(GetAnnotationErrorString(annotation.Name, [VariantType.String, VariantType.Dictionary], variable.GetDatatype()), annotation);
                return false;
            }

            if (exportType.BuiltinType == VariantType.Dictionary)
            {
                variable.ExportInfo.Type = VariantType.Dictionary;
            }
        }
        else if (annotation.Name == "@export")
        {
            useDefaultVariableTypeCheck = false;

            if (variable.DatatypeSpecifier == null && variable.Initializer == null)
            {
                PushError("Cannot use simple \"@export\" annotation with variable without type or initializer, since type can't be inferred.", annotation);
                return false;
            }

            if (exportType.HasNoType())
            {
                PushError("Cannot use simple \"@export\" annotation because the type of the initialized value can't be inferred.", annotation);
                return false;
            }

            if (!ApplySimpleExportType(variable, exportType, annotation, @class, allowVariant: true))
            {
                return false;
            }

            if (isDict)
            {
                var keyPrefix = Itos((long)variable.ExportInfo.Type);
                if (variable.ExportInfo.Hint != PropertyHint.None)
                {
                    keyPrefix += "/" + Itos((long)variable.ExportInfo.Hint);
                }
                keyPrefix += ":" + variable.ExportInfo.HintString;

                // Now parse value.
                exportType = exportType.GetContainerElementType(0);

                if (exportType.IsVariant() || exportType.HasNoType())
                {
                    exportType.TypeKind = DataType.Kind.Builtin;
                }
                if (!ApplySimpleExportType(variable, exportType, annotation, @class, allowVariant: false))
                {
                    return false;
                }

                var valuePrefix = Itos((long)variable.ExportInfo.Type);
                if (variable.ExportInfo.Hint != PropertyHint.None)
                {
                    valuePrefix += "/" + Itos((long)variable.ExportInfo.Hint);
                }
                valuePrefix += ":" + variable.ExportInfo.HintString;

                variable.ExportInfo.Type = VariantType.Dictionary;
                variable.ExportInfo.Hint = PropertyHint.TypeString;
                variable.ExportInfo.HintString = keyPrefix + ";" + valuePrefix;
                variable.ExportInfo.Usage = PropertyUsageFlags.Default;
                variable.ExportInfo.ClassName = "";
            }
        }
        else if (annotation.Name == "@export_enum")
        {
            useDefaultVariableTypeCheck = false;

            var enumType = VariantType.Int;

            if (exportType.TypeKind == DataType.Kind.Builtin)
            {
                if (exportType.BuiltinType == VariantType.String)
                {
                    enumType = VariantType.String;
                }
                else if (exportType.BuiltinType == VariantType.StringName)
                {
                    enumType = VariantType.StringName;
                }
            }

            variable.ExportInfo.Type = enumType;

            if (!exportType.IsVariant() && (exportType.TypeKind != DataType.Kind.Builtin || exportType.BuiltinType != enumType))
            {
                PushError(GetAnnotationErrorString(annotation.Name, [VariantType.Int, VariantType.String, VariantType.StringName], variable.GetDatatype()), annotation);
                return false;
            }
        }

        if (useDefaultVariableTypeCheck)
        {
            // Validate variable type with export.
            if (!exportType.IsVariant() && (exportType.TypeKind != DataType.Kind.Builtin || exportType.BuiltinType != exportedType))
            {
                // Allow float/int conversion.
                if ((exportedType != VariantType.Float || exportType.BuiltinType != VariantType.Int) && (exportedType != VariantType.Int || exportType.BuiltinType != VariantType.Float))
                {
                    PushError(GetAnnotationErrorString(annotation.Name, [exportedType], variable.GetDatatype()), annotation);
                    return false;
                }
            }
        }

        if (isArray)
        {
            var hintPrefix = Itos((long)variable.ExportInfo.Type);
            if (variable.ExportInfo.Hint != PropertyHint.None)
            {
                hintPrefix += "/" + Itos((long)variable.ExportInfo.Hint);
            }
            variable.ExportInfo.Type = originalExportTypeBuiltin;
            variable.ExportInfo.Hint = PropertyHint.TypeString;
            variable.ExportInfo.HintString = hintPrefix + ":" + variable.ExportInfo.HintString;
            variable.ExportInfo.Usage = PropertyUsageFlags.Default;
            variable.ExportInfo.ClassName = "";
        }

        return true;
    }

    // The switch Godot repeats for a simple @export's type and for a typed dictionary's value type. The first one also
    // accepts Variant (a dictionary's value type was made built-in before).
    private bool ApplySimpleExportType(VariableNode variable, DataType exportType, AnnotationNode annotation, ClassNode @class, bool allowVariant)
    {
        switch (exportType.TypeKind)
        {
            case DataType.Kind.Builtin:
                variable.ExportInfo.Type = exportType.BuiltinType;
                variable.ExportInfo.Hint = PropertyHint.None;
                variable.ExportInfo.HintString = "";
                break;
            case DataType.Kind.Native:
            case DataType.Kind.Script:
            case DataType.Kind.Class:
            {
                var className = FindNarrowestNativeOrGlobalClass(exportType);
                if (Environment.IsParentClass(exportType.NativeType, "Resource"))
                {
                    variable.ExportInfo.Type = VariantType.Object;
                    variable.ExportInfo.Hint = PropertyHint.ResourceType;
                    variable.ExportInfo.HintString = className;
                }
                else if (Environment.IsParentClass(exportType.NativeType, "Node"))
                {
                    variable.ExportInfo.Type = VariantType.Object;
                    variable.ExportInfo.Hint = PropertyHint.NodeType;
                    variable.ExportInfo.HintString = className;
                }
                else
                {
                    PushError("Export type can only be built-in, a resource, a node, or an enum.", annotation);
                    return false;
                }
                break;
            }
            case DataType.Kind.Enum:
                if (exportType.IsMetaType)
                {
                    variable.ExportInfo.Type = VariantType.Dictionary;
                }
                else
                {
                    variable.ExportInfo.Type = VariantType.Int;
                    variable.ExportInfo.Hint = PropertyHint.Enum;

                    var enumHintString = "";
                    var first = true;
                    foreach (var e in exportType.EnumValues)
                    {
                        if (first)
                        {
                            first = false;
                        }
                        else
                        {
                            enumHintString += ",";
                        }
                        enumHintString += GodotString.XmlEscape(GodotString.Capitalize(e.Key));
                        enumHintString += ":";
                        enumHintString += GodotString.XmlEscape(Itos(e.Value));
                    }

                    variable.ExportInfo.HintString = enumHintString;
                    variable.ExportInfo.Usage |= PropertyUsageFlags.ClassIsEnum;
                    variable.ExportInfo.ClassName = exportType.NativeType.Replace("::", ".", StringComparison.Ordinal);
                }
                break;
            case DataType.Kind.Variant when allowVariant:
                if (exportType.IsVariant())
                {
                    variable.ExportInfo.Type = VariantType.Nil;
                    variable.ExportInfo.Usage |= PropertyUsageFlags.NilIsVariant;
                }
                break;
            default:
                PushError("Export type can only be built-in, a resource, a node, or an enum.", annotation);
                return false;
        }

        if (variable.ExportInfo.Hint == PropertyHint.NodeType && !Environment.IsParentClass(@class.BaseType.NativeType, "Node"))
        {
            PushError($"Node export is only supported in Node-derived classes, but the current class inherits \"{@class.BaseType}\".", annotation);
            return false;
        }

        return true;
    }

    // For `@export_storage` and `@export_custom`, there is no need to check the variable type, argument values,
    // or handle array exports in a special way, so they are implemented as separate methods.

    private bool ExportStorageAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not VariableNode variable)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to variables.");
            return false;
        }

        if (variable.IsStatic)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be applied to a static variable.", annotation);
            return false;
        }
        if (variable.Exported)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be used with another \"@export\" annotation.", annotation);
            return false;
        }

        variable.Exported = true;

        // Save the info because the compiler uses export info for overwriting member info.
        variable.ExportInfo = variable.GetDatatype().ToPropertyInfo(variable.Identifier!.Name);
        variable.ExportInfo.Usage |= PropertyUsageFlags.Storage;

        return true;
    }

    private bool ExportCustomAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not VariableNode variable)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to variables.");
            return false;
        }
        if (annotation.ResolvedArguments.Count < 2)
        {
            InternalErrors.Add("Annotation \"@export_custom\" requires 2 arguments.");
            return false;
        }

        if (variable.IsStatic)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be applied to a static variable.", annotation);
            return false;
        }
        if (variable.Exported)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be used with another \"@export\" annotation.", annotation);
            return false;
        }

        variable.Exported = true;

        var exportType = variable.GetDatatype();

        variable.ExportInfo.Type = exportType.BuiltinType;
        variable.ExportInfo.Hint = (PropertyHint)annotation.ResolvedArguments[0].AsInt();
        variable.ExportInfo.HintString = annotation.ResolvedArguments[1].ToString();

        if (annotation.ResolvedArguments.Count >= 3)
        {
            variable.ExportInfo.Usage = (PropertyUsageFlags)annotation.ResolvedArguments[2].AsInt();
        }
        return true;
    }

    private bool ExportToolButtonAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not VariableNode variable)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to variables.");
            return false;
        }
        if (annotation.ResolvedArguments.Count == 0)
        {
            InternalErrors.Add("Condition \"p_annotation->resolved_arguments.is_empty()\" is true.");
            return false;
        }

        if (!IsTool())
        {
            PushError("Tool buttons can only be used in tool scripts (add \"@tool\" to the top of the script).", annotation);
            return false;
        }

        if (variable.IsStatic)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be applied to a static variable.", annotation);
            return false;
        }
        if (variable.Exported)
        {
            PushError($"Annotation \"{annotation.Name}\" cannot be used with another \"@export\" annotation.", annotation);
            return false;
        }

        var variableType = variable.GetDatatype();
        if (!variableType.IsVariant() && variableType.IsHardType())
        {
            if (variableType.TypeKind != DataType.Kind.Builtin || variableType.BuiltinType != VariantType.Callable)
            {
                PushError($"\"@export_tool_button\" annotation requires a variable of type \"Callable\", but type \"{variableType}\" was given instead.", annotation);
                return false;
            }
        }

        variable.Exported = true;

        // Build the hint string (format: `<text>[,<icon>]`).
        var hintString = annotation.ResolvedArguments[0].ToString(); // Button text.
        if (annotation.ResolvedArguments.Count > 1)
        {
            hintString += "," + annotation.ResolvedArguments[1].ToString(); // Button icon.
        }

        variable.ExportInfo.Type = VariantType.Callable;
        variable.ExportInfo.Hint = PropertyHint.ToolButton;
        variable.ExportInfo.HintString = hintString;
        variable.ExportInfo.Usage = PropertyUsageFlags.Editor;

        return true; // Only available in editor.
    }

    private bool ExportGroupAnnotations(AnnotationNode annotation, Node? target, ClassNode? @class, PropertyUsageFlags usage)
    {
        if (annotation.ResolvedArguments.Count == 0)
        {
            InternalErrors.Add("Condition \"p_annotation->resolved_arguments.is_empty()\" is true.");
            return false;
        }

        annotation.ExportInfo.Name = annotation.ResolvedArguments[0].ToString();

        switch (usage)
        {
            case PropertyUsageFlags.Category:
                annotation.ExportInfo.Usage = usage;
                break;
            case PropertyUsageFlags.Group:
            case PropertyUsageFlags.Subgroup:
                annotation.ExportInfo.Usage = usage;
                if (annotation.ResolvedArguments.Count == 2)
                {
                    annotation.ExportInfo.HintString = annotation.ResolvedArguments[1].ToString();
                }
                break;
        }

        return true;
    }

    private bool WarningIgnoreAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        var hasError = false;
        foreach (var warningName in annotation.ResolvedArguments)
        {
            var warningCode = GDScriptWarning.GetCodeFromName(warningName.ToString().ToUpperInvariant());
            if (warningCode == GDScriptWarning.Code.WarningMax)
            {
                PushError($"Invalid warning name: \"{warningName}\".", annotation);
                hasError = true;
            }
            else
            {
                var startLine = annotation.StartLine;
                var endLine = target!.EndLine;

                switch (target)
                {
                    // Can contain properties (set/get).
                    case VariableNode node:
                        endLine = node.Initializer == null ? node.StartLine : node.Initializer.EndLine;
                        break;

                    // Contain bodies.
                    case ForNode node:
                        endLine = node.List == null ? node.StartLine : node.List.EndLine;
                        break;
                    case IfNode node:
                        endLine = node.Condition == null ? node.StartLine : node.Condition.EndLine;
                        break;
                    case MatchNode node:
                        endLine = node.Test == null ? node.StartLine : node.Test.EndLine;
                        break;
                    case WhileNode node:
                        endLine = node.Condition == null ? node.StartLine : node.Condition.EndLine;
                        break;

                    case ClassNode:
                        endLine = target.StartLine;
                        foreach (var classAnnotation in target.Annotations)
                        {
                            startLine = Math.Min(startLine, classAnnotation.StartLine);
                            endLine = Math.Max(endLine, classAnnotation.EndLine);
                        }
                        break;

                    case FunctionNode function:
                        endLine = function.StartLine;
                        foreach (var parameter in function.Parameters)
                        {
                            endLine = Math.Max(endLine, parameter.EndLine);
                            if (parameter.Initializer != null)
                            {
                                endLine = Math.Max(endLine, parameter.Initializer.EndLine);
                            }
                        }
                        break;

                    case MatchBranchNode branch:
                        endLine = branch.StartLine;
                        foreach (var pattern in branch.Patterns)
                        {
                            endLine = Math.Max(endLine, pattern.EndLine);
                        }
                        break;

                    default:
                        break;
                }

                endLine = Math.Max(startLine, endLine); // Prevent infinite loop.
                for (var line = startLine; line <= endLine; line++)
                {
                    _warningIgnoredLines[(int)warningCode].Add(line);
                }
            }
        }
        return !hasError;
    }

    private bool WarningIgnoreRegionAnnotations(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        var hasError = false;
        var isStart = annotation.Name == "@warning_ignore_start";
        foreach (var warningName in annotation.ResolvedArguments)
        {
            var upperName = warningName.ToString().ToUpperInvariant();
            var warningCode = GDScriptWarning.GetCodeFromName(upperName);
            if (warningCode == GDScriptWarning.Code.WarningMax)
            {
                PushError($"Invalid warning name: \"{warningName}\".", annotation);
                hasError = true;
                continue;
            }
            if (isStart)
            {
                if (_warningIgnoreStartLines[(int)warningCode] != int.MaxValue)
                {
                    PushError($"Warning \"{upperName}\" is already being ignored by \"@warning_ignore_start\" at line {_warningIgnoreStartLines[(int)warningCode]}.", annotation);
                    hasError = true;
                    continue;
                }
                _warningIgnoreStartLines[(int)warningCode] = annotation.StartLine;
            }
            else
            {
                if (_warningIgnoreStartLines[(int)warningCode] == int.MaxValue)
                {
                    PushError($"Warning \"{upperName}\" is not being ignored by \"@warning_ignore_start\".", annotation);
                    hasError = true;
                    continue;
                }
                var startLine = _warningIgnoreStartLines[(int)warningCode];
                var endLine = Math.Max(startLine, annotation.StartLine); // Prevent infinite loop.
                for (var i = startLine; i <= endLine; i++)
                {
                    _warningIgnoredLines[(int)warningCode].Add(i);
                }
                _warningIgnoreStartLines[(int)warningCode] = int.MaxValue;
            }
        }
        return !hasError;
    }

    private bool RpcAnnotation(AnnotationNode annotation, Node? target, ClassNode? @class)
    {
        if (target is not FunctionNode function)
        {
            InternalErrors.Add($"\"{annotation.Name}\" annotation can only be applied to functions.");
            return false;
        }

        if (function.RpcConfig.Type != VariantType.Nil)
        {
            PushError("RPC annotations can only be used once per function.", annotation);
            return false;
        }

        // Default values should match the annotation registration defaults and `SceneRPCInterface::_parse_rpc_config()`.
        var rpcConfig = new VariantDictionary { ["rpc_mode"] = RpcModeAuthority };
        if (annotation.ResolvedArguments.Count > 0)
        {
            var localityArgs = 0;
            var permissionArgs = 0;
            var transferModeArgs = 0;

            for (var i = 0; i < annotation.ResolvedArguments.Count; i++)
            {
                if (i == 3)
                {
                    rpcConfig["channel"] = (long)(int)annotation.ResolvedArguments[i].AsInt();
                    continue;
                }

                var arg = annotation.ResolvedArguments[i].ToString();
                switch (arg)
                {
                    case "call_local":
                        localityArgs++;
                        rpcConfig["call_local"] = true;
                        break;
                    case "call_remote":
                        localityArgs++;
                        rpcConfig["call_local"] = false;
                        break;
                    case "any_peer":
                        permissionArgs++;
                        rpcConfig["rpc_mode"] = RpcModeAnyPeer;
                        break;
                    case "authority":
                        permissionArgs++;
                        rpcConfig["rpc_mode"] = RpcModeAuthority;
                        break;
                    case "reliable":
                        transferModeArgs++;
                        rpcConfig["transfer_mode"] = TransferModeReliable;
                        break;
                    case "unreliable":
                        transferModeArgs++;
                        rpcConfig["transfer_mode"] = TransferModeUnreliable;
                        break;
                    case "unreliable_ordered":
                        transferModeArgs++;
                        rpcConfig["transfer_mode"] = TransferModeUnreliableOrdered;
                        break;
                    default:
                        PushError("Invalid RPC argument. Must be one of: \"call_local\"/\"call_remote\" (local calls), \"any_peer\"/\"authority\" (permission), \"reliable\"/\"unreliable\"/\"unreliable_ordered\" (transfer mode).", annotation);
                        break;
                }
            }

            if (localityArgs > 1)
            {
                PushError("Invalid RPC config. The locality (\"call_local\"/\"call_remote\") must be specified no more than once.", annotation);
            }
            else if (permissionArgs > 1)
            {
                PushError("Invalid RPC config. The permission (\"any_peer\"/\"authority\") must be specified no more than once.", annotation);
            }
            else if (transferModeArgs > 1)
            {
                PushError("Invalid RPC config. The transfer mode (\"reliable\"/\"unreliable\"/\"unreliable_ordered\") must be specified no more than once.", annotation);
            }
        }
        function.RpcConfig = new Variant(VariantType.Dictionary, rpcConfig);
        return true;
    }
}
