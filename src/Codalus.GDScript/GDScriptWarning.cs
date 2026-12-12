// Ported from Godot Engine's modules/gdscript/gdscript_warning.h and gdscript_warning.cpp, tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// Godot builds warnings only in debug builds (DEBUG_ENABLED) and keeps the deprecated codes unless DISABLE_DEPRECATED;
// both are always in here, as in the editor.

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptWarning</c>.</summary>
public sealed class GDScriptWarning
{
    /// <summary>Godot's <c>GDScriptWarning::WarnLevel</c>.</summary>
    public enum WarnLevel
    {
        Ignore,
        Warn,
        Error,
    }

    /// <summary>Godot's <c>GDScriptWarning::Code</c>.</summary>
    public enum Code
    {
        UnassignedVariable, // Variable used but never assigned.
        UnassignedVariableOpAssign, // Variable never assigned but used in an assignment operation (+=, *=, etc).
        UnusedVariable, // Local variable is declared but never used.
        UnusedLocalConstant, // Local constant is declared but never used.
        UnusedPrivateClassVariable, // Class variable is declared private ("_" prefix) but never used in the class.
        UnusedParameter, // Function parameter is never used.
        UnusedSignal, // Signal is defined but never explicitly used in the class.
        ShadowedVariable, // A local variable/constant shadows a current class member.
        ShadowedVariableBaseClass, // A local variable/constant shadows a base class member.
        ShadowedGlobalIdentifier, // A global class or function has the same name as variable.
        UnreachableCode, // Code after a return statement.
        UnreachablePattern, // Pattern in a match statement after a catch all pattern (wildcard or bind).
        StandaloneExpression, // Expression not assigned to a variable.
        StandaloneTernary, // Return value of ternary expression is discarded.
        IncompatibleTernary, // Possible values of a ternary if are not mutually compatible.
        UntypedDeclaration, // Variable/parameter/function has no static type, explicitly specified or implicitly inferred.
        InferredDeclaration, // Variable/constant/parameter has an implicitly inferred static type.
        UnsafePropertyAccess, // Property not found in the detected type (but can be in subtypes).
        UnsafeMethodAccess, // Function not found in the detected type (but can be in subtypes).
        UnsafeCast, // Casting a `Variant` value to non-`Variant`.
        UnsafeCallArgument, // Function call argument is of a supertype of the required type.
        UnsafeVoidReturn, // Function returns void but returned a call to a function that can't be type checked.
        ReturnValueDiscarded, // Function call returns something but the value isn't used.
        StaticCalledOnInstance, // A static method was called on an instance of a class instead of on the class itself.
        MissingTool, // The base class script has the "@tool" annotation, but this script does not have it.
        RedundantStaticUnload, // The `@static_unload` annotation is used but the class does not have static data.
        RedundantAwait, // await is used but expression is synchronous (not a signal nor a coroutine).
        MissingAwait, // await is not used but expression is a coroutine.
        AssertAlwaysTrue, // Expression for assert argument is always true.
        AssertAlwaysFalse, // Expression for assert argument is always false.
        IntegerDivision, // Integer divide by integer, decimal part is discarded.
        NarrowingConversion, // Float value into an integer slot, precision is lost.
        IntAsEnumWithoutCast, // An integer value was used as an enum value without casting.
        IntAsEnumWithoutMatch, // An integer value was used as an enum value without matching enum member.
        EnumVariableWithoutDefault, // A variable with an enum type does not have a default value. The default will be set to `0` instead of the first enum value.
        EmptyFile, // A script file is empty.
        DeprecatedKeyword, // The keyword is deprecated and should be replaced.
        ConfusableIdentifier, // The identifier contains misleading characters that can be confused. E.g. "usеr" (has Cyrillic "е" instead of Latin "e").
        ConfusableLocalDeclaration, // The parent block declares an identifier with the same name below.
        ConfusableLocalUsage, // The identifier will be shadowed below in the block.
        ConfusableCaptureReassignment, // Reassigning lambda capture does not modify the outer local variable.
        ConfusableTemporaryModification, // Modifying a temporary value in a complex assignment chain or calling a non-`const` method.
        InferenceOnVariant, // The declaration uses type inference but the value is typed as Variant.
        NativeMethodOverride, // The script method overrides a native one, this may not work as intended.
        GetNodeDefaultWithoutOnready, // A class variable uses `get_node()` (or the `$` notation) as its default value, but does not use the @onready annotation.
        OnreadyWithExport, // The `@onready` annotation will set the value after `@export` which is likely not intended.
        OnreadyWithCast, // The cast will silently assign `null` if the node has a wrong type. This is likely not intended.
        PropertyUsedAsFunction, // Function not found, but there's a property with the same name.
        ConstantUsedAsFunction, // Function not found, but there's a constant with the same name.
        FunctionUsedAsProperty, // Property not found, but there's a function with the same name.
        WarningMax,
    }

