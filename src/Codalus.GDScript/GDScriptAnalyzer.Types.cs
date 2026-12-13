// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (make_*_reduced_value, make_*_from_element_datatype,
// make_variable_default_value, type_from_*, get_function_signature, validate_call_arg, is_shadowing,
// warn_confusable_temporary_modification, get_operation_type, is_type_compatible, check_type_compatibility), tag
// 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

using System.Globalization;

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    // ---- Constant values of expressions the analyzer didn't fold (constants' initializers, annotation arguments) ----

    private Variant MakeExpressionReducedValue(ExpressionNode? expression, out bool isReduced)
    {
        isReduced = false;
        if (expression == null)
        {
            return Variant.Nil;
        }

        if (expression.IsConstant)
        {
            isReduced = true;
            return expression.ReducedValue;
        }

        return expression switch
        {
            ArrayNode array => MakeArrayReducedValue(array, out isReduced),
            DictionaryNode dictionary => MakeDictionaryReducedValue(dictionary, out isReduced),
            SubscriptNode subscript => MakeSubscriptReducedValue(subscript, out isReduced),
            CallNode call => MakeCallReducedValue(call, out isReduced),
            BinaryOpNode binaryOp => MakeBinaryOpReducedValue(binaryOp, out isReduced),
            TernaryOpNode ternaryOp => MakeTernaryOpReducedValue(ternaryOp, out isReduced),
            CastNode cast => MakeCastReducedValue(cast, out isReduced),
            TypeTestNode typeTest => MakeTypeTestReducedValue(typeTest, out isReduced),
            _ => Variant.Nil,
        };
    }

    private Variant MakeArrayReducedValue(ArrayNode arrayNode, out bool isReduced)
    {
        isReduced = false;
        var array = arrayNode.GetDatatype().HasContainerElementType(0) ? MakeArrayFromElementDatatype(arrayNode.GetDatatype().GetContainerElementType(0)) : new GodotArray();

        foreach (var element in arrayNode.Elements)
        {
            var elementValue = MakeExpressionReducedValue(element, out var isElementValueReduced);
            if (!isElementValueReduced)
            {
                return Variant.Nil;
            }

            array.Items.Add(elementValue);
        }

        array.IsReadOnly = true;

        isReduced = true;
        return new Variant(VariantType.Array, array);
    }

    private Variant MakeDictionaryReducedValue(DictionaryNode dictionaryNode, out bool isReduced)
    {
        isReduced = false;
        var dictionaryType = dictionaryNode.GetDatatype();
        var dictionary = dictionaryType.HasContainerElementTypes()
            ? MakeDictionaryFromElementDatatype(dictionaryType.GetContainerElementTypeOrVariant(0), dictionaryType.GetContainerElementTypeOrVariant(1))
            : new GodotDictionary();

        foreach (var element in dictionaryNode.Elements)
        {
            var elementKey = MakeExpressionReducedValue(element.Key, out var isElementKeyReduced);
            if (!isElementKeyReduced)
            {
                return Variant.Nil;
            }

            var elementValue = MakeExpressionReducedValue(element.Value, out var isElementValueReduced);
            if (!isElementValueReduced)
            {
                return Variant.Nil;
            }

            dictionary.Set(elementKey, elementValue);
        }

        dictionary.IsReadOnly = true;

        isReduced = true;
        return new Variant(VariantType.Dictionary, dictionary);
    }

    private Variant MakeSubscriptReducedValue(SubscriptNode subscript, out bool isReduced)
    {
        isReduced = false;
        if (subscript.Base == null || subscript.Index == null)
        {
            return Variant.Nil;
        }

        var baseValue = MakeExpressionReducedValue(subscript.Base, out var isBaseValueReduced);
        if (!isBaseValueReduced)
        {
            return Variant.Nil;
        }

        if (subscript.IsAttribute)
        {
            if (VariantOps.IsOpaque(baseValue))
            {
                // A value the port doesn't compute: its members are constant too, but unknown.
                isReduced = true;
                return VariantOps.Opaque(subscript.GetDatatype().BuiltinType);
            }
            var value = GetNamed(baseValue, subscript.Attribute!.Name, out var isValid);
            isReduced = isValid;
            return isValid ? value : Variant.Nil;
        }
        else
        {
            var indexValue = MakeExpressionReducedValue(subscript.Index, out var isIndexValueReduced);
            if (!isIndexValueReduced)
            {
                return Variant.Nil;
            }

            if (VariantOps.IsOpaque(baseValue) || VariantOps.IsOpaque(indexValue))
            {
                isReduced = true;
                return VariantOps.Opaque(subscript.GetDatatype().BuiltinType);
            }
            var value = GetIndexed(baseValue, indexValue, out var isValid);
            isReduced = isValid;
            return isValid ? value : Variant.Nil;
        }
    }

    private Variant MakeCallReducedValue(CallNode call, out bool isReduced)
    {
        isReduced = false;
        if (call.GetCalleeType() == NodeType.Identifier)
        {
            VariantType type;
            if (call.FunctionName == "Array")
            {
                type = VariantType.Array;
            }
            else if (call.FunctionName == "Dictionary")
            {
                type = VariantType.Dictionary;
            }
            else
            {
                return Variant.Nil;
            }

            var args = new List<Variant>();
            foreach (var argument in call.Arguments)
            {
                var argValue = MakeExpressionReducedValue(argument, out var isArgValueReduced);
                if (!isArgValueReduced)
                {
                    return Variant.Nil;
                }
                args.Add(argValue);
            }

            var result = _env.ConstructChecked(type, args, out var ce);
            if (ce.Error != CallError.ErrorKind.Ok)
            {
                return Variant.Nil;
            }

            isReduced = true;
            return MakeReadOnlyCopy(result);
        }

        return Variant.Nil;
    }

    // Godot's make_read_only() on a constructed container: a copy, so the arguments stay as they are.
    private static Variant MakeReadOnlyCopy(Variant value)
    {
        switch (value.Value)
        {
            case GodotArray a:
            {
                var copy = new GodotArray { ElementType = a.ElementType, ElementClassName = a.ElementClassName, ElementScript = a.ElementScript, IsReadOnly = true };
                copy.Items.AddRange(a.Items);
                return new Variant(value.Type, copy);
            }
            case GodotDictionary d:
            {
                var copy = new GodotDictionary
                {
                    KeyType = d.KeyType,
                    KeyClassName = d.KeyClassName,
                    KeyScript = d.KeyScript,
                    ValueType = d.ValueType,
                    ValueClassName = d.ValueClassName,
                    ValueScript = d.ValueScript,
                };
                copy.Entries.AddRange(d.Entries);
                copy.IsReadOnly = true;
                return new Variant(value.Type, copy);
            }
            default:
                return value;
        }
    }

    private Variant MakeBinaryOpReducedValue(BinaryOpNode binaryOp, out bool isReduced)
    {
        isReduced = false;
        if (binaryOp.VariantOp == VariantOperator.Max)
        {
            return Variant.Nil;
        }

        var leftOpValue = MakeExpressionReducedValue(binaryOp.LeftOperand, out var isLeftOpValueReduced);
        if (!isLeftOpValueReduced)
        {
            return Variant.Nil;
        }

        var rightOpValue = MakeExpressionReducedValue(binaryOp.RightOperand, out var isRightOpValueReduced);
        if (!isRightOpValueReduced)
        {
            return Variant.Nil;
        }

        var result = VariantOps.Evaluate(binaryOp.VariantOp, leftOpValue, rightOpValue, out var valid);
        if (!valid)
        {
            return Variant.Nil;
        }

        isReduced = true;
        return result.Type is VariantType.Array or VariantType.Dictionary ? MakeReadOnlyCopy(result) : result;
    }

    private Variant MakeTernaryOpReducedValue(TernaryOpNode ternaryOp, out bool isReduced)
    {
        isReduced = false;
        var conditionValue = MakeExpressionReducedValue(ternaryOp.Condition, out var isConditionValueReduced);
        if (!isConditionValueReduced)
        {
            return Variant.Nil;
        }

        var trueExprValue = MakeExpressionReducedValue(ternaryOp.TrueExpr, out var isTrueExprValueReduced);
        if (!isTrueExprValueReduced)
        {
            return Variant.Nil;
        }

        var falseExprValue = MakeExpressionReducedValue(ternaryOp.FalseExpr, out var isFalseExprValueReduced);
        if (!isFalseExprValueReduced)
        {
            return Variant.Nil;
        }

        isReduced = true;
        return VariantOps.Booleanize(conditionValue) ? trueExprValue : falseExprValue;
    }

    private Variant MakeCastReducedValue(CastNode cast, out bool isReduced)
    {
        isReduced = false;
        var operandValue = MakeExpressionReducedValue(cast.Operand, out var isOperandValueReduced);
        if (!isOperandValueReduced)
        {
            return Variant.Nil;
        }

        var castType = TypeFromMetatype(ResolveDatatype(cast.CastType));

        if (!castType.IsSet())
        {
            return Variant.Nil;
        }

        if (castType.IsVariant())
        {
            isReduced = true;
            return operandValue;
        }

        if (castType.TypeKind is DataType.Kind.Builtin or DataType.Kind.Enum)
        {
            var result = _env.ConstructChecked(castType.BuiltinType, [operandValue], out var ce);
            if (ce.Error != CallError.ErrorKind.Ok)
            {
                return Variant.Nil;
            }

            if (result.Value is GodotArray source)
            {
                var array = castType.HasContainerElementType(0) ? MakeArrayFromElementDatatype(castType.GetContainerElementType(0)) : new GodotArray();
                array.Items.AddRange(source.Items);
                array.IsReadOnly = true;
                result = new Variant(VariantType.Array, array);
            }
            else if (result.Value is GodotDictionary sourceDictionary)
            {
                var dictionary = castType.HasContainerElementTypes()
                    ? MakeDictionaryFromElementDatatype(castType.GetContainerElementTypeOrVariant(0), castType.GetContainerElementTypeOrVariant(1))
                    : new GodotDictionary();
                dictionary.Entries.AddRange(sourceDictionary.Entries);
                dictionary.IsReadOnly = true;
                result = new Variant(VariantType.Dictionary, dictionary);
            }

            isReduced = true;
            return result;
        }

        return Variant.Nil;
    }

    private Variant MakeTypeTestReducedValue(TypeTestNode typeTest, out bool isReduced)
    {
        isReduced = false;
        var operandValue = MakeExpressionReducedValue(typeTest.Operand, out var isOperandValueReduced);
        if (!isOperandValueReduced || typeTest.TestType == null)
        {
            return Variant.Nil;
        }

        var testType = TypeFromMetatype(typeTest.TestType.GetDatatype());
        if (!testType.IsSet())
        {
            return Variant.Nil;
        }

        var operandType = TypeFromVariant(operandValue, typeTest.Operand);
        if (!operandType.IsSet())
        {
            return Variant.Nil;
        }

        var result = false;
        if (IsTypeCompatibleStrictCollections(testType, operandType))
        {
            result = testType.BuiltinType != VariantType.Object || operandValue.Type != VariantType.Nil;
        }

        isReduced = true;
        return result;
    }

    private IScriptType? ElementScriptOf(DataType elementDatatype, Node? sourceNode, out bool failed)
    {
        failed = false;
        var scriptType = elementDatatype.ScriptType;
        if (elementDatatype.TypeKind == DataType.Kind.Class && scriptType == null && elementDatatype.ClassType != null)
        {
            GetDependedShallowScript(elementDatatype.ScriptPath, out var err);
            if (err != GodotError.Ok)
            {
                PushError($"Error while getting cache for script \"{elementDatatype.ScriptPath}\".", sourceNode);
                failed = true;
                return null;
            }
            scriptType = _parser.Cache!.GetScriptForClass(elementDatatype.ClassType, elementDatatype.ScriptPath);
        }
        return scriptType;
    }

    private GodotArray MakeArrayFromElementDatatype(DataType elementDatatype, Node? sourceNode = null)
    {
        var array = new GodotArray();

        if (elementDatatype.BuiltinType == VariantType.Object)
        {
            var scriptType = ElementScriptOf(elementDatatype, sourceNode, out var failed);
            if (failed)
            {
                return array;
            }
            array.ElementType = VariantType.Object;
            array.ElementClassName = elementDatatype.NativeType;
            array.ElementScript = scriptType;
        }
        else
        {
            array.ElementType = elementDatatype.BuiltinType;
        }

        return array;
    }

    private GodotDictionary MakeDictionaryFromElementDatatype(DataType keyElementDatatype, DataType valueElementDatatype, Node? sourceNode = null)
    {
        var dictionary = new GodotDictionary();
        var keyName = "";
        IScriptType? keyScript = null;
        var valueName = "";
        IScriptType? valueScript = null;

        if (keyElementDatatype.BuiltinType == VariantType.Object)
        {
            keyScript = ElementScriptOf(keyElementDatatype, sourceNode, out var failed);
            if (failed)
            {
                return dictionary;
            }
            keyName = keyElementDatatype.NativeType;
        }

        if (valueElementDatatype.BuiltinType == VariantType.Object)
        {
            valueScript = ElementScriptOf(valueElementDatatype, sourceNode, out var failed);
            if (failed)
            {
                return dictionary;
            }
            valueName = valueElementDatatype.NativeType;
        }

        dictionary.KeyType = keyElementDatatype.BuiltinType;
        dictionary.KeyClassName = keyName;
        dictionary.KeyScript = keyScript;
        dictionary.ValueType = valueElementDatatype.BuiltinType;
        dictionary.ValueClassName = valueName;
        dictionary.ValueScript = valueScript;
        return dictionary;
    }

    /// <summary>Godot's <c>make_variable_default_value()</c>: a member variable's initial value, as far as it's constant.</summary>
    internal Variant MakeVariableDefaultValue(VariableNode variable)
    {
        var result = Variant.Nil;

        if (variable.Initializer != null)
        {
            var initializerValue = MakeExpressionReducedValue(variable.Initializer, out var isInitializerValueReduced);
            if (isInitializerValueReduced)
            {
                result = initializerValue;
            }
        }
        else
        {
            var datatype = variable.GetDatatype();
            if (datatype.IsHardType())
            {
                if (datatype.TypeKind == DataType.Kind.Builtin && datatype.BuiltinType != VariantType.Object)
                {
                    if (datatype.BuiltinType == VariantType.Array && datatype.HasContainerElementType(0))
                    {
                        result = new Variant(VariantType.Array, MakeArrayFromElementDatatype(datatype.GetContainerElementType(0)));
                    }
                    else if (datatype.BuiltinType == VariantType.Dictionary && datatype.HasContainerElementTypes())
                    {
                        var key = datatype.GetContainerElementTypeOrVariant(0);
                        var value = datatype.GetContainerElementTypeOrVariant(1);
                        result = new Variant(VariantType.Dictionary, MakeDictionaryFromElementDatatype(key, value));
                    }
                    else
                    {
                        result = VariantOps.DefaultValue(datatype.BuiltinType);
                    }
                }
                else if (datatype.TypeKind == DataType.Kind.Enum)
                {
                    result = 0L;
                }
            }
        }

        return result;
    }

    // ---- Types of values and properties ----

    private DataType TypeFromScript(IScriptType? script, Node? source, bool isMetaType)
    {
        if (script == null)
        {
            _parser.InternalErrors.Add("Condition \"!p_script.is_valid()\" is true.");
            return new DataType();
        }

        var result = new DataType
        {
            IsConstant = true,
            TypeKind = DataType.Kind.Native,
            BuiltinType = VariantType.Object,
            Source = DataType.TypeSource.AnnotatedExplicit, // Constant has explicit type.
            IsMetaType = isMetaType,
        };

        if (script is GDScriptResource gds)
        {
            // This might be an inner class, so we want to get the parser for the root.
            // But still get the inner class from that tree.
            var scriptPath = gds.ScriptPath;
            var parserRef = _parser.GetDependedParserFor(scriptPath);
            if (parserRef == null)
            {
                PushError($"Could not find script \"{scriptPath}\".", source);
                return new DataType { TypeKind = DataType.Kind.Variant };
            }
            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
            ClassNode? found = null;
            if (err == GodotError.Ok)
            {
                found = parserRef.GetParser().FindClass(gds.FullyQualifiedName);
                if (found != null)
                {
                    err = ResolveClassInheritance(found, source);
                }
            }
            if (err != GodotError.Ok || found == null)
            {
                PushError($"Could not resolve script \"{scriptPath}\".", source);
                return new DataType { TypeKind = DataType.Kind.Variant };
            }

            result.TypeKind = DataType.Kind.Class;
            result.NativeType = found.GetDatatype().NativeType;
            result.ClassType = found;
            result.ScriptPath = parserRef.GetParser().ScriptPath;
        }
        else
        {
            result.TypeKind = DataType.Kind.Script;
            result.NativeType = script.InstanceBaseType;
            result.ScriptPath = script.Path;
        }
        result.ScriptType = script;

        return result;
    }

    private DataType TypeFromVariant(Variant value, Node? source)
    {
        var result = new DataType
        {
            IsConstant = true,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = value.Type,
            Source = DataType.TypeSource.AnnotatedExplicit, // Constant has explicit type.
        };

        if (value.Value is GodotArray array && value.Type == VariantType.Array)
        {
            if (array.ElementScript is IScriptType elementScript)
            {
                result.SetContainerElementType(0, TypeFromMetatype(TypeFromScript(elementScript, source, true)));
            }
            else if (array.ElementClassName.Length > 0)
            {
                result.SetContainerElementType(0, TypeFromMetatype(MakeNativeMetaType(array.ElementClassName)));
            }
            else if (array.ElementType != VariantType.Nil)
            {
                result.SetContainerElementType(0, TypeFromMetatype(MakeBuiltinMetaType(array.ElementType)));
            }
        }
        else if (value.Value is GodotDictionary dict)
        {
            if (dict.KeyScript is IScriptType keyScript)
            {
                result.SetContainerElementType(0, TypeFromMetatype(TypeFromScript(keyScript, source, true)));
            }
            else if (dict.KeyClassName.Length > 0)
            {
                result.SetContainerElementType(0, TypeFromMetatype(MakeNativeMetaType(dict.KeyClassName)));
            }
            else if (dict.KeyType != VariantType.Nil)
            {
                result.SetContainerElementType(0, TypeFromMetatype(MakeBuiltinMetaType(dict.KeyType)));
            }
            if (dict.ValueScript is IScriptType valueScript)
            {
                result.SetContainerElementType(1, TypeFromMetatype(TypeFromScript(valueScript, source, true)));
            }
            else if (dict.ValueClassName.Length > 0)
            {
                result.SetContainerElementType(1, TypeFromMetatype(MakeNativeMetaType(dict.ValueClassName)));
            }
            else if (dict.ValueType != VariantType.Nil)
            {
                result.SetContainerElementType(1, TypeFromMetatype(MakeBuiltinMetaType(dict.ValueType)));
            }
        }
        else if (value.Type == VariantType.Object)
        {
            // Object is treated as a native type, not a builtin type.
            result.TypeKind = DataType.Kind.Native;

            if (value.Value is not GodotObject obj)
            {
                if (value.Value is OpaqueValue)
                {
                    // An object the port doesn't compute: it's an Object, but no more is known.
                    result.NativeType = "Object";
                    return result;
                }
                return new DataType();
            }
            result.NativeType = obj.ClassName;

            // Check if value is a script itself.
            var isMetaType = obj.IsScriptResource;
            var scr = obj.Script;

            if (scr != null)
            {
                result = TypeFromScript(scr, source, isMetaType);
            }
            else
            {
                result.TypeKind = DataType.Kind.Native;
                if (result.NativeType == "GDScriptNativeClass")
                {
                    result.IsMetaType = true;
                    if (obj.NativeClassName.Length > 0)
                    {
                        result.NativeType = obj.NativeClassName;
                    }
                }
            }
        }

        return result;
    }

    private static DataType TypeFromMetatype(DataType metaType)
    {
        var result = metaType.Copy();
        result.IsMetaType = false;
        result.IsPseudoType = false;
        if (metaType.TypeKind == DataType.Kind.Enum)
        {
            result.BuiltinType = VariantType.Int;
        }
        else
        {
            result.IsConstant = false;
        }
        return result;
    }

    private DataType TypeFromPropertyHintString(string typeName)
    {
        var result = new DataType { Source = DataType.TypeSource.AnnotatedExplicit, IsConstant = false };

        var builtinType = GDScriptParser.GetBuiltinType(typeName);
        if (builtinType < VariantType.VariantMax)
        {
            // Built-in type.
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = builtinType;
        }
        else if (ClassExists(typeName))
        {
            result.TypeKind = DataType.Kind.Native;
            result.BuiltinType = VariantType.Object;
            result.NativeType = typeName;
        }
        else if (_env.IsGlobalClass(typeName))
        {
            // Just load this as it shouldn't be a GDScript.
            var script = _env.LoadScript(_env.GetGlobalClassPath(typeName));
            result.TypeKind = DataType.Kind.Script;
            result.BuiltinType = VariantType.Object;
            result.NativeType = script?.InstanceBaseType ?? _env.GetGlobalClassNativeBase(typeName);
            result.ScriptType = script;
        }
        else
        {
            result.TypeKind = DataType.Kind.Variant;
            if (typeName != "Variant")
            {
                _parser.InternalErrors.Add("Could not find type from property hint string.");
            }
        }

        return result;
    }

    private DataType TypeFromProperty(PropertyInfo property, bool isArg, Node? source)
    {
        var result = new DataType { Source = DataType.TypeSource.AnnotatedExplicit };
        if (property.Type == VariantType.Nil && (isArg || property.Usage.HasFlag(PropertyUsageFlags.NilIsVariant)))
        {
            // Variant
            result.TypeKind = DataType.Kind.Variant;
            return result;
        }
        result.BuiltinType = property.Type;
        if (property.Type == VariantType.Object)
        {
            var className = property.ClassName.Length == 0 ? "Object" : property.ClassName;
            if (_env.IsGlobalClass(className))
            {
                result = TypeFromMetatype(MakeGlobalClassMetaType(className, source));
            }
            else if (ClassExists(className))
            {
                result.TypeKind = DataType.Kind.Native;
                result.NativeType = className;
            }
            else
            {
                PushError($"Parser Bug: Could not make datatype from class '{className}'", null);
                result.TypeKind = DataType.Kind.Variant;
            }
        }
        else
        {
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = property.Type;
            if (property.Type == VariantType.Array && property.Hint == PropertyHint.ArrayType)
            {
                result.SetContainerElementType(0, TypeFromPropertyHintString(property.HintString));
            }
            else if (property.Type == VariantType.Dictionary && property.Hint == PropertyHint.DictionaryType)
            {
                var parts = property.HintString.Split(';');
                result.SetContainerElementType(0, TypeFromPropertyHintString(parts[0]));
                result.SetContainerElementType(1, TypeFromPropertyHintString(parts.Length > 1 ? parts[1] : ""));
            }
            else if (property.Type == VariantType.Int)
            {
                // Check if it's enum.
                if (property.Usage.HasFlag(PropertyUsageFlags.ClassIsEnum) && property.ClassName.Length > 0)
                {
                    if (_env.IsGlobalEnum(property.ClassName))
                    {
                        result = MakeGlobalEnumType(property.ClassName, "", false);
                        result.IsConstant = false;
                    }
                    else
                    {
                        var names = property.ClassName.Split(EnumSeparator);
                        if (names.Length == 2)
                        {
                            result = MakeEnumType(names[1], names[0], false);
                            result.IsConstant = false;
                        }
                    }
                }
                // PROPERTY_USAGE_CLASS_IS_BITFIELD: BitField[T] isn't supported (yet?), use plain int.
            }
        }
        return result;
    }

    // ---- Calls ----

    private bool GetFunctionSignature(Node source, bool isConstructor, DataType baseTypeIn, string function, out DataType returnType, List<DataType> parTypes, out int defaultArgCount, out MethodFlags methodFlags, out string nativeClass)
    {
        var baseType = baseTypeIn.Copy();
        returnType = new DataType();
        methodFlags = MethodFlags.Default;
        defaultArgCount = 0;
        nativeClass = "";
        var functionName = function;

        var wasEnum = false;
        if (baseType.TypeKind == DataType.Kind.Enum)
        {
            wasEnum = true;
            if (baseType.IsMetaType)
            {
                // Enum type can be treated as a dictionary value.
                baseType.TypeKind = DataType.Kind.Builtin;
                baseType.IsMetaType = false;
            }
            else
            {
                PushError("Cannot call function on enum value.", source);
                return false;
            }
        }

        if (baseType.TypeKind == DataType.Kind.Builtin)
        {
            // Construct a base type to get methods.
            foreach (var e in _env.GetBuiltinMethodList(baseType.BuiltinType))
            {
                if (e.Name == function)
                {
                    FunctionSignatureFromInfo(e, out returnType, parTypes, out defaultArgCount, out methodFlags, source);
                    // Cannot use non-const methods on enums.
                    if (!methodFlags.HasFlag(MethodFlags.Static) && wasEnum && !e.Flags.HasFlag(MethodFlags.Const))
                    {
                        PushError($"Cannot call non-const Dictionary function \"{function}()\" on enum \"{baseType.EnumType}\".", source);
                    }
                    return true;
                }
            }

            return false;
        }

        var baseNative = baseType.NativeType;
        if (baseNative.Length > 0)
        {
            // Empty native class might happen in some Script implementations.
            // Just ignore it.
            if (!ClassExists(baseNative))
            {
                PushError($"Native class {baseNative} used in script doesn't exist or isn't exposed.", source);
                return false;
            }
            else if (isConstructor && _env.IsAbstract(baseNative))
            {
                if (baseType.TypeKind == DataType.Kind.Class)
                {
                    PushError($"Class \"{GodotString.GetFile(baseType.ClassType!.Fqcn)}\" cannot be constructed as it is based on abstract native class \"{baseNative}\".", source);
                }
                else if (baseType.TypeKind == DataType.Kind.Script)
                {
                    PushError($"Script \"{GodotString.GetFile(baseType.ScriptPath)}\" cannot be constructed as it is based on abstract native class \"{baseNative}\".", source);
                }
                else
                {
                    PushError($"Native class \"{baseNative}\" cannot be constructed as it is abstract.", source);
                }
                return false;
            }
        }

        if (isConstructor)
        {
            functionName = "_init";
            methodFlags |= MethodFlags.Static;
        }

        var baseClass = baseType.ClassType;
        FunctionNode? foundFunction = null;

        while (foundFunction == null && baseClass != null)
        {
            if (baseClass.HasMember(functionName))
            {
                if (baseClass.GetMember(functionName).Type != ClassNode.Member.MemberType.Function)
                {
                    // TODO: If this is Callable it can have a better error message.
                    PushError($"Member \"{functionName}\" is not a function.", source);
                    return false;
                }

                ResolveClassMember(baseClass, functionName, source);
                foundFunction = baseClass.GetMember(functionName).Function;
            }

            ResolveClassInheritance(baseClass, source);
            baseClass = baseClass.BaseType.ClassType;
        }

        if (foundFunction != null)
        {
            if (foundFunction.IsAbstract)
            {
                methodFlags |= MethodFlags.VirtualRequired;
            }
            if (isConstructor || foundFunction.IsStatic)
            {
                methodFlags |= MethodFlags.Static;
            }
            foreach (var parameter in foundFunction.Parameters)
            {
                parTypes.Add(parameter.GetDatatype());
                if (parameter.Initializer != null)
                {
                    defaultArgCount++;
                }
            }
            if (foundFunction.IsVararg())
            {
                methodFlags |= MethodFlags.Vararg;
            }
            returnType = isConstructor ? baseType.Copy() : foundFunction.GetDatatype();
            returnType.IsMetaType = false;
            returnType.IsCoroutine = foundFunction.IsCoroutine;

            return true;
        }

        // Godot asks a non-GDScript base script for its methods here; the project's scripts are GDScript, whose
        // methods the class walk above found.

        // If the base is a script, it might be trying to access members of the Script class itself.
        if (baseType.IsMetaType && !isConstructor && baseType.TypeKind is DataType.Kind.Script or DataType.Kind.Class)
        {
            var scriptClass = baseType.TypeKind == DataType.Kind.Script ? baseType.ScriptType?.ClassName ?? "" : "GDScript";

            if (_env.GetMethodInfo(scriptClass, functionName) is { } scriptInfo)
            {
                return FunctionSignatureFromInfo(scriptInfo, out returnType, parTypes, out defaultArgCount, out methodFlags, source);
            }
        }

        if (isConstructor)
        {
            // Native types always have a default constructor.
            returnType = baseType.Copy();
            returnType.Source = DataType.TypeSource.AnnotatedExplicit;
            returnType.IsMetaType = false;
            return true;
        }

        if (_env.GetMethodInfo(baseNative, functionName) is { } info)
        {
            var valid = FunctionSignatureFromInfo(info, out returnType, parTypes, out defaultArgCount, out methodFlags, source);
            if (valid && _env.HasSingleton(baseNative))
            {
                methodFlags |= MethodFlags.Static;
            }
            nativeClass = _env.GetMethodClass(baseNative, functionName);
            return valid;
        }

        return false;
    }

    private bool FunctionSignatureFromInfo(MethodInfo info, out DataType returnType, List<DataType> parTypes, out int defaultArgCount, out MethodFlags methodFlags, Node? source)
    {
        returnType = TypeFromProperty(info.ReturnVal, false, source);
        defaultArgCount = info.DefaultArguments.Count;
        methodFlags = info.Flags;

        foreach (var e in info.Arguments)
        {
            parTypes.Add(TypeFromProperty(e, true, source));
        }
        return true;
    }

    private void ValidateCallArg(MethodInfo method, CallNode call)
    {
        var argTypes = new List<DataType>();

        foreach (var e in method.Arguments)
        {
            argTypes.Add(TypeFromProperty(e, true, call));
        }

        ValidateCallArg(argTypes, method.DefaultArguments.Count, method.Flags.HasFlag(MethodFlags.Vararg), call);
    }

    private void ValidateCallArg(List<DataType> parTypes, int defaultArgsCount, bool isVararg, CallNode call)
    {
        if (call.Arguments.Count < parTypes.Count - defaultArgsCount)
        {
            PushError($"Too few arguments for \"{call.FunctionName}()\" call. Expected at least {parTypes.Count - defaultArgsCount} but received {call.Arguments.Count}.", call);
        }
        if (!isVararg && call.Arguments.Count > parTypes.Count)
        {
            PushError($"Too many arguments for \"{call.FunctionName}()\" call. Expected at most {parTypes.Count} but received {call.Arguments.Count}.", call.Arguments[parTypes.Count]);
        }

        for (var i = 0; i < call.Arguments.Count; ++i)
        {
            if (i >= parTypes.Count)
            {
                // Already on vararg place.
                break;
            }
            var parType = parTypes[i];
            var argNumber = (i + 1).ToString(CultureInfo.InvariantCulture);

            if (parType.IsHardType() && call.Arguments[i].IsConstant)
            {
                UpdateConstExpressionBuiltinType(call.Arguments[i], parType, "pass");
            }
            var argType = call.Arguments[i].GetDatatype();

            if (argType.IsVariant() || !argType.IsHardType())
            {
                // Argument can be anything, so this is unsafe (unless the parameter is a hard variant).
                if (!(parType.IsHardType() && parType.IsVariant()))
                {
                    MarkNodeUnsafe(call.Arguments[i]);
                    _parser.PushWarning(call.Arguments[i], GDScriptWarning.Code.UnsafeCallArgument, argNumber, "function", call.FunctionName, parType.ToString(), argType.ToStringStrict());
                }
            }
            else if (parType.IsHardType() && !IsTypeCompatible(parType, argType, true))
            {
                if (!IsTypeCompatible(argType, parType))
                {
                    PushError($"Invalid argument for \"{call.FunctionName}()\" function: argument {argNumber} should be \"{parType}\" but is \"{argType}\".", call.Arguments[i]);
                }
                else
                {
                    // Supertypes are acceptable for dynamic compliance, but it's unsafe.
                    MarkNodeUnsafe(call);
                    _parser.PushWarning(call.Arguments[i], GDScriptWarning.Code.UnsafeCallArgument, argNumber, "function", call.FunctionName, parType.ToString(), argType.ToStringStrict());
                }
            }
            else if (parType.TypeKind == DataType.Kind.Builtin && parType.BuiltinType == VariantType.Int && argType.TypeKind == DataType.Kind.Builtin && argType.BuiltinType == VariantType.Float)
            {
                _parser.PushWarning(call.Arguments[i], GDScriptWarning.Code.NarrowingConversion, call.FunctionName);
            }
        }
    }

    // ---- Warnings ----

    private void IsShadowing(IdentifierNode identifier, string context, bool inLocalScope)
    {
        var name = identifier.Name;

        if (name is "preload" or "assert" || _env.GDScriptFunctionExists(name) || _env.HasUtilityFunction(name))
        {
            _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedGlobalIdentifier, context, name, "built-in function");
            return;
        }
        else if (ClassExists(name))
        {
            _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedGlobalIdentifier, context, name, "native class");
            return;
        }
        else if (_env.IsGlobalClass(name))
        {
            var classPath = GodotString.GetFile(_env.GetGlobalClassPath(name));
            _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedGlobalIdentifier, context, name, $"global class defined in \"{classPath}\"");
            return;
        }
        else if (GDScriptParser.GetBuiltinType(name) < VariantType.VariantMax)
        {
            _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedGlobalIdentifier, context, name, "built-in type");
            return;
        }

        var currentClassType = _parser.CurrentClass!.GetDatatype();
        if (inLocalScope)
        {
            var baseClass = currentClassType.ClassType;

            if (baseClass != null)
            {
                if (baseClass.HasMember(name))
                {
                    var member = baseClass.GetMember(name);
                    _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariable, context, identifier.Name, member.GetTypeName(), member.GetLine().ToString(CultureInfo.InvariantCulture));
                    return;
                }
                baseClass = baseClass.BaseType.ClassType;
            }

            while (baseClass != null)
            {
                if (baseClass.HasMember(name))
                {
                    var baseClassName = baseClass.GetGlobalName();
                    if (baseClassName.Length == 0)
                    {
                        baseClassName = baseClass.Fqcn;
                    }

                    var member = baseClass.GetMember(name);
                    _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, member.GetTypeName(), member.GetLine().ToString(CultureInfo.InvariantCulture), baseClassName);
                    return;
                }
                baseClass = baseClass.BaseType.ClassType;
            }
        }

        var nativeBaseClass = currentClassType.NativeType;
        while (nativeBaseClass.Length > 0)
        {
            if (!ClassExists(nativeBaseClass))
            {
                _parser.InternalErrors.Add("Non-existent native base class.");
                return;
            }

            if (_env.ClassHasMethod(nativeBaseClass, name, true))
            {
                _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, "method", nativeBaseClass);
                return;
            }
            else if (_env.HasSignal(nativeBaseClass, name, true))
            {
                _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, "signal", nativeBaseClass);
                return;
            }
            else if (_env.HasProperty(nativeBaseClass, name, true))
            {
                _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, "property", nativeBaseClass);
                return;
            }
            else if (_env.HasIntegerConstant(nativeBaseClass, name, true))
            {
                _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, "constant", nativeBaseClass);
                return;
            }
            else if (_env.HasEnum(nativeBaseClass, name, true))
            {
                _parser.PushWarning(identifier, GDScriptWarning.Code.ShadowedVariableBaseClass, context, identifier.Name, "enum", nativeBaseClass);
                return;
            }
            nativeBaseClass = _env.GetParentClass(nativeBaseClass);
        }
    }

    private void WarnConfusableTemporaryModification(ExpressionNode expression)
    {
        ExpressionNode? current;
        if (expression is AssignmentNode assignment)
        {
            current = assignment.Assignee;
        }
        else if (expression is SubscriptNode)
        {
            current = expression;
        }
        else
        {
            _parser.InternalErrors.Add("GDScript bug: Invalid expression type.");
            return;
        }

        while (current is SubscriptNode subscript)
        {
            var @base = subscript.Base;
            if (@base != null && @base.Datatype.IsTypedContainerType() && !@base.Datatype.IsMetaType)
            {
                IdentifierNode? baseId = null;
                var scopeType = new DataType();
                if (@base.Type == NodeType.Identifier)
                {
                    baseId = (IdentifierNode)@base;
                    scopeType = TypeFromMetatype(_parser.CurrentClass!.Datatype);
                }
                else if (@base is SubscriptNode { IsAttribute: true } baseSubscript)
                {
                    baseId = baseSubscript.Attribute;
                    if (baseSubscript.Base != null)
                    {
                        scopeType = baseSubscript.Base.Datatype;
                    }
                }

                if (baseId != null && baseId.Source == IdentifierNode.IdentifierSource.InheritedVariable)
                {
                    var scopeNativeType = scopeType.NativeType;
                    if (ClassExists(scopeNativeType) && _env.HasProperty(scopeNativeType, baseId.Name))
                    {
                        if (expression.Type == NodeType.Assignment)
                        {
                            _parser.PushWarning(expression, GDScriptWarning.Code.ConfusableTemporaryModification, scopeNativeType, baseId.Name);
                        }
                        else if (expression.Type == NodeType.Subscript)
                        {
                            var member = subscript.IsAttribute && subscript.Attribute != null ? subscript.Attribute.Name : "";

                            var builtinType = @base.Datatype.BuiltinType;
                            if (member.Length > 0 && _env.GetBuiltinMethodInfo(builtinType, member) is { } method && !method.Flags.HasFlag(MethodFlags.Const))
                            {
                                _parser.PushWarning(subscript, GDScriptWarning.Code.ConfusableTemporaryModification, scopeNativeType, baseId.Name, member);
                            }
                        }
                    }
                }
            }

            current = @base;
        }
    }

    // ---- Operators and type compatibility ----

    private DataType GetOperationType(VariantOperator operation, DataType a, out bool valid, Node? source)
    {
        // Unary version.
        var nilType = new DataType { BuiltinType = VariantType.Nil, Source = DataType.TypeSource.AnnotatedInferred };
        return GetOperationType(operation, a, nilType, out valid, source);
    }

    private static DataType GetOperationType(VariantOperator operation, DataType a, DataType b, out bool valid, Node? source)
    {
        _ = source;
        if (operation is VariantOperator.And or VariantOperator.Or)
        {
            // Those work for any type of argument and always return a boolean.
            // They don't use the Variant operator since they have short-circuit semantics.
            valid = true;
            return new DataType
            {
                Source = DataType.TypeSource.AnnotatedInferred,
                TypeKind = DataType.Kind.Builtin,
                BuiltinType = VariantType.Bool,
            };
        }

        var aType = a.BuiltinType;
        var bType = b.BuiltinType;

        if (a.TypeKind == DataType.Kind.Enum)
        {
            aType = a.IsMetaType ? VariantType.Dictionary : VariantType.Int;
        }
        if (b.TypeKind == DataType.Kind.Enum)
        {
            bType = b.IsMetaType ? VariantType.Dictionary : VariantType.Int;
        }

        var result = new DataType();
        var hardOperation = a.IsHardType() && b.IsHardType();

        if (operation == VariantOperator.Add && aType == VariantType.Array && bType == VariantType.Array)
        {
            if (a.HasContainerElementType(0) && b.HasContainerElementType(0) && a.GetContainerElementType(0).EqualsType(b.GetContainerElementType(0)))
            {
                valid = true;
                result = a.Copy();
                result.Source = hardOperation ? DataType.TypeSource.AnnotatedInferred : DataType.TypeSource.Inferred;
                return result;
            }
        }

        if (VariantOps.HasOperator(operation, aType, bType))
        {
            valid = true;
            result.Source = hardOperation ? DataType.TypeSource.AnnotatedInferred : DataType.TypeSource.Inferred;
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = VariantOps.GetOperatorReturnType(operation, aType, bType);
        }
        else
        {
            valid = !hardOperation;
            result.TypeKind = DataType.Kind.Variant;
        }

        return result;
    }

    private bool IsTypeCompatible(DataType target, DataType source, bool allowImplicitConversion = false, Node? sourceNode = null)
    {
        if (sourceNode != null)
        {
            if (target.TypeKind == DataType.Kind.Enum)
            {
                if (source.TypeKind == DataType.Kind.Builtin && source.BuiltinType == VariantType.Int)
                {
                    _parser.PushWarning(sourceNode, GDScriptWarning.Code.IntAsEnumWithoutCast);
                }
            }
        }
        return CheckTypeCompatibility(target, source, allowImplicitConversion);
    }

    // NOTE:`is_type_compatible()` considers typed arrays/dictionaries compatible with untyped ones (but the operation is unsafe).
    // However, in the case of constant expressions, this leads to incorrect results.
    private bool IsTypeCompatibleStrictCollections(DataType target, DataType source)
    {
        if (target.BuiltinType == VariantType.Array && source.BuiltinType == VariantType.Array)
        {
            if (target.HasContainerElementType(0) && !source.HasContainerElementType(0))
            {
                return false;
            }
        }
        else if (target.BuiltinType == VariantType.Dictionary && source.BuiltinType == VariantType.Dictionary)
        {
            if (target.HasContainerElementTypes() && !source.HasContainerElementTypes())
            {
                return false;
            }
        }
        return IsTypeCompatible(target, source);
    }

    // TODO: Add safe/unsafe return variable (for variant cases)
    private bool CheckTypeCompatibility(DataType target, DataType source, bool allowImplicitConversion)
    {
        // These return "true" so it doesn't affect users negatively.
        if (!target.IsSet())
        {
            _parser.InternalErrors.Add("Parser bug (please report): Trying to check compatibility of unset target type");
            return true;
        }
        if (!source.IsSet())
        {
            _parser.InternalErrors.Add("Parser bug (please report): Trying to check compatibility of unset value type");
            return true;
        }

        if (target.TypeKind == DataType.Kind.Variant)
        {
            // Variant can receive anything.
            return true;
        }

        if (source.TypeKind == DataType.Kind.Variant)
        {
            // TODO: This is acceptable but unsafe. Make sure unsafe line is set.
            return true;
        }

        if (target.TypeKind == DataType.Kind.Builtin)
        {
            var valid = source.TypeKind == DataType.Kind.Builtin && target.BuiltinType == source.BuiltinType;
            if (!valid && allowImplicitConversion)
            {
                valid = VariantOps.CanConvertStrict(source.BuiltinType, target.BuiltinType);
            }
            if (!valid && target.BuiltinType == VariantType.Int && source.TypeKind == DataType.Kind.Enum && !source.IsMetaType)
            {
                // Enum value is also integer.
                valid = true;
            }
            if (valid && target.BuiltinType == VariantType.Array && source.BuiltinType == VariantType.Array)
            {
                // Check the element type.
                if (target.HasContainerElementType(0) && source.HasContainerElementType(0))
                {
                    valid = target.GetContainerElementType(0).EqualsType(source.GetContainerElementType(0));
                }
            }
            if (valid && target.BuiltinType == VariantType.Dictionary && source.BuiltinType == VariantType.Dictionary)
            {
                // Check the element types.
                if (target.HasContainerElementType(0) && source.HasContainerElementType(0))
                {
                    valid = target.GetContainerElementType(0).EqualsType(source.GetContainerElementType(0));
                }
                if (valid && target.HasContainerElementType(1) && source.HasContainerElementType(1))
                {
                    valid = target.GetContainerElementType(1).EqualsType(source.GetContainerElementType(1));
                }
            }
            return valid;
        }

        if (target.TypeKind == DataType.Kind.Enum)
        {
            if (source.TypeKind == DataType.Kind.Builtin && source.BuiltinType == VariantType.Int)
            {
                return true;
            }
            if (source.TypeKind == DataType.Kind.Enum)
            {
                if (source.NativeType == target.NativeType)
                {
                    return true;
                }
            }
            return false;
        }

        // From here on the target type is an object, so we have to test polymorphism.

        if (source.TypeKind == DataType.Kind.Builtin && source.BuiltinType == VariantType.Nil)
        {
            // null is acceptable in object.
            return true;
        }

        var srcNative = "";
        IScriptType? srcScript = null;
        ClassNode? srcClass = null;

        switch (source.TypeKind)
        {
            case DataType.Kind.Native:
                if (target.TypeKind != DataType.Kind.Native)
                {
                    // Non-native class cannot be supertype of native.
                    return false;
                }
                srcNative = source.IsMetaType ? "GDScriptNativeClass" : source.NativeType;
                break;
            case DataType.Kind.Script:
                if (target.TypeKind == DataType.Kind.Class)
                {
                    // A script type cannot be a subtype of a GDScript class.
                    return false;
                }
                if (source.ScriptType == null)
                {
                    return false;
                }
                if (source.IsMetaType)
                {
                    srcNative = source.ScriptType.ClassName;
                }
                else
                {
                    srcScript = source.ScriptType;
                    srcNative = srcScript.InstanceBaseType;
                }
                break;
            case DataType.Kind.Class:
                if (source.IsMetaType)
                {
                    srcNative = "GDScript";
                }
                else
                {
                    srcClass = source.ClassType;
                    var @base = srcClass;
                    while (@base != null && @base.BaseType.TypeKind == DataType.Kind.Class && @base.BaseType.ClassType != null)
                    {
                        @base = @base.BaseType.ClassType;
                    }
                    srcNative = @base?.BaseType.NativeType ?? "";
                    srcScript = @base?.BaseType.ScriptType;
                }
                break;
        }

        switch (target.TypeKind)
        {
            case DataType.Kind.Native:
                if (target.IsMetaType)
                {
                    return _env.IsParentClass(srcNative, "GDScriptNativeClass");
                }
                return _env.IsParentClass(srcNative, target.NativeType);
            case DataType.Kind.Script:
                if (target.IsMetaType)
                {
                    return _env.IsParentClass(srcNative, target.ScriptType?.ClassName ?? "");
                }
                var seen = new HashSet<IScriptType>(ReferenceEqualityComparer.Instance);
                while (srcScript != null && seen.Add(srcScript))
                {
                    if (ReferenceEquals(srcScript, target.ScriptType) || (srcScript.Path.Length > 0 && srcScript.Path == target.ScriptType?.Path))
                    {
                        return true;
                    }
                    srcScript = srcScript.BaseScript;
                }
                return false;
            case DataType.Kind.Class:
                if (target.IsMetaType)
                {
                    return _env.IsParentClass(srcNative, "GDScript");
                }
                while (srcClass != null)
                {
                    if (srcClass == target.ClassType || srcClass.Fqcn == target.ClassType?.Fqcn)
                    {
                        return true;
                    }
                    srcClass = srcClass.BaseType.ClassType;
                }
                return false;
        }

        return false;
    }
}
