// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (resolve_node through resolve_return), tag
// 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    private void ResolveNode(Node? node, bool isRoot = true)
    {
        if (node == null)
        {
            _parser.InternalErrors.Add("Trying to resolve type of a null node.");
            return;
        }

        switch (node.Type)
        {
            case NodeType.None:
                break; // Unreachable.
            case NodeType.Class:
                // NOTE: Currently this route is never executed, `resolve_class_*()` is called directly.
                if (ResolveClassInheritance((ClassNode)node, true) == GodotError.Ok)
                {
                    ResolveClassInterface((ClassNode)node, true);
                    ResolveClassBody((ClassNode)node, true);
                }
                break;
            case NodeType.Constant:
                ResolveConstant((ConstantNode)node, true);
                break;
            case NodeType.For:
                ResolveFor((ForNode)node);
                break;
            case NodeType.If:
                ResolveIf((IfNode)node);
                break;
            case NodeType.Suite:
                ResolveSuite((SuiteNode)node);
                break;
            case NodeType.Variable:
                ResolveVariable((VariableNode)node, true);
                break;
            case NodeType.While:
                ResolveWhile((WhileNode)node);
                break;
            case NodeType.Annotation:
                ResolveAnnotation((AnnotationNode)node);
                break;
            case NodeType.Assert:
                ResolveAssert((AssertNode)node);
                break;
            case NodeType.Match:
                ResolveMatch((MatchNode)node);
                break;
            case NodeType.MatchBranch:
                ResolveMatchBranch((MatchBranchNode)node, null);
                break;
            case NodeType.Parameter:
                ResolveParameter((ParameterNode)node);
                break;
            case NodeType.Pattern:
                ResolveMatchPattern((PatternNode)node, null);
                break;
            case NodeType.Return:
                ResolveReturn((ReturnNode)node);
                break;
            case NodeType.Type:
                ResolveDatatype((TypeNode)node);
                break;
            // Resolving expression is the same as reducing them.
            case NodeType.Array:
            case NodeType.Assignment:
            case NodeType.Await:
            case NodeType.BinaryOperator:
            case NodeType.Call:
            case NodeType.Cast:
            case NodeType.Dictionary:
            case NodeType.GetNode:
            case NodeType.Identifier:
            case NodeType.Lambda:
            case NodeType.Literal:
            case NodeType.Preload:
            case NodeType.Self:
            case NodeType.Subscript:
            case NodeType.TernaryOperator:
            case NodeType.TypeTest:
            case NodeType.UnaryOperator:
                ReduceExpression((ExpressionNode)node, isRoot);
                break;
            case NodeType.Break:
            case NodeType.Breakpoint:
            case NodeType.Continue:
            case NodeType.Enum:
            case NodeType.Function:
            case NodeType.Pass:
            case NodeType.Signal:
                // Nothing to do.
                break;
        }
    }

    private void ResolveAnnotation(AnnotationNode annotation)
    {
        if (!GDScriptParser.ValidAnnotations.TryGetValue(annotation.Name, out var validAnnotation))
        {
            _parser.InternalErrors.Add($"Annotation \"{annotation.Name}\" not found to validate.");
            return;
        }

        if (annotation.IsResolved)
        {
            return;
        }
        annotation.IsResolved = true;

        var annotationInfo = validAnnotation.Info;

        for (int i = 0, j = 0; i < annotation.Arguments.Count; i++)
        {
            var argument = annotation.Arguments[i];
            if (annotationInfo.Arguments.Count == 0)
            {
                break;
            }
            var argumentInfo = annotationInfo.Arguments[j];

            if (j + 1 < annotationInfo.Arguments.Count)
            {
                ++j;
            }

            ReduceExpression(argument);

            var value = MakeExpressionReducedValue(argument, out var isArgumentValueReduced);
            if (!isArgumentValueReduced)
            {
                PushError($"Argument {i + 1} of annotation \"{annotation.Name}\" isn't a constant expression.", argument);
                return;
            }

            if (value.Type != argumentInfo.Type)
            {
                if (argumentInfo.Type == VariantType.Int && value.Type == VariantType.Float)
                {
                    _parser.PushWarning(argument, GDScriptWarning.Code.NarrowingConversion);
                }

                if (!VariantOps.CanConvertStrict(value.Type, argumentInfo.Type))
                {
                    PushError($"Invalid argument for annotation \"{annotation.Name}\": argument {i + 1} should be \"{Variant.GetTypeName(argumentInfo.Type)}\" but is \"{argument.GetDatatype()}\".", argument);
                    return;
                }

                if (!_env.Construct(argumentInfo.Type, [value], out var convertedTo))
                {
                    PushError($"Cannot convert argument {i + 1} of annotation \"{annotation.Name}\" from \"{Variant.GetTypeName(value.Type)}\" to \"{Variant.GetTypeName(argumentInfo.Type)}\".", argument);
                    return;
                }

                value = convertedTo;
            }

            annotation.ResolvedArguments.Add(value);
        }
    }

    private void ResolveFunctionSignature(FunctionNode function, Node? source = null, bool isLambda = false)
    {
        source ??= function;

        var functionName = function.Identifier?.Name ?? "";

        if (function.GetDatatype().IsResolving())
        {
            PushError($"Could not resolve function \"{functionName}\": Cyclic reference.", source);
            return;
        }

        if (function.ResolvedSignature)
        {
            return;
        }
        function.ResolvedSignature = true;

        var previousFunction = _parser.CurrentFunction;
        _parser.CurrentFunction = function;
        var previousStaticContext = _staticContext;
        if (isLambda)
        {
            // For lambdas this is determined from the context, the `static` keyword is not allowed.
            function.IsStatic = _staticContext;
        }
        else
        {
            // For normal functions, this is determined in the parser by the `static` keyword.
            _staticContext = function.IsStatic;
        }

        var methodInfo = new MethodInfo { Name = functionName };
        if (function.IsStatic)
        {
            methodInfo.Flags |= MethodFlags.Static;
        }

        var prevDatatype = function.GetDatatype();

        function.SetDatatype(new DataType { TypeKind = DataType.Kind.Resolving });

        var defaultValueCount = 0;

        foreach (var parameter in function.Parameters)
        {
            ResolveParameter(parameter);
            methodInfo.Arguments.Add(parameter.GetDatatype().ToPropertyInfo(parameter.Identifier!.Name));
            IsShadowing(parameter.Identifier, "function parameter", true);

            if (parameter.Initializer != null)
            {
                defaultValueCount++;

                if (parameter.Initializer.IsConstant)
                {
                    function.DefaultArgValues.Add(parameter.Initializer.ReducedValue);
                }
                else
                {
                    function.DefaultArgValues.Add(Variant.Nil); // Prevent shift.
                }
            }
        }

        if (function.IsVararg())
        {
            var rest = function.RestParameter!;
            ResolveParameter(rest);
            if (rest.DatatypeSpecifier != null)
            {
                var specifiedType = rest.GetDatatype();
                if (specifiedType.TypeKind != DataType.Kind.Builtin || specifiedType.BuiltinType != VariantType.Array)
                {
                    PushError($"The rest parameter type must be \"Array\", but \"{specifiedType}\" is specified.", rest.DatatypeSpecifier);
                }
                else if (specifiedType.HasContainerElementType(0) && !specifiedType.GetContainerElementType(0).IsVariant())
                {
                    PushError("Typed arrays are currently not supported for the rest parameter.", rest.DatatypeSpecifier);
                }
            }
            else
            {
                rest.SetDatatype(new DataType
                {
                    Source = DataType.TypeSource.Inferred,
                    TypeKind = DataType.Kind.Builtin,
                    BuiltinType = VariantType.Array,
                });
            }
            IsShadowing(rest.Identifier!, "function parameter", true);
        }

        if (!isLambda && functionName == "_init")
        {
            // Constructor.
            var returnType = _parser.CurrentClass!.GetDatatype();
            returnType.IsMetaType = false;
            function.SetDatatype(returnType);
            if (function.ReturnType != null)
            {
                var declaredReturn = ResolveDatatype(function.ReturnType);
                if (declaredReturn.TypeKind != DataType.Kind.Builtin || declaredReturn.BuiltinType != VariantType.Nil)
                {
                    PushError("Constructor cannot have an explicit return type.", function.ReturnType);
                }
            }
        }
        else if (!isLambda && functionName == "_static_init")
        {
            // Static constructor.
            function.SetDatatype(new DataType
            {
                TypeKind = DataType.Kind.Builtin,
                BuiltinType = VariantType.Nil,
                Source = DataType.TypeSource.AnnotatedInferred,
            });
            if (function.ReturnType != null)
            {
                var declaredReturn = ResolveDatatype(function.ReturnType);
                if (declaredReturn.TypeKind != DataType.Kind.Builtin || declaredReturn.BuiltinType != VariantType.Nil)
                {
                    PushError("Static constructor cannot have an explicit return type.", function.ReturnType);
                }
            }
        }
        else
        {
            if (function.ReturnType != null)
            {
                function.SetDatatype(TypeFromMetatype(ResolveDatatype(function.ReturnType)));
            }
            else
            {
                // In case the function is not typed, we can safely assume it's a Variant, so it's okay to mark as "inferred" here.
                // It's not "undetected" to not mix up with unknown functions.
                function.SetDatatype(new DataType { Source = DataType.TypeSource.Inferred, TypeKind = DataType.Kind.Variant });
            }

            // Check if the function signature matches the parent. If not it's an error since it breaks polymorphism.
            // Not for the constructor which can vary in signature.
            var baseType = _parser.CurrentClass!.BaseType.Copy();
            baseType.IsMetaType = false;
            var parametersTypes = new List<DataType>();
            if (!isLambda && GetFunctionSignature(function, false, baseType, functionName, out var parentReturnType, parametersTypes, out var defaultParCount, out var methodFlags, out var nativeBase))
            {
                var valid = function.IsStatic == methodFlags.HasFlag(MethodFlags.Static);

                if (function.ReturnType == null)
                {
                    // GH-118877. We decided to make an exception to maintain compatibility, since the problem can only be detected at runtime.
                    if (functionName == "_get_property_list" && methodFlags.HasFlag(MethodFlags.Virtual))
                    {
                        function.SetDatatype(new DataType
                        {
                            Source = DataType.TypeSource.AnnotatedInferred,
                            TypeKind = DataType.Kind.Builtin,
                            BuiltinType = VariantType.Array,
                        });
                    }
                    else
                    {
                        function.SetDatatype(parentReturnType);
                    }
                }
                else
                {
                    // Check return type covariance.
                    var returnType = function.GetDatatype();
                    if (returnType.IsVariant())
                    {
                        // `is_type_compatible()` returns `true` if one of the types is `Variant`.
                        // Don't allow an explicitly specified `Variant` if the parent return type is narrower.
                        valid = valid && parentReturnType.IsVariant();
                    }
                    else if (returnType.TypeKind == DataType.Kind.Builtin && returnType.BuiltinType == VariantType.Nil)
                    {
                        // `is_type_compatible()` returns `true` if target is an `Object` and source is `null`.
                        // Don't allow `void` if the parent return type is a hard non-`void` type.
                        if (parentReturnType.IsHardType() && !(parentReturnType.TypeKind == DataType.Kind.Builtin && parentReturnType.BuiltinType == VariantType.Nil))
                        {
                            valid = false;
                        }
                    }
                    else
                    {
                        valid = valid && IsTypeCompatible(parentReturnType, returnType);
                    }
                }

                var parentMinArgc = parametersTypes.Count - defaultParCount;
                var parentMaxArgc = methodFlags.HasFlag(MethodFlags.Vararg) ? int.MaxValue : parametersTypes.Count;
                var currentMinArgc = function.Parameters.Count - defaultValueCount;
                var currentMaxArgc = function.IsVararg() ? int.MaxValue : function.Parameters.Count;

                // `[current_min_argc..current_max_argc]` must include `[parent_min_argc..parent_max_argc]`.
                valid = valid && currentMinArgc <= parentMinArgc && parentMaxArgc <= currentMaxArgc;

                if (valid)
                {
                    var i = 0;
                    foreach (var parentParType in parametersTypes)
                    {
                        if (i >= function.Parameters.Count)
                        {
                            break;
                        }
                        var currentParType = function.Parameters[i].Datatype;
                        i++;
                        // Check parameter type contravariance.
                        if (parentParType.IsVariant() && parentParType.IsHardType())
                        {
                            // `is_type_compatible()` returns `true` if one of the types is `Variant`.
                            // Don't allow narrowing a hard `Variant`.
                            valid = valid && currentParType.IsVariant();
                        }
                        else
                        {
                            valid = valid && IsTypeCompatible(currentParType, parentParType);
                        }
                    }
                }

                if (!valid)
                {
                    // Compute parent signature as a string to show in the error message.
                    var parentSignature = new System.Text.StringBuilder(functionName).Append('(');
                    var j = 0;
                    foreach (var parType in parametersTypes)
                    {
                        if (j > 0)
                        {
                            parentSignature.Append(", ");
                        }
                        var parameter = parType.ToString();
                        if (parameter == "null")
                        {
                            parameter = "Variant";
                        }
                        parentSignature.Append(parameter);
                        if (j >= parametersTypes.Count - defaultParCount)
                        {
                            parentSignature.Append(" = <default>");
                        }

                        j++;
                    }
                    if (methodFlags.HasFlag(MethodFlags.Vararg))
                    {
                        if (parametersTypes.Count > 0)
                        {
                            parentSignature.Append(", ");
                        }
                        parentSignature.Append("...");
                    }
                    parentSignature.Append(") -> ");

                    var returnTypeName = parentReturnType.ToStringStrict();
                    parentSignature.Append(returnTypeName == "null" ? "void" : returnTypeName);

                    PushError($"The function signature doesn't match the parent. Parent signature is \"{parentSignature}\".", function);
                }
                if (nativeBase.Length > 0)
                {
                    _parser.PushWarning(function, GDScriptWarning.Code.NativeMethodOverride, functionName, nativeBase);
                }
            }
        }

        var functionVisibleName = functionName;
        if (functionName.Length == 0)
        {
            functionVisibleName = isLambda ? "<anonymous lambda>" : "<unknown function>";
        }
        if (function.ReturnType == null)
        {
            _parser.PushWarning(
                new SourceRange(function.StartLine, function.StartColumn, function.HeaderEndLine, function.HeaderEndColumn, function.StartOffset, function.HeaderEndOffset),
                GDScriptWarning.Code.UntypedDeclaration,
                "Function",
                functionVisibleName);
        }

        methodInfo.DefaultArguments.AddRange(function.DefaultArgValues);
        methodInfo.ReturnVal = function.GetDatatype().ToPropertyInfo("");
        function.Info = methodInfo;

        if (function.GetDatatype().IsResolving())
        {
            function.SetDatatype(prevDatatype);
        }

        _parser.CurrentFunction = previousFunction;
        _staticContext = previousStaticContext;
    }

    private void ResolveFunctionBody(FunctionNode function, bool isLambda = false)
    {
        if (function.ResolvedBody)
        {
            return;
        }
        function.ResolvedBody = true;

        if (function.Body == null || function.Body.Statements.Count == 0)
        {
            // Non-abstract functions must have a body.
            if (function.SourceLambda != null)
            {
                PushError("A lambda function must have a \":\" followed by a body.", function);
            }
            else if (!function.IsAbstract)
            {
                PushError("A function must either have a \":\" followed by a body, or be marked as \"@abstract\".", function);
            }
            return;
        }
        else
        {
            // Abstract functions must not have a body.
            if (function.IsAbstract)
            {
                PushError("An abstract function cannot have a body.", function.Body);
                return;
            }
        }

        var previousFunction = _parser.CurrentFunction;
        _parser.CurrentFunction = function;

        var previousStaticContext = _staticContext;
        _staticContext = function.IsStatic;

        ResolveSuite(function.Body);

        var functionName = function.Identifier?.Name ?? "";
        var functionVisibleName = functionName;
        if (functionName.Length == 0)
        {
            functionVisibleName = isLambda ? "<anonymous lambda>" : "<unknown function>";
        }

        foreach (var parameter in function.Parameters)
        {
            if (parameter.Usages == 0 && !parameter.Identifier!.Name.StartsWith('_'))
            {
                _parser.PushWarning(parameter.Identifier, GDScriptWarning.Code.UnusedParameter, functionVisibleName, parameter.Identifier.Name);
            }
        }

        if (function.IsVararg() && function.RestParameter!.Usages == 0 && !function.RestParameter.Identifier!.Name.StartsWith('_'))
        {
            _parser.PushWarning(function.RestParameter.Identifier, GDScriptWarning.Code.UnusedParameter, functionVisibleName, function.RestParameter.Identifier.Name);
        }

        if (!function.GetDatatype().IsHardType() && function.Body.GetDatatype().IsSet())
        {
            // Use the suite inferred type if return isn't explicitly set.
            function.SetDatatype(function.Body.GetDatatype());
        }
        else if (function.GetDatatype().IsHardType() && (function.GetDatatype().TypeKind != DataType.Kind.Builtin || function.GetDatatype().BuiltinType != VariantType.Nil))
        {
            if (!function.Body.HasReturn && (isLambda || function.Identifier?.Name != "_init"))
            {
                PushError("Not all code paths return a value.", function.ReturnType != null ? function.ReturnType : function);
            }
        }

        _parser.CurrentFunction = previousFunction;
        _staticContext = previousStaticContext;
    }

    private void ResolveSuite(SuiteNode? suite, bool isRoot = true)
    {
        if (suite == null)
        {
            return;
        }
        for (var i = 0; i < suite.Statements.Count; i++)
        {
            var stmt = suite.Statements[i];
            // Apply annotations.
            foreach (var annotation in stmt.Annotations)
            {
                ResolveAnnotation(annotation);
                annotation.Apply(_parser, stmt, null); // TODO: Provide `p_class`.
            }

            ResolveNode(stmt, isRoot);
            ResolvePendingLambdaBodies();

            // Decide the suite type. TODO: This could probably be simplified by doing this in `resolve_return` and applying it directly to `current_function`.

            DataType statementType;
            switch (stmt.Type)
            {
                case NodeType.If when ((IfNode)stmt).TrueBlock is { } subSuite:
                    statementType = subSuite.GetDatatype();
                    break;
                case NodeType.For when ((ForNode)stmt).Loop is { } subSuite:
                    statementType = subSuite.GetDatatype();
                    break;
                case NodeType.While when ((WhileNode)stmt).Loop is { } subSuite:
                    statementType = subSuite.GetDatatype();
                    break;
                case NodeType.Return:
                    statementType = stmt.GetDatatype();
                    break;
                default:
                    continue;
            }

            // Use return or nested suite type as this suite type.
            if (suite.GetDatatype().IsSet() && !suite.Datatype.EqualsType(statementType))
            {
                // Mixed types.
                // TODO: This could use the common supertype instead.
                suite.Datatype.TypeKind = DataType.Kind.Variant;
                suite.Datatype.Source = DataType.TypeSource.Undetected;
            }
            else
            {
                suite.SetDatatype(statementType);
                suite.Datatype.Source = DataType.TypeSource.Inferred;
            }
        }

        foreach (var local in suite.Locals)
        {
            int usages;
            GDScriptWarning.Code warning;
            Node node;

            switch (local.Type)
            {
                case SuiteNode.Local.LocalType.Variable:
                    usages = local.Variable!.Usages;
                    warning = GDScriptWarning.Code.UnusedVariable;
                    node = local.Variable;
                    break;
                case SuiteNode.Local.LocalType.Constant:
                    usages = local.Constant!.Usages;
                    warning = GDScriptWarning.Code.UnusedLocalConstant;
                    node = local.Constant;
                    break;
                default:
                    continue;
            }
            if (usages == 0 && !local.Name.StartsWith('_'))
            {
                _parser.PushWarning(node, warning, local.Name);
            }
        }
    }

    private void ResolveAssignable(AssignableNode assignable, string kind)
    {
        var type = new DataType { TypeKind = DataType.Kind.Variant };

        var isConstant = assignable.Type == NodeType.Constant;
        var name = assignable.Identifier?.Name ?? "";

        if (assignable.Identifier?.Suite?.ParentBlock != null)
        {
            if (assignable.Identifier.Suite.ParentBlock.HasLocal(name))
            {
                var local = assignable.Identifier.Suite.ParentBlock.GetLocal(name);
                _parser.PushWarning(assignable.Identifier, GDScriptWarning.Code.ConfusableLocalDeclaration, local.GetName(), name);
            }
        }

        var specifiedType = new DataType();
        var hasSpecifiedType = assignable.DatatypeSpecifier != null;
        if (hasSpecifiedType)
        {
            specifiedType = TypeFromMetatype(ResolveDatatype(assignable.DatatypeSpecifier));
            type = specifiedType.Copy();
        }

        if (assignable.Initializer != null)
        {
            ReduceExpression(assignable.Initializer);

            if (assignable.Initializer.Type == NodeType.Array)
            {
                if (hasSpecifiedType && specifiedType.HasContainerElementType(0))
                {
                    UpdateArrayLiteralElementType((ArrayNode)assignable.Initializer, specifiedType.GetContainerElementType(0));
                }
            }
            else if (assignable.Initializer.Type == NodeType.Dictionary)
            {
                if (hasSpecifiedType && specifiedType.HasContainerElementTypes())
                {
                    UpdateDictionaryLiteralElementType((DictionaryNode)assignable.Initializer, specifiedType.GetContainerElementTypeOrVariant(0), specifiedType.GetContainerElementTypeOrVariant(1));
                }
            }

            if (isConstant && !assignable.Initializer.IsConstant)
            {
                var initializerValue = MakeExpressionReducedValue(assignable.Initializer, out var isInitializerValueReduced);
                if (isInitializerValueReduced)
                {
                    assignable.Initializer.IsConstant = true;
                    assignable.Initializer.ReducedValue = initializerValue;
                }
                else
                {
                    PushError($"Assigned value for {kind} \"{name}\" isn't a constant expression.", assignable.Initializer);
                }
            }

            if (hasSpecifiedType && assignable.Initializer.IsConstant)
            {
                UpdateConstExpressionBuiltinType(assignable.Initializer, specifiedType, "assign");
            }
            var initializerType = assignable.Initializer.GetDatatype();

            if (assignable.InferDatatype)
            {
                if (!initializerType.IsSet() || initializerType.HasNoType() || !initializerType.IsHardType())
                {
                    PushError($"Cannot infer the type of \"{name}\" {kind} because the value doesn't have a set type.", assignable.Initializer);
                }
                else if (initializerType.TypeKind == DataType.Kind.Builtin && initializerType.BuiltinType == VariantType.Nil && !isConstant)
                {
                    PushError($"Cannot infer the type of \"{name}\" {kind} because the value is \"null\".", assignable.Initializer);
                }
                if (initializerType.IsHardType() && initializerType.IsVariant())
                {
                    _parser.PushWarning(assignable, GDScriptWarning.Code.InferenceOnVariant, kind);
                }
            }
            else
            {
                if (!initializerType.IsSet())
                {
                    PushError($"Could not resolve type for {kind} \"{name}\".", assignable.Initializer);
                }
            }

            if (!hasSpecifiedType)
            {
                type = initializerType.Copy();

                if (!type.IsSet() || (type.IsHardType() && type.TypeKind == DataType.Kind.Builtin && type.BuiltinType == VariantType.Nil && !isConstant))
                {
                    type.TypeKind = DataType.Kind.Variant;
                }

                type.Source = assignable.InferDatatype || isConstant ? DataType.TypeSource.AnnotatedInferred : DataType.TypeSource.Inferred;
            }
            else if (!specifiedType.IsVariant())
            {
                if (initializerType.IsVariant() || !initializerType.IsHardType())
                {
                    MarkNodeUnsafe(assignable.Initializer);
                    assignable.UseConversionAssign = true;
                    if (!initializerType.IsVariant() && !IsTypeCompatible(specifiedType, initializerType, true, assignable.Initializer))
                    {
                        DowngradeNodeTypeSource(assignable.Initializer);
                    }
                }
                else if (!IsTypeCompatible(specifiedType, initializerType, true, assignable.Initializer))
                {
                    if (!isConstant && IsTypeCompatible(initializerType, specifiedType))
                    {
                        MarkNodeUnsafe(assignable.Initializer);
                        assignable.UseConversionAssign = true;
                    }
                    else
                    {
                        PushError($"Cannot assign a value of type {initializerType} to {kind} \"{name}\" with specified type {specifiedType}.", assignable.Initializer);
                    }
                }
                else if ((specifiedType.HasContainerElementType(0) && !initializerType.HasContainerElementType(0)) || (specifiedType.HasContainerElementType(1) && !initializerType.HasContainerElementType(1)))
                {
                    MarkNodeUnsafe(assignable.Initializer);
                }
                else if (specifiedType.BuiltinType == VariantType.Int && initializerType.BuiltinType == VariantType.Float)
                {
                    _parser.PushWarning(assignable.Initializer, GDScriptWarning.Code.NarrowingConversion);
                }
            }
        }

        var isParameter = assignable.Type == NodeType.Parameter;
        if (!hasSpecifiedType)
        {
            var declarationType = isConstant ? "Constant" : (isParameter ? "Parameter" : "Variable");
            if (assignable.InferDatatype || isConstant)
            {
                // Do not produce the `INFERRED_DECLARATION` warning on type import because there is no way to specify the true type.
                // And removing the metatype makes it impossible to use the constant as a type hint (especially for enums).
                var isTypeImport = isConstant && assignable.Initializer != null && assignable.Initializer.Datatype.IsMetaType;
                if (!isTypeImport)
                {
                    _parser.PushWarning(assignable, GDScriptWarning.Code.InferredDeclaration, declarationType, name);
                }
            }
            else
            {
                _parser.PushWarning(assignable, GDScriptWarning.Code.UntypedDeclaration, declarationType, name);
            }
        }
        else if (!isParameter && specifiedType.TypeKind == DataType.Kind.Enum && assignable.Initializer == null)
        {
            // Warn about enum variables without default value. Unless the enum defines the "0" value, then it's fine.
            var hasZeroValue = false;
            foreach (var kv in specifiedType.EnumValues)
            {
                if (kv.Value == 0)
                {
                    hasZeroValue = true;
                    break;
                }
            }
            if (!hasZeroValue)
            {
                _parser.PushWarning(assignable, GDScriptWarning.Code.EnumVariableWithoutDefault, name);
            }
        }

        type.IsConstant = isConstant;
        type.IsReadOnly = false;
        assignable.SetDatatype(type);
    }

    private void ResolveVariable(VariableNode variable, bool isLocal)
    {
        const string Kind = "variable";
        ResolveAssignable(variable, Kind);

        IsShadowing(variable.Identifier!, Kind, isLocal);
    }

    private void ResolveConstant(ConstantNode constant, bool isLocal)
    {
        const string Kind = "constant";
        ResolveAssignable(constant, Kind);

        IsShadowing(constant.Identifier!, Kind, isLocal);
    }

    private void ResolveParameter(ParameterNode parameter) => ResolveAssignable(parameter, "parameter");

    private void ResolveIf(IfNode node)
    {
        ReduceExpression(node.Condition);

        ResolveSuite(node.TrueBlock);

        if (node.FalseBlock != null)
        {
            ResolveSuite(node.FalseBlock);
        }
    }

    private void ResolveFor(ForNode node)
    {
        var variableType = new DataType();
        var listType = new DataType();

        if (node.List != null)
        {
            ReduceExpression(node.List);

            var isRange = false;
            if (node.List.Type == NodeType.Call)
            {
                var call = (CallNode)node.List;
                if (call.GetCalleeType() == NodeType.Identifier)
                {
                    if (((IdentifierNode)call.Callee!).Name == "range")
                    {
                        if (call.Arguments.Count == 0)
                        {
                            PushError("Invalid call for \"range()\" function. Expected at least 1 argument, none given.", call);
                        }
                        else if (call.Arguments.Count > 3)
                        {
                            PushError($"Invalid call for \"range()\" function. Expected at most 3 arguments, {call.Arguments.Count} given.", call);
                        }
                        isRange = true;
                        variableType.Source = DataType.TypeSource.AnnotatedInferred;
                        variableType.TypeKind = DataType.Kind.Builtin;
                        variableType.BuiltinType = VariantType.Int;
                    }
                }
            }

            listType = node.List.GetDatatype();

            if (!listType.IsHardType())
            {
                MarkNodeUnsafe(node.List);
            }

            if (isRange)
            {
                // Already solved.
            }
            else if (listType.IsVariant())
            {
                variableType.TypeKind = DataType.Kind.Variant;
                MarkNodeUnsafe(node.List);
            }
            else if (listType.HasContainerElementType(0))
            {
                variableType = listType.GetContainerElementType(0);
                variableType.Source = listType.Source;
            }
            else if (listType.IsTypedContainerType())
            {
                variableType = listType.GetTypedContainerType();
                variableType.Source = listType.Source;
            }
            else if (listType.BuiltinType is VariantType.Int or VariantType.Float or VariantType.String)
            {
                variableType.Source = listType.Source;
                variableType.TypeKind = DataType.Kind.Builtin;
                variableType.BuiltinType = listType.BuiltinType;
            }
            else if (listType.BuiltinType is VariantType.Vector2I or VariantType.Vector3I)
            {
                variableType.Source = listType.Source;
                variableType.TypeKind = DataType.Kind.Builtin;
                variableType.BuiltinType = VariantType.Int;
            }
            else if (listType.BuiltinType is VariantType.Vector2 or VariantType.Vector3)
            {
                variableType.Source = listType.Source;
                variableType.TypeKind = DataType.Kind.Builtin;
                variableType.BuiltinType = VariantType.Float;
            }
            else if (listType.BuiltinType == VariantType.Object)
            {
                if (GetFunctionSignature(node.List, false, listType, "_iter_get", out var returnType, [], out _, out _, out _))
                {
                    variableType = returnType;
                    variableType.Source = listType.Source;
                }
                else if (!listType.IsHardType())
                {
                    variableType.TypeKind = DataType.Kind.Variant;
                }
                else
                {
                    PushError($"Unable to iterate on object of type \"{listType}\".", node.List);
                }
            }
            else if (listType.BuiltinType is VariantType.Array or VariantType.Dictionary || !listType.IsHardType())
            {
                variableType.TypeKind = DataType.Kind.Variant;
            }
            else
            {
                PushError($"Unable to iterate on value of type \"{listType}\".", node.List);
            }
        }

        if (node.Variable != null)
        {
            if (node.DatatypeSpecifier != null)
            {
                var specifiedType = TypeFromMetatype(ResolveDatatype(node.DatatypeSpecifier));
                if (!specifiedType.IsVariant())
                {
                    if (variableType.IsVariant() || !variableType.IsHardType())
                    {
                        MarkNodeUnsafe(node.Variable);
                        node.UseConversionAssign = true;
                    }
                    else if (!IsTypeCompatible(specifiedType, variableType, true, node.Variable))
                    {
                        if (IsTypeCompatible(variableType, specifiedType))
                        {
                            MarkNodeUnsafe(node.Variable);
                            node.UseConversionAssign = true;
                        }
                        else
                        {
                            PushError($"Unable to iterate on value of type \"{listType}\" with variable of type \"{specifiedType}\".", node.DatatypeSpecifier);
                        }
                    }
                    else if (!IsTypeCompatible(specifiedType, variableType))
                    {
                        node.UseConversionAssign = true;
                    }
                    if (node.List != null)
                    {
                        if (node.List.Type == NodeType.Array)
                        {
                            UpdateArrayLiteralElementType((ArrayNode)node.List, specifiedType);
                        }
                        else if (node.List.Type == NodeType.Dictionary)
                        {
                            UpdateDictionaryLiteralElementType((DictionaryNode)node.List, specifiedType, DataType.GetVariantType());
                        }
                    }
                }
                node.Variable.SetDatatype(specifiedType);
            }
            else
            {
                node.Variable.SetDatatype(variableType);
                if (variableType.IsHardType())
                {
                    _parser.PushWarning(node.Variable, GDScriptWarning.Code.InferredDeclaration, "\"for\" iterator variable", node.Variable.Name);
                }
                else
                {
                    _parser.PushWarning(node.Variable, GDScriptWarning.Code.UntypedDeclaration, "\"for\" iterator variable", node.Variable.Name);
                }
            }
        }

        ResolveSuite(node.Loop);
        if (node.Variable != null)
        {
            IsShadowing(node.Variable, "\"for\" iterator variable", true);
        }
    }

    private void ResolveWhile(WhileNode node)
    {
        ReduceExpression(node.Condition);
        ResolveSuite(node.Loop);
    }

    private void ResolveAssert(AssertNode node)
    {
        ReduceExpression(node.Condition);
        if (node.Message != null)
        {
            ReduceExpression(node.Message);
            var messageType = node.Message.GetDatatype();
            if (!messageType.HasNoType() && (messageType.TypeKind != DataType.Kind.Builtin || messageType.BuiltinType != VariantType.String))
            {
                PushError("Expected string for assert error message.", node.Message);
            }
        }

        if (node.Condition == null)
        {
            return;
        }

        if (node.Condition.IsConstant)
        {
            if (VariantOps.Booleanize(node.Condition.ReducedValue))
            {
                _parser.PushWarning(node.Condition, GDScriptWarning.Code.AssertAlwaysTrue);
            }
            else if (!(node.Condition is LiteralNode literal && literal.Value.Type == VariantType.Bool))
            {
                _parser.PushWarning(node.Condition, GDScriptWarning.Code.AssertAlwaysFalse);
            }
        }
    }

    private void ResolveMatch(MatchNode node)
    {
        ReduceExpression(node.Test);

        foreach (var branch in node.Branches)
        {
            ResolveMatchBranch(branch, node.Test);
        }
    }

    private void ResolveMatchBranch(MatchBranchNode branch, ExpressionNode? matchTest)
    {
        // Apply annotations.
        foreach (var annotation in branch.Annotations)
        {
            ResolveAnnotation(annotation);
            annotation.Apply(_parser, branch, null); // TODO: Provide `p_class`.
        }

        foreach (var pattern in branch.Patterns)
        {
            ResolveMatchPattern(pattern, matchTest);
        }

        if (branch.GuardBody != null)
        {
            ResolveSuite(branch.GuardBody, false);
        }

        ResolveSuite(branch.Block);

        if (branch.Patterns.Count == 1)
        {
            foreach (var (_, bind) in branch.Patterns[0].Binds)
            {
                if (bind.Usages == 0 && !bind.Name.StartsWith('_'))
                {
                    _parser.PushWarning(bind, GDScriptWarning.Code.UnusedVariable, bind.Name);
                }
            }
        }
    }

    private void ResolveMatchPattern(PatternNode? pattern, ExpressionNode? matchTest)
    {
        if (pattern == null)
        {
            return;
        }

        switch (pattern.Pattern)
        {
            case PatternNode.PatternType.Literal:
                if (pattern.Literal != null)
                {
                    ReduceLiteral(pattern.Literal);
                }
                break;
            case PatternNode.PatternType.Expression:
                if (pattern.Expression != null)
                {
                    ExpressionNode? expr = pattern.Expression;
                    ReduceExpression(expr);
                    if (!expr.IsConstant)
                    {
                        while (expr != null && expr.Type == NodeType.Subscript)
                        {
                            var sub = (SubscriptNode)expr;
                            expr = sub.IsAttribute ? sub.Base : null;
                        }
                        if (expr == null || expr.Type != NodeType.Identifier)
                        {
                            PushError("Expression in match pattern must be a constant expression, an identifier, or an attribute access (\"A.B\").", expr); // Godot passes no node for a subscript, so the error takes the parser's last token.
                        }
                    }
                }
                break;
            case PatternNode.PatternType.Bind:
            {
                var result = new DataType();
                if (matchTest != null)
                {
                    result = matchTest.GetDatatype();
                }
                else
                {
                    result.TypeKind = DataType.Kind.Variant;
                }
                if (pattern.Bind != null)
                {
                    pattern.Bind.SetDatatype(result);
                    IsShadowing(pattern.Bind, "pattern bind", true);
                }
                break;
            }
            case PatternNode.PatternType.Array:
                foreach (var element in pattern.Array)
                {
                    ResolveMatchPattern(element, null);
                }
                break;
            case PatternNode.PatternType.Dictionary:
                foreach (var pair in pattern.Dictionary)
                {
                    if (pair.Key != null)
                    {
                        ReduceExpression(pair.Key);
                        if (!pair.Key.IsConstant)
                        {
                            PushError("Expression in dictionary pattern key must be a constant.", pair.Key);
                        }
                    }

                    if (pair.ValuePattern != null)
                    {
                        ResolveMatchPattern(pair.ValuePattern, null);
                    }
                }
                break;
            case PatternNode.PatternType.Wildcard:
            case PatternNode.PatternType.Rest:
                break;
        }
    }

    private void ResolveReturn(ReturnNode node)
    {
        var hasExpectedType = _parser.CurrentFunction != null;
        var expectedType = hasExpectedType ? _parser.CurrentFunction!.GetDatatype() : new DataType();

        var result = new DataType();

        if (node.ReturnValue == null)
        {
            // Return type is `null` by default.
            result.Source = DataType.TypeSource.AnnotatedExplicit;
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = VariantType.Nil;
            result.IsConstant = true;
        }
        else
        {
            var isVoidFunction = hasExpectedType && expectedType.IsHardType() && expectedType.TypeKind == DataType.Kind.Builtin && expectedType.BuiltinType == VariantType.Nil;
            var isCall = node.ReturnValue.Type == NodeType.Call;
            if (isVoidFunction && isCall)
            {
                // Pretend the call is a root expression to allow those that are `void`.
                ReduceCall((CallNode)node.ReturnValue, false, true);
            }
            else
            {
                ReduceExpression(node.ReturnValue);
            }
            if (isVoidFunction)
            {
                node.VoidReturn = true;
                var returnType = node.ReturnValue.Datatype;
                if (isCall && !returnType.IsHardType())
                {
                    var functionName = _parser.CurrentFunction!.Identifier?.Name ?? "<anonymous function>";
                    var calledFunctionName = ((CallNode)node.ReturnValue).FunctionName;
                    _parser.PushWarning(node, GDScriptWarning.Code.UnsafeVoidReturn, functionName, calledFunctionName);
                    MarkNodeUnsafe(node);
                }
                else if (!isCall)
                {
                    PushError("A void function cannot return a value.", node);
                }
                result.Source = DataType.TypeSource.AnnotatedExplicit;
                result.TypeKind = DataType.Kind.Builtin;
                result.BuiltinType = VariantType.Nil;
                result.IsConstant = true;
            }
            else
            {
                if (node.ReturnValue.Type == NodeType.Array && hasExpectedType && expectedType.HasContainerElementType(0))
                {
                    UpdateArrayLiteralElementType((ArrayNode)node.ReturnValue, expectedType.GetContainerElementType(0));
                }
                else if (node.ReturnValue.Type == NodeType.Dictionary && hasExpectedType && expectedType.HasContainerElementTypes())
                {
                    UpdateDictionaryLiteralElementType((DictionaryNode)node.ReturnValue, expectedType.GetContainerElementTypeOrVariant(0), expectedType.GetContainerElementTypeOrVariant(1));
                }
                if (hasExpectedType && expectedType.IsHardType() && node.ReturnValue.IsConstant)
                {
                    UpdateConstExpressionBuiltinType(node.ReturnValue, expectedType, "return");
                }
                result = node.ReturnValue.GetDatatype();
            }
        }

        if (hasExpectedType && !expectedType.IsVariant() && expectedType.IsHardType())
        {
            if (result.IsVariant() || !result.IsHardType())
            {
                node.UseConversion = true;
                MarkNodeUnsafe(node);
            }
            else if (!IsTypeCompatible(expectedType, result, true, node))
            {
                if (IsTypeCompatible(result, expectedType))
                {
                    node.UseConversion = true;
                    MarkNodeUnsafe(node);
                }
                else
                {
                    PushError($"Cannot return value of type \"{result}\" because the function return type is \"{expectedType}\".", node);
                }
            }
            else
            {
                if (!IsTypeCompatible(expectedType, result))
                {
                    node.UseConversion = true;
                }
                if (expectedType.BuiltinType == VariantType.Int && result.BuiltinType == VariantType.Float)
                {
                    _parser.PushWarning(node, GDScriptWarning.Code.NarrowingConversion);
                }
            }
        }

        node.SetDatatype(result);
    }
}