    public const Code FirstDeprecatedWarning = Code.PropertyUsedAsFunction;

    private static readonly WarnLevel[] s_defaultWarningLevels =
    [
        WarnLevel.Warn, // UNASSIGNED_VARIABLE
        WarnLevel.Warn, // UNASSIGNED_VARIABLE_OP_ASSIGN
        WarnLevel.Warn, // UNUSED_VARIABLE
        WarnLevel.Warn, // UNUSED_LOCAL_CONSTANT
        WarnLevel.Warn, // UNUSED_PRIVATE_CLASS_VARIABLE
        WarnLevel.Warn, // UNUSED_PARAMETER
        WarnLevel.Warn, // UNUSED_SIGNAL
        WarnLevel.Warn, // SHADOWED_VARIABLE
        WarnLevel.Warn, // SHADOWED_VARIABLE_BASE_CLASS
        WarnLevel.Warn, // SHADOWED_GLOBAL_IDENTIFIER
        WarnLevel.Warn, // UNREACHABLE_CODE
        WarnLevel.Warn, // UNREACHABLE_PATTERN
        WarnLevel.Warn, // STANDALONE_EXPRESSION
        WarnLevel.Warn, // STANDALONE_TERNARY
        WarnLevel.Warn, // INCOMPATIBLE_TERNARY
        WarnLevel.Ignore, // UNTYPED_DECLARATION // Static typing is optional, we don't want to spam warnings.
        WarnLevel.Ignore, // INFERRED_DECLARATION // Static typing is optional, we don't want to spam warnings.
        WarnLevel.Ignore, // UNSAFE_PROPERTY_ACCESS // Too common in untyped scenarios.
        WarnLevel.Ignore, // UNSAFE_METHOD_ACCESS // Too common in untyped scenarios.
        WarnLevel.Ignore, // UNSAFE_CAST // Too common in untyped scenarios.
        WarnLevel.Ignore, // UNSAFE_CALL_ARGUMENT // Too common in untyped scenarios.
        WarnLevel.Warn, // UNSAFE_VOID_RETURN
        WarnLevel.Ignore, // RETURN_VALUE_DISCARDED // Too spammy by default on common cases (connect, Tween, etc.).
        WarnLevel.Warn, // STATIC_CALLED_ON_INSTANCE
        WarnLevel.Warn, // MISSING_TOOL
        WarnLevel.Warn, // REDUNDANT_STATIC_UNLOAD
        WarnLevel.Warn, // REDUNDANT_AWAIT
        WarnLevel.Ignore, // MISSING_AWAIT
        WarnLevel.Warn, // ASSERT_ALWAYS_TRUE
        WarnLevel.Warn, // ASSERT_ALWAYS_FALSE
        WarnLevel.Warn, // INTEGER_DIVISION
        WarnLevel.Warn, // NARROWING_CONVERSION
        WarnLevel.Warn, // INT_AS_ENUM_WITHOUT_CAST
        WarnLevel.Warn, // INT_AS_ENUM_WITHOUT_MATCH
        WarnLevel.Warn, // ENUM_VARIABLE_WITHOUT_DEFAULT
        WarnLevel.Warn, // EMPTY_FILE
        WarnLevel.Warn, // DEPRECATED_KEYWORD
        WarnLevel.Warn, // CONFUSABLE_IDENTIFIER
        WarnLevel.Warn, // CONFUSABLE_LOCAL_DECLARATION
        WarnLevel.Warn, // CONFUSABLE_LOCAL_USAGE
        WarnLevel.Warn, // CONFUSABLE_CAPTURE_REASSIGNMENT
        WarnLevel.Warn, // CONFUSABLE_TEMPORARY_MODIFICATION
        WarnLevel.Error, // INFERENCE_ON_VARIANT // Most likely done by accident, usually inference is trying for a particular type.
        WarnLevel.Error, // NATIVE_METHOD_OVERRIDE // May not work as expected.
        WarnLevel.Error, // GET_NODE_DEFAULT_WITHOUT_ONREADY // May not work as expected.
        WarnLevel.Error, // ONREADY_WITH_EXPORT // May not work as expected.
        WarnLevel.Warn, // ONREADY_WITH_CAST
        WarnLevel.Warn, // PROPERTY_USED_AS_FUNCTION
        WarnLevel.Warn, // CONSTANT_USED_AS_FUNCTION
        WarnLevel.Warn, // FUNCTION_USED_AS_PROPERTY
    ];

