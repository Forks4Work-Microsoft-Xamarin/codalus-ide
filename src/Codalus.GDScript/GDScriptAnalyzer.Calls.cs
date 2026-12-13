// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (reduce_call, reduce_cast, reduce_dictionary,
// reduce_get_node), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine
// contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

using System.Text;

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    private void ReduceCall(CallNode call, bool isAwait = false, bool isRoot = false)
    {
        var allIsConstant = true;
        var arrays = new Dictionary<int, ArrayNode>(); // For array literal to potentially type when passing.
        var dictionaries = new Dictionary<int, DictionaryNode>(); // Same, but for dictionaries.
        for (var i = 0; i < call.Arguments.Count; i++)
        {
            ReduceExpression(call.Arguments[i]);
            if (call.Arguments[i] is ArrayNode array)
            {
                arrays[i] = array;
            }
            else if (call.Arguments[i] is DictionaryNode dictionary)
            {
                dictionaries[i] = dictionary;
            }
            allIsConstant = allIsConstant && call.Arguments[i].IsConstant;
        }

        var calleeType = call.GetCalleeType();
        var callType = new DataType();

        if (!call.IsSuper && calleeType == NodeType.Identifier)
        {
            // Call to name directly.
            var functionName = call.FunctionName;

            if (functionName == "Object")
            {
                PushError("Invalid constructor \"Object()\", use \"Object.new()\" instead.", call);
                call.SetDatatype(callType);
                return;
            }

            var builtinType = GDScriptParser.GetBuiltinType(functionName);
            if (builtinType < VariantType.VariantMax)
            {
                ReduceBuiltinConstructorCall(call, builtinType, allIsConstant);
                return;
            }
            else if (_env.GDScriptFunctionExists(functionName))
            {
                var functionInfo = _env.GetGDScriptFunctionInfo(functionName) ?? new MethodInfo { Name = functionName };
                ReduceUtilityCall(call, functionName, functionInfo, isAwait, isRoot,
                    allIsConstant && GodotApiEnvironment.IsGDScriptFunctionConstant(functionName), _env.CallGDScriptFunction);
                return;
            }
            else if (_env.HasUtilityFunction(functionName))
            {
                var functionInfo = InfoFromUtilityFunc(functionName);
                ReduceUtilityCall(call, functionName, functionInfo, isAwait, isRoot,
                    allIsConstant && GodotApiEnvironment.GetUtilityFunctionType(functionName) == UtilityFunctionType.Math, _env.CallUtilityFunction);
                return;
            }
        }

        var baseType = new DataType();
        callType.TypeKind = DataType.Kind.Variant;
        var isSelf = false;

        if (call.IsSuper)
        {
            baseType = _parser.CurrentClass!.BaseType.Copy();
            baseType.IsMetaType = false;
            isSelf = true;

            if (call.Callee == null && _currentLambda != null)
            {
                PushError("Cannot use `super()` inside a lambda.", call);
            }
        }
        else if (calleeType == NodeType.Identifier)
        {
            baseType = _parser.CurrentClass!.GetDatatype();
            baseType.IsMetaType = false;
            isSelf = true;
        }
        else if (calleeType == NodeType.Subscript)
        {
            var subscript = (SubscriptNode)call.Callee!;
            if (subscript.Base == null || !subscript.IsAttribute || subscript.Attribute == null)
            {
                // Invalid call. Error already sent in parser.
                call.SetDatatype(callType);
                MarkNodeUnsafe(call);
                return;
            }

            var baseId = subscript.Base as IdentifierNode;
            if (baseId != null && GDScriptParser.GetBuiltinType(baseId.Name) < VariantType.VariantMax)
            {
                baseType = MakeBuiltinMetaType(GDScriptParser.GetBuiltinType(baseId.Name));
            }
            else
            {
                ReduceExpression(subscript.Base);
                baseType = subscript.Base.GetDatatype();
                isSelf = subscript.Base.Type == NodeType.Self;
            }

            WarnConfusableTemporaryModification(subscript);
        }
        else
        {
            // Invalid call. Error already sent in parser.
            // TODO: Could check if Callable here too.
            call.SetDatatype(callType);
            MarkNodeUnsafe(call);
            return;
        }

        var parTypes = new List<DataType>();

        var isConstructor = (baseType.IsMetaType || call.Callee?.Type == NodeType.Identifier) && call.FunctionName == "new";

        if (isConstructor)
        {
            if (_env.HasSingleton(baseType.NativeType))
            {
                PushError($"Cannot construct native class \"{baseType.NativeType}\" because it is an engine singleton.", call);
                call.SetDatatype(callType);
                return;
            }
            if ((baseType.TypeKind == DataType.Kind.Class && baseType.ClassType is { IsAbstract: true })
                || (baseType.TypeKind == DataType.Kind.Script && baseType.ScriptType is { IsAbstract: true }))
            {
                PushError($"Cannot construct abstract class \"{baseType}\".", call);
            }
        }

        if (GetFunctionSignature(call, isConstructor, baseType, call.FunctionName, out var returnType, parTypes, out var defaultArgCount, out var methodFlags, out _))
        {
            call.IsStatic = methodFlags.HasFlag(MethodFlags.Static);
            // If the method is implemented in the class hierarchy, the virtual/abstract flag will not be set for that `MethodInfo` and the search stops there.
            // Virtual/abstract check only possible for super calls because class hierarchy is known. Objects may have scripts attached we don't know of at compile-time.
            if (call.IsSuper)
            {
                if (methodFlags.HasFlag(MethodFlags.Virtual))
                {
                    PushError($"Cannot call the parent class' virtual function \"{call.FunctionName}()\" because it hasn't been defined.", call);
                }
                else if (methodFlags.HasFlag(MethodFlags.VirtualRequired))
                {
                    PushError($"Cannot call the parent class' abstract function \"{call.FunctionName}()\" because it hasn't been defined.", call);
                }
            }

            // If the function requires typed arrays we must make literals be typed.
            foreach (var (index, array) in arrays)
            {
                if (index < parTypes.Count && parTypes[index].IsHardType() && parTypes[index].HasContainerElementType(0))
                {
                    UpdateArrayLiteralElementType(array, parTypes[index].GetContainerElementType(0));
                }
            }
            foreach (var (index, dictionary) in dictionaries)
            {
                if (index < parTypes.Count && parTypes[index].IsHardType() && parTypes[index].HasContainerElementTypes())
                {
                    var key = parTypes[index].GetContainerElementTypeOrVariant(0);
                    var value = parTypes[index].GetContainerElementTypeOrVariant(1);
                    UpdateDictionaryLiteralElementType(dictionary, key, value);
                }
            }
            ValidateCallArg(parTypes, defaultArgCount, methodFlags.HasFlag(MethodFlags.Vararg), call);

            if (baseType.TypeKind == DataType.Kind.Enum && baseType.IsMetaType)
            {
                // Enum type is treated as a dictionary value for function calls.
                baseType.IsMetaType = false;
            }

            if (isSelf && _staticContext && !call.IsStatic)
            {
                // Get the parent function above any lambda.
                var parentFunction = _parser.CurrentFunction;
                while (parentFunction?.SourceLambda != null)
                {
                    parentFunction = parentFunction.SourceLambda.ParentFunction;
                }

                if (parentFunction != null)
                {
                    PushError($"Cannot call non-static function \"{call.FunctionName}()\" from the static function \"{parentFunction.Identifier?.Name}()\".", call);
                }
                else
                {
                    PushError($"Cannot call non-static function \"{call.FunctionName}()\" from a static variable initializer.", call);
                }
            }
            else if (!isSelf && baseType.IsMetaType && !call.IsStatic)
            {
                baseType.IsMetaType = false; // For `to_string()`.
                PushError($"Cannot call non-static function \"{call.FunctionName}()\" on the class \"{baseType}\" directly. Make an instance instead.", call);
            }
            else if (isSelf && !call.IsStatic)
            {
                MarkLambdaUseSelf();
            }

            if (!isRoot && !isAwait && returnType.IsHardType() && returnType.TypeKind == DataType.Kind.Builtin && returnType.BuiltinType == VariantType.Nil)
            {
                PushError($"Cannot get return value of call to \"{call.FunctionName}()\" because it returns \"void\".", call);
            }

            // FIXME: No warning for built-in constructors and utilities due to early return.
            if (isRoot && returnType.TypeKind != DataType.Kind.Unresolved && returnType.BuiltinType != VariantType.Nil
                && !(call.IsSuper && call.FunctionName == "_init"))
            {
                _parser.PushWarning(call, GDScriptWarning.Code.ReturnValueDiscarded, call.FunctionName);
            }

            if (methodFlags.HasFlag(MethodFlags.Static) && !isConstructor && !baseType.IsMetaType && !isSelf)
            {
                _parser.PushWarning(call, GDScriptWarning.Code.StaticCalledOnInstance, call.FunctionName, baseType.ToString());
            }

            // Consider `emit_signal()`, `connect()`, and `disconnect()` as implicit uses of the signal.
            if (isSelf && call.FunctionName is "emit_signal" or "connect" or "disconnect" && call.Arguments.Count > 0)
            {
                CountSignalUse(call.Arguments[0]);
            }

            callType = returnType;
        }
        else
        {
            var found = false;

            // Enums do not have functions other than the built-in dictionary ones.
            if (baseType.TypeKind == DataType.Kind.Enum && baseType.IsMetaType)
            {
                if (baseType.BuiltinType == VariantType.Dictionary)
                {
                    PushError($"Enums only have Dictionary built-in methods. Function \"{call.FunctionName}()\" does not exist for enum \"{baseType.EnumType}\".", call.Callee);
                }
                else
                {
                    PushError($"The native enum \"{baseType.EnumType}\" does not behave like Dictionary and does not have methods of its own.", call.Callee);
                }
            }
            else if (!call.IsSuper && calleeType != NodeType.None)
            {
                // Check if the name exists as something else.
                var calleeId = calleeType == NodeType.Identifier ? (IdentifierNode)call.Callee! : ((SubscriptNode)call.Callee!).Attribute; // Can only be attribute.
                if (calleeId != null)
                {
                    ReduceIdentifierFromBase(calleeId, baseType);
                    var calleeDatatype = calleeId.GetDatatype();
                    if (calleeDatatype.IsSet() && !calleeDatatype.IsVariant())
                    {
                        found = true;
                        if (calleeDatatype.BuiltinType == VariantType.Callable)
                        {
                            PushError($"Name \"{call.FunctionName}\" is a Callable. You can call it with \"{call.FunctionName}.call()\" instead.", call.Callee);
                        }
                        else
                        {
                            PushError($"Name \"{call.FunctionName}\" called as a function but is a \"{calleeDatatype}\".", call.Callee);
                        }
                    }
                    else if (!isSelf && !(baseType.IsHardType() && baseType.TypeKind == DataType.Kind.Builtin))
                    {
                        _parser.PushWarning(call, GDScriptWarning.Code.UnsafeMethodAccess, call.FunctionName, baseType.ToString());
                        MarkNodeUnsafe(call);
                    }
                }
            }
            if (!found && (isSelf || (baseType.IsHardType() && baseType.TypeKind == DataType.Kind.Builtin)))
            {
                var baseName = isSelf && !call.IsSuper ? "self" : baseType.ToString();
                PushError($"Function \"{call.FunctionName}()\" not found in base {baseName}.", call.IsSuper ? call : call.Callee);
            }
            else if (!found && !call.IsSuper && baseType.IsHardType() && baseType.IsMetaType)
            {
                PushError($"Static function \"{call.FunctionName}()\" not found in base \"{baseType}\".", call);
            }
        }

        if (callType.IsCoroutine && !isAwait)
        {
            if (isRoot)
            {
                _parser.PushWarning(call, GDScriptWarning.Code.MissingAwait);
            }
            else
            {
                PushError($"Function \"{call.FunctionName}()\" is a coroutine, so it must be called with \"await\".", call);
            }
        }

        // Emit an error if trying to call `self.free()`. While users can easily bypass this error, the risk is high enough to make this a hard error if we can detect it.
        if (call.FunctionName == "free" && call.GetCalleeType() == NodeType.Subscript)
        {
            var subscript = (SubscriptNode)call.Callee!;
            if (subscript.Base != null && subscript.Base.Type == NodeType.Self)
            {
                PushError("Calling \"self.free()\" can lead to bugs and crashes. Consider using \"queue_free()\" instead.", call);
            }
        }

        call.SetDatatype(callType);
    }

    // Godot's Color::html_is_valid().
    private static bool ColorHtmlIsValid(string color)
    {
        if (color.Length == 0)
        {
            return false;
        }

        var currentPos = color[0] == '#' ? 1 : 0;
        var numOfDigits = color.Length - currentPos;
        if (numOfDigits is not (3 or 4 or 6 or 8))
        {
            return false;
        }

        // Check if each hex digit is valid.
        for (var i = currentPos; i < color.Length; i++)
        {
            if (!char.IsAsciiHexDigit(color[i]))
            {
                return false;
            }
        }

        return true;
    }

    // Godot's Color::find_named_color() != -1: the named colors are Color's constants.
    private bool ColorHasNamedColor(string name)
    {
        // Normalize name.
        var normalized = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is not (' ' or '-' or '_' or '\'' or '.'))
            {
                normalized.Append(c);
            }
        }
        var upper = normalized.ToString().ToUpperInvariant();
        return _env.GetBuiltinConstants(VariantType.Color).Any(n => n.Replace("_", "", StringComparison.Ordinal) == upper);
    }

    // The part of reduce_call for a built-in type's constructor (`Vector2(1, 2)`).
    private void ReduceBuiltinConstructorCall(CallNode call, VariantType builtinType, bool allIsConstant)
    {
        var functionName = call.FunctionName;
        var callType = new DataType
        {
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = builtinType,
        };

        // Reference types are not suited for compile-time construction.
        // Because in this case they would be the same reference in all constructed values.
        if (allIsConstant && !VariantOps.IsTypeShared(builtinType))
        {
            // A workaround for GH-89357.
            if (builtinType == VariantType.Color && call.Arguments.Count > 0 && call.Arguments[0].ReducedValue.Type == VariantType.String && !VariantOps.IsOpaque(call.Arguments[0].ReducedValue))
            {
                var code = call.Arguments[0].ReducedValue.ToString();
                if (!ColorHtmlIsValid(code) && !ColorHasNamedColor(code))
                {
                    PushError($"Invalid color code \"{code}\".", call.Arguments[0]);
                    call.SetDatatype(callType);
                    return;
                }
            }

            // Construct here.
            var args = call.Arguments.Select(a => a.ReducedValue).ToList();
            var value = _env.ConstructChecked(builtinType, args, out var err);

            switch (err.Error)
            {
                case CallError.ErrorKind.InvalidArgument:
                    PushError($"Invalid argument for \"{Variant.GetTypeName(builtinType)}()\" constructor: argument {err.Argument + 1} should be \"{Variant.GetTypeName((VariantType)err.Expected)}\" but is \"{call.Arguments[err.Argument].GetDatatype()}\".", call.Arguments[err.Argument]);
                    break;
                case CallError.ErrorKind.InvalidMethod:
                    PushError($"No constructor of \"{Variant.GetTypeName(builtinType)}\" matches the signature \"{ConstructorSignature(builtinType, call)}\".", call.Callee);
                    break;
                case CallError.ErrorKind.TooManyArguments:
                    PushError($"Too many arguments for \"{Variant.GetTypeName(builtinType)}()\" constructor. Received {call.Arguments.Count} but expected {err.Expected}.", call);
                    break;
                case CallError.ErrorKind.TooFewArguments:
                    PushError($"Too few arguments for \"{Variant.GetTypeName(builtinType)}()\" constructor. Received {call.Arguments.Count} but expected {err.Expected}.", call);
                    break;
                case CallError.ErrorKind.InstanceIsNull:
                case CallError.ErrorKind.MethodNotConst:
                    break; // Can't happen in a builtin constructor.
                case CallError.ErrorKind.Ok:
                    call.IsConstant = true;
                    call.ReducedValue = value;
                    break;
            }
        }
        else
        {
            // If there's one argument, try to use copy constructor (those aren't explicitly defined).
            if (call.Arguments.Count == 1)
            {
                var argType = call.Arguments[0].GetDatatype();
                if (argType.IsHardType() && !argType.IsVariant())
                {
                    if (argType.TypeKind == DataType.Kind.Builtin && argType.BuiltinType == builtinType)
                    {
                        // Okay.
                        call.SetDatatype(callType);
                        return;
                    }
                }
                else
                {
                    MarkNodeUnsafe(call);
                    // Constructors support overloads.
                    var types = new List<string>();
                    for (var i = VariantType.Nil; i < VariantType.VariantMax; i++)
                    {
                        if (i != builtinType && VariantOps.CanConvertStrict(i, builtinType))
                        {
                            types.Add(Variant.GetTypeName(i));
                        }
                    }
                    var expectedTypes = new StringBuilder(functionName);
                    if (types.Count == 1)
                    {
                        expectedTypes.Append("\" or \"").Append(types[0]);
                    }
                    else if (types.Count >= 2)
                    {
                        for (var i = 0; i < types.Count - 1; i++)
                        {
                            expectedTypes.Append("\", \"").Append(types[i]);
                        }
                        expectedTypes.Append("\", or \"").Append(types[^1]);
                    }
                    _parser.PushWarning(call.Arguments[0], GDScriptWarning.Code.UnsafeCallArgument, "1", "constructor", functionName, expectedTypes.ToString(), "Variant");
                    call.SetDatatype(callType);
                    return;
                }
            }

            var match = false;

            foreach (var info in _env.GetConstructorList(builtinType))
            {
                if (call.Arguments.Count < info.Arguments.Count - info.DefaultArguments.Count)
                {
                    continue;
                }
                if (call.Arguments.Count > info.Arguments.Count)
                {
                    continue;
                }

                var typesMatch = true;

                for (var i = 0; i < call.Arguments.Count; ++i)
                {
                    var parType = TypeFromProperty(info.Arguments[i], true, call);
                    var argType = call.Arguments[i].GetDatatype();
                    if (!IsTypeCompatible(parType, argType, true))
                    {
                        typesMatch = false;
                        break;
                    }
                    else if (parType.BuiltinType == VariantType.Int && argType.BuiltinType == VariantType.Float && builtinType != VariantType.Int)
                    {
                        _parser.PushWarning(call, GDScriptWarning.Code.NarrowingConversion, functionName);
                    }
                }

                if (typesMatch)
                {
                    for (var i = 0; i < call.Arguments.Count; ++i)
                    {
                        var parType = TypeFromProperty(info.Arguments[i], true, call);
                        if (call.Arguments[i].IsConstant)
                        {
                            UpdateConstExpressionBuiltinType(call.Arguments[i], parType, "pass");
                        }
                        if (!(parType.IsVariant() && parType.IsHardType()))
                        {
                            var argType = call.Arguments[i].GetDatatype();
                            if (argType.IsVariant() || !argType.IsHardType())
                            {
                                MarkNodeUnsafe(call);
                                _parser.PushWarning(call.Arguments[i], GDScriptWarning.Code.UnsafeCallArgument, (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "constructor", functionName, parType.ToString(), argType.ToStringStrict());
                            }
                        }
                    }
                    match = true;
                    callType = TypeFromProperty(info.ReturnVal, false, call);
                    break;
                }
            }

            if (!match)
            {
                PushError($"No constructor of \"{Variant.GetTypeName(builtinType)}\" matches the signature \"{ConstructorSignature(builtinType, call)}\".", call);
            }
        }

        // Consider `Signal(self, "my_signal")` as an implicit use of the signal.
        if (builtinType == VariantType.Signal && call.Arguments.Count >= 2)
        {
            if (call.Arguments[0] is { Type: NodeType.Self })
            {
                CountSignalUse(call.Arguments[1]);
            }
        }

        call.SetDatatype(callType);
    }

    private static string ConstructorSignature(VariantType builtinType, CallNode call)
    {
        var signature = new StringBuilder(Variant.GetTypeName(builtinType)).Append('(');
        for (var i = 0; i < call.Arguments.Count; i++)
        {
            if (i > 0)
            {
                signature.Append(", ");
            }
            signature.Append(call.Arguments[i].GetDatatype());
        }
        return signature.Append(')').ToString();
    }

    private void CountSignalUse(ExpressionNode? signalArg)
    {
        if (signalArg is { IsConstant: true } && VariantOps.IsStringLike(signalArg.ReducedValue.Type))
        {
            var signalName = signalArg.ReducedValue.ToString();
            if (_parser.CurrentClass!.HasMember(signalName))
            {
                var member = _parser.CurrentClass.GetMember(signalName);
                if (member.Type == ClassNode.Member.MemberType.Signal)
                {
                    member.Signal.Usages++;
                }
            }
        }
    }

    private delegate Variant UtilityCaller(string name, IReadOnlyList<Variant> args, out CallError error);

    // The part of reduce_call for GDScript's and the engine's utility functions (`len()`, `floor()`).
    private void ReduceUtilityCall(CallNode call, string functionName, MethodInfo functionInfo, bool isAwait, bool isRoot, bool callOnCompilation, UtilityCaller caller)
    {
        if (!isRoot && !isAwait && functionInfo.ReturnVal.Type == VariantType.Nil && !functionInfo.ReturnVal.Usage.HasFlag(PropertyUsageFlags.NilIsVariant))
        {
            PushError($"Cannot get return value of call to \"{functionName}()\" because it returns \"void\".", call);
        }

        if (callOnCompilation)
        {
            // Can call on compilation.
            var args = call.Arguments.Select(a => a.ReducedValue).ToList();
            var value = caller(functionName, args, out var err);

            switch (err.Error)
            {
                case CallError.ErrorKind.InvalidArgument:
                    if (value.Type == VariantType.String && value.ToString().Length > 0)
                    {
                        PushError($"Invalid argument for \"{functionName}()\" function: {value}", call.Arguments[err.Argument]);
                    }
                    else
                    {
                        // Do not use `type_from_property()` for expected type, since utility functions use their own checks.
                        PushError($"Invalid argument for \"{functionName}()\" function: argument {err.Argument + 1} should be \"{Variant.GetTypeName((VariantType)err.Expected)}\" but is \"{call.Arguments[err.Argument].GetDatatype()}\".", call.Arguments[err.Argument]);
                    }
                    break;
                case CallError.ErrorKind.InvalidMethod:
                    PushError($"Invalid call for function \"{functionName}\".", call);
                    break;
                case CallError.ErrorKind.TooManyArguments:
                    PushError($"Too many arguments for \"{functionName}()\" call. Expected at most {err.Expected} but received {call.Arguments.Count}.", call);
                    break;
                case CallError.ErrorKind.TooFewArguments:
                    PushError($"Too few arguments for \"{functionName}()\" call. Expected at least {err.Expected} but received {call.Arguments.Count}.", call);
                    break;
                case CallError.ErrorKind.MethodNotConst:
                case CallError.ErrorKind.InstanceIsNull:
                    break; // Can't happen in a builtin constructor.
                case CallError.ErrorKind.Ok:
                    call.IsConstant = true;
                    call.ReducedValue = value;
                    break;
            }
        }
        else
        {
            ValidateCallArg(functionInfo, call);
        }
        call.SetDatatype(TypeFromProperty(functionInfo.ReturnVal, false, call));
    }

    private void ReduceCast(CastNode cast)
    {
        ReduceExpression(cast.Operand);

        var castType = TypeFromMetatype(ResolveDatatype(cast.CastType));

        if (!castType.IsSet())
        {
            MarkNodeUnsafe(cast);
            return;
        }

        cast.SetDatatype(castType);
        if (cast.Operand == null)
        {
            return;
        }
        if (cast.Operand.IsConstant)
        {
            UpdateConstExpressionBuiltinType(cast.Operand, castType, "cast", true);
            if (castType.IsVariant() || cast.Operand.Datatype.EqualsType(castType))
            {
                cast.IsConstant = true;
                cast.ReducedValue = cast.Operand.ReducedValue;
            }
        }

        if (cast.Operand.Type == NodeType.Array && castType.HasContainerElementType(0))
        {
            UpdateArrayLiteralElementType((ArrayNode)cast.Operand, castType.GetContainerElementType(0));
        }

        if (cast.Operand.Type == NodeType.Dictionary && castType.HasContainerElementTypes())
        {
            UpdateDictionaryLiteralElementType((DictionaryNode)cast.Operand, castType.GetContainerElementTypeOrVariant(0), castType.GetContainerElementTypeOrVariant(1));
        }

        if (!castType.IsVariant())
        {
            var opType = cast.Operand.GetDatatype();
            if (opType.IsVariant() || !opType.IsHardType())
            {
                MarkNodeUnsafe(cast);
                _parser.PushWarning(cast, GDScriptWarning.Code.UnsafeCast, castType.ToString());
            }
            else
            {
                var valid = false;
                if (opType.BuiltinType == VariantType.Int && castType.TypeKind == DataType.Kind.Enum)
                {
                    MarkNodeUnsafe(cast);
                    valid = true;
                }
                else if (opType.TypeKind == DataType.Kind.Enum && castType.BuiltinType == VariantType.Int)
                {
                    valid = true;
                }
                else if (opType.TypeKind == DataType.Kind.Builtin && castType.TypeKind == DataType.Kind.Builtin)
                {
                    valid = VariantOps.CanConvert(opType.BuiltinType, castType.BuiltinType);
                }
                else if (opType.TypeKind != DataType.Kind.Builtin && castType.TypeKind != DataType.Kind.Builtin)
                {
                    valid = IsTypeCompatible(castType, opType) || IsTypeCompatible(opType, castType);
                }

                if (!valid)
                {
                    PushError($"Invalid cast. Cannot convert from \"{opType}\" to \"{castType}\".", cast.CastType);
                }
            }
        }
    }

    private void ReduceDictionary(DictionaryNode dictionary)
    {
        var elements = new List<(Variant Key, ExpressionNode Value)>();

        foreach (var element in dictionary.Elements)
        {
            if (dictionary.DictionaryStyle == DictionaryNode.Style.PythonDict)
            {
                ReduceExpression(element.Key);
            }
            ReduceExpression(element.Value);

            if (element.Key.IsConstant && !VariantOps.IsOpaque(element.Key.ReducedValue))
            {
                var existing = elements.FindIndex(e => VariantOps.KeysEqual(e.Key, element.Key.ReducedValue));
                if (existing >= 0)
                {
                    PushError($"Key \"{VariantOps.ToGodotString(element.Key.ReducedValue)}\" was already used in this dictionary (at line {elements[existing].Value.StartLine}).", element.Key);
                }
                else
                {
                    elements.Add((element.Key.ReducedValue, element.Value));
                }
            }
        }

        // It's dictionary in any case.
        dictionary.SetDatatype(new DataType
        {
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = VariantType.Dictionary,
            IsConstant = true,
        });
    }

    private void ReduceGetNode(GetNodeNode getNode)
    {
        var result = new DataType { TypeKind = DataType.Kind.Variant };
        var shorthand = getNode.UseDollar ? '$' : '%';

        if (!_env.IsParentClass(_parser.CurrentClass!.BaseType.NativeType, "Node"))
        {
            PushError($"Cannot use shorthand \"get_node()\" notation (\"{shorthand}\") on a class that isn't a node.", getNode);
            getNode.SetDatatype(result);
            return;
        }

        if (_staticContext)
        {
            PushError($"Cannot use shorthand \"get_node()\" notation (\"{shorthand}\") in a static function.", getNode);
            getNode.SetDatatype(result);
            return;
        }

        MarkLambdaUseSelf();

        result.Source = DataType.TypeSource.AnnotatedExplicit;
        result.TypeKind = DataType.Kind.Native;
        result.BuiltinType = VariantType.Object;
        result.NativeType = "Node";
        getNode.SetDatatype(result);
    }
}