    private static readonly string[] s_names =
    [
        "UNASSIGNED_VARIABLE",
        "UNASSIGNED_VARIABLE_OP_ASSIGN",
        "UNUSED_VARIABLE",
        "UNUSED_LOCAL_CONSTANT",
        "UNUSED_PRIVATE_CLASS_VARIABLE",
        "UNUSED_PARAMETER",
        "UNUSED_SIGNAL",
        "SHADOWED_VARIABLE",
        "SHADOWED_VARIABLE_BASE_CLASS",
        "SHADOWED_GLOBAL_IDENTIFIER",
        "UNREACHABLE_CODE",
        "UNREACHABLE_PATTERN",
        "STANDALONE_EXPRESSION",
        "STANDALONE_TERNARY",
        "INCOMPATIBLE_TERNARY",
        "UNTYPED_DECLARATION",
        "INFERRED_DECLARATION",
        "UNSAFE_PROPERTY_ACCESS",
        "UNSAFE_METHOD_ACCESS",
        "UNSAFE_CAST",
        "UNSAFE_CALL_ARGUMENT",
        "UNSAFE_VOID_RETURN",
        "RETURN_VALUE_DISCARDED",
        "STATIC_CALLED_ON_INSTANCE",
        "MISSING_TOOL",
        "REDUNDANT_STATIC_UNLOAD",
        "REDUNDANT_AWAIT",
        "MISSING_AWAIT",
        "ASSERT_ALWAYS_TRUE",
        "ASSERT_ALWAYS_FALSE",
        "INTEGER_DIVISION",
        "NARROWING_CONVERSION",
        "INT_AS_ENUM_WITHOUT_CAST",
        "INT_AS_ENUM_WITHOUT_MATCH",
        "ENUM_VARIABLE_WITHOUT_DEFAULT",
        "EMPTY_FILE",
        "DEPRECATED_KEYWORD",
        "CONFUSABLE_IDENTIFIER",
        "CONFUSABLE_LOCAL_DECLARATION",
        "CONFUSABLE_LOCAL_USAGE",
        "CONFUSABLE_CAPTURE_REASSIGNMENT",
        "CONFUSABLE_TEMPORARY_MODIFICATION",
        "INFERENCE_ON_VARIANT",
        "NATIVE_METHOD_OVERRIDE",
        "GET_NODE_DEFAULT_WITHOUT_ONREADY",
        "ONREADY_WITH_EXPORT",
        "ONREADY_WITH_CAST",
        "PROPERTY_USED_AS_FUNCTION",
        "CONSTANT_USED_AS_FUNCTION",
        "FUNCTION_USED_AS_PROPERTY",
    ];

    public Code WarningCode { get; set; } = Code.WarningMax;

    public int StartLine { get; set; }

    public int StartColumn { get; set; }

    public int EndLine { get; set; }

    public int EndColumn { get; set; }

    /// <summary>The 0-based UTF-16 offset of the warning's start (not in Godot).</summary>
    public int StartOffset { get; set; }

    /// <summary>The 0-based UTF-16 offset of the warning's end (not in Godot).</summary>
    public int EndOffset { get; set; }

    public IReadOnlyList<string> Symbols { get; set; } = [];

    public string GetName() => GetNameFromCode(WarningCode);

    public string GetMessage()
    {
        var symbols = Symbols;
        string? Need(int amount, Func<string> message) => symbols.Count < amount ? "" : message();

        var message = WarningCode switch
        {
            Code.UnassignedVariable => Need(1, () => $"The variable \"{symbols[0]}\" is used before being assigned a value."),
            Code.UnassignedVariableOpAssign => Need(2, () => $"The variable \"{symbols[0]}\" is modified with the compound-assignment operator \"{symbols[1]}=\" but was not previously initialized."),
            Code.UnusedVariable => Need(1, () => $"The local variable \"{symbols[0]}\" is declared but never used in the block. If this is intended, prefix it with an underscore: \"_{symbols[0]}\"."),
            Code.UnusedLocalConstant => Need(1, () => $"The local constant \"{symbols[0]}\" is declared but never used in the block. If this is intended, prefix it with an underscore: \"_{symbols[0]}\"."),
            Code.UnusedPrivateClassVariable => Need(1, () => $"The class variable \"{symbols[0]}\" is declared but never used in the class."),
            Code.UnusedParameter => Need(2, () => $"The parameter \"{symbols[1]}\" is never used in the function \"{symbols[0]}()\". If this is intended, prefix it with an underscore: \"_{symbols[1]}\"."),
            Code.UnusedSignal => Need(1, () => $"The signal \"{symbols[0]}\" is declared but never explicitly used in the class."),
            Code.ShadowedVariable => Need(4, () => $"The local {symbols[0]} \"{symbols[1]}\" is shadowing an already-declared {symbols[2]} at line {symbols[3]} in the current class."),
            Code.ShadowedVariableBaseClass => Need(4, () => symbols.Count > 4
                ? $"The local {symbols[0]} \"{symbols[1]}\" is shadowing an already-declared {symbols[2]} at line {symbols[3]} in the base class \"{symbols[4]}\"."
                : $"The local {symbols[0]} \"{symbols[1]}\" is shadowing an already-declared {symbols[2]} in the base class \"{symbols[3]}\"."),
            Code.ShadowedGlobalIdentifier => Need(3, () => $"The {symbols[0]} \"{symbols[1]}\" has the same name as a {symbols[2]}."),
            Code.UnreachableCode => Need(1, () => $"Unreachable code (statement after return) in function \"{symbols[0]}()\"."),
            Code.UnreachablePattern => "Unreachable pattern (pattern after wildcard or bind).",
            Code.StandaloneExpression => "Standalone expression (the line may have no effect).",
            Code.StandaloneTernary => "Standalone ternary operator (the return value is being discarded).",
            Code.IncompatibleTernary => "Values of the ternary operator are not mutually compatible.",
            Code.UntypedDeclaration => Need(2, () => symbols[0] == "Function"
                ? $"{symbols[0]} \"{symbols[1]}()\" has no static return type."
                : $"{symbols[0]} \"{symbols[1]}\" has no static type."),
            Code.InferredDeclaration => Need(2, () => $"{symbols[0]} \"{symbols[1]}\" has an implicitly inferred static type."),
            Code.UnsafePropertyAccess => Need(2, () => $"The property \"{symbols[0]}\" is not present on the inferred type \"{symbols[1]}\" (but may be present on a subtype)."),
            Code.UnsafeMethodAccess => Need(2, () => $"The method \"{symbols[0]}()\" is not present on the inferred type \"{symbols[1]}\" (but may be present on a subtype)."),
            Code.UnsafeCast => Need(1, () => $"Casting \"Variant\" to \"{symbols[0]}\" is unsafe."),
            Code.UnsafeCallArgument => Need(5, () => $"The argument {symbols[0]} of the {symbols[1]} \"{symbols[2]}()\" requires the subtype \"{symbols[3]}\" but the supertype \"{symbols[4]}\" was provided."),
            Code.UnsafeVoidReturn => Need(2, () => $"The method \"{symbols[0]}()\" returns \"void\" but it's trying to return a call to \"{symbols[1]}()\" that can't be ensured to also be \"void\"."),
            Code.ReturnValueDiscarded => Need(1, () => $"The function \"{symbols[0]}()\" returns a value that will be discarded if not used."),
            Code.StaticCalledOnInstance => Need(2, () => $"The function \"{symbols[0]}()\" is a static function but was called from an instance. Instead, it should be directly called from the type: \"{symbols[1]}.{symbols[0]}()\"."),
            Code.MissingTool => "The base class script has the \"@tool\" annotation, but this script does not have it.",
            Code.RedundantStaticUnload => "The \"@static_unload\" annotation is redundant because the file does not have a class with static variables.",
            Code.RedundantAwait => "\"await\" keyword is unnecessary because the expression isn't a coroutine nor a signal.",
            Code.MissingAwait => "\"await\" keyword might be desired because the expression is a coroutine.",
            Code.AssertAlwaysTrue => "Assert statement is redundant because the expression is always true.",
            Code.AssertAlwaysFalse => "Assert statement will raise an error because the expression is always false.",
            Code.IntegerDivision => "Integer division. Decimal part will be discarded.",
            Code.NarrowingConversion => "Narrowing conversion (float is converted to int and loses precision).",
            Code.IntAsEnumWithoutCast => "Integer used when an enum value is expected. If this is intended, cast the integer to the enum type using the \"as\" keyword.",
            Code.IntAsEnumWithoutMatch => Need(3, () => $"Cannot {symbols[0]} {symbols[1]} as Enum \"{symbols[2]}\": no enum member has matching value."),
            Code.EnumVariableWithoutDefault => Need(1, () => $"The variable \"{symbols[0]}\" has an enum type and does not set an explicit default value. The default will be set to \"0\"."),
            Code.EmptyFile => "Empty script file.",
            Code.DeprecatedKeyword => Need(2, () => $"The \"{symbols[0]}\" keyword is deprecated and will be removed in a future release. Please replace it with \"{symbols[1]}\"."),
            Code.ConfusableIdentifier => Need(1, () => $"The identifier \"{symbols[0]}\" has misleading characters and might be confused with something else."),
            Code.ConfusableLocalDeclaration => Need(2, () => $"The {symbols[0]} \"{symbols[1]}\" is declared below in the parent block."),
            Code.ConfusableLocalUsage => Need(1, () => $"The identifier \"{symbols[0]}\" will be shadowed below in the block."),
            Code.ConfusableCaptureReassignment => Need(1, () => $"Reassigning lambda capture does not modify the outer local variable \"{symbols[0]}\"."),
            Code.ConfusableTemporaryModification => Need(2, () => symbols.Count > 2
                ? $"The built-in property \"{symbols[1]}\" will not be modified as a result of calling the method \"{symbols[2]}()\". Consider assigning the desired value to the property instead, or check the \"{symbols[0]}\" class for a specialized API."
                : $"The built-in property \"{symbols[1]}\" will not be modified in the assignment chain. Consider using a temporary variable and assigning it back instead, or check the \"{symbols[0]}\" class for a specialized API."),
            Code.InferenceOnVariant => Need(1, () => $"The {symbols[0]} type is being inferred from a Variant value, so it will be typed as Variant."),
            Code.NativeMethodOverride => Need(2, () => $"The method \"{symbols[0]}()\" overrides a method from native class \"{symbols[1]}\". This won't be called by the engine and may not work as expected."),
            Code.GetNodeDefaultWithoutOnready => Need(1, () => $"The default value uses \"{symbols[0]}\" which won't return nodes in the scene tree before \"_ready()\" is called. Use the \"@onready\" annotation to solve this."),
            Code.OnreadyWithExport => "\"@onready\" will set the default value after \"@export\" takes effect and will override it.",
            Code.OnreadyWithCast => Need(1, () => $"\"as\" will silently return \"null\" if the type of \"{symbols[0]}\" is wrong. Prefer assigning the node directly to an explicitly typed variable to get an error in such cases."),
            // Never produced. These warnings migrated from 3.x by mistake.
            _ => null,
        };
        return message ?? ""; // Godot: "Invalid GDScript warning".
    }

    public static WarnLevel GetDefaultValue(Code code) =>
        code is < 0 or >= Code.WarningMax ? WarnLevel.Ignore : s_defaultWarningLevels[(int)code];

    /// <summary>Godot's <c>get_property_info</c>: the project setting's description.</summary>
    public static PropertyInfo GetPropertyInfo(Code code) =>
        new(VariantType.Int, GetSettingPathFromCode(code), PropertyHint.Enum, "Ignore,Warn,Error");

    public static string GetNameFromCode(Code code) =>
        code is < 0 or >= Code.WarningMax ? "" : s_names[(int)code];

    public static string GetSettingPathFromCode(Code code) =>
        "debug/gdscript/warnings/" + GetNameFromCode(code).ToLowerInvariant();

    public static Code GetCodeFromName(string name)
    {
        for (var i = 0; i < (int)Code.WarningMax; i++)
        {
            if (s_names[i] == name)
            {
                return (Code)i;
            }
        }
        return Code.WarningMax;
    }
}

/// <summary>
/// The warning settings Godot reads from the project (<c>GDScriptParser::update_project_settings</c>): whether warnings
/// are on, each warning's level and the directory rules. Godot keeps them in static state; here a parser takes them.
/// </summary>
public sealed class GDScriptWarningSettings
{
    private readonly GDScriptWarning.WarnLevel[] _levels = new GDScriptWarning.WarnLevel[(int)GDScriptWarning.Code.WarningMax];

    public GDScriptWarningSettings()
    {
        for (var i = 0; i < _levels.Length; i++)
        {
            _levels[i] = GDScriptWarning.GetDefaultValue((GDScriptWarning.Code)i);
        }
    }

    /// <summary>The settings of a project that sets nothing: every warning at its default level.</summary>
    public static GDScriptWarningSettings Default { get; } = new();

    /// <summary>Godot's <c>!debug/gdscript/warnings/enable</c>.</summary>
    public bool IsProjectIgnoringWarnings { get; set; }

    /// <summary>
    /// The <c>debug/gdscript/warnings/directory_rules</c>: directories (with a trailing slash) and whether their scripts'
    /// warnings are excluded, sorted from the deepest directory (as Godot sorts them).
    /// </summary>
    public List<WarningDirectoryRule> DirectoryRules { get; } = [];

    public GDScriptWarning.WarnLevel GetLevel(GDScriptWarning.Code code) => _levels[(int)code];

    public void SetLevel(GDScriptWarning.Code code, GDScriptWarning.WarnLevel level) => _levels[(int)code] = level;

    /// <summary>Godot's <c>WarningDirectoryRule</c>.</summary>
    public sealed record WarningDirectoryRule(string DirectoryPath, WarningDirectoryRule.Decision RuleDecision)
    {
        public enum Decision
        {
            Exclude,
            Include,
            Max,
        }
    }
}
