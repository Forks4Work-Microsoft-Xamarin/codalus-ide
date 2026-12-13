// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (reduce_expression through reduce_binary_op), tag
// 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    private void ReduceExpression(ExpressionNode? expression, bool isRoot = false)
    {
        // This one makes some magic happen.

        if (expression == null)
        {
            return;
        }

        if (expression.Reduced)
        {
            // Don't do this more than once.
            return;
        }

        expression.Reduced = true;

        switch (expression.Type)
        {
            case NodeType.Array:
                ReduceArray((ArrayNode)expression);
                break;
            case NodeType.Assignment:
                ReduceAssignment((AssignmentNode)expression);
                break;
            case NodeType.Await:
                ReduceAwait((AwaitNode)expression);
                break;
            case NodeType.BinaryOperator:
                ReduceBinaryOp((BinaryOpNode)expression);
                break;
            case NodeType.Call:
                ReduceCall((CallNode)expression, false, isRoot);
                break;
            case NodeType.Cast:
                ReduceCast((CastNode)expression);
                break;
            case NodeType.Dictionary:
                ReduceDictionary((DictionaryNode)expression);
                break;
            case NodeType.GetNode:
                ReduceGetNode((GetNodeNode)expression);
                break;
            case NodeType.Identifier:
                ReduceIdentifier((IdentifierNode)expression);
                break;
            case NodeType.Lambda:
                ReduceLambda((LambdaNode)expression);
                break;
            case NodeType.Literal:
                ReduceLiteral((LiteralNode)expression);
                break;
            case NodeType.Preload:
                ReducePreload((PreloadNode)expression);
                break;
            case NodeType.Self:
                ReduceSelf((SelfNode)expression);
                break;
            case NodeType.Subscript:
                ReduceSubscript((SubscriptNode)expression);
                break;
            case NodeType.TernaryOperator:
                ReduceTernaryOp((TernaryOpNode)expression, isRoot);
                break;
            case NodeType.TypeTest:
                ReduceTypeTest((TypeTestNode)expression);
                break;
            case NodeType.UnaryOperator:
                ReduceUnaryOp((UnaryOpNode)expression);
                break;
            default:
                _parser.InternalErrors.Add("Reaching unreachable case");
                return;
        }

        if (expression.GetDatatype().TypeKind == DataType.Kind.Unresolved)
        {
            // Prevent `is_type_compatible()` errors for incomplete expressions.
            // The error can still occur if `reduce_*()` is called directly.
            expression.SetDatatype(new DataType { TypeKind = DataType.Kind.Variant });
        }
    }

    private void ReduceArray(ArrayNode array)
    {
        foreach (var element in array.Elements)
        {
            ReduceExpression(element);
        }

        // It's array in any case.
        array.SetDatatype(new DataType
        {
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = VariantType.Array,
            IsConstant = true,
        });
    }

    private static bool EnumHasValue(DataType type, long value)
    {
        foreach (var e in type.EnumValues)
        {
            if (e.Value == value)
            {
                return true;
            }
        }
        return false;
    }

    private void UpdateConstExpressionBuiltinType(ExpressionNode expression, DataType type, string usage, bool isCast = false)
    {
        if (expression.Datatype.EqualsType(type))
        {
            return;
        }
        if (type.TypeKind != DataType.Kind.Builtin && type.TypeKind != DataType.Kind.Enum)
        {
            return;
        }

        var expressionType = expression.GetDatatype();
        var isEnumCast = isCast && type.TypeKind == DataType.Kind.Enum && !type.IsMetaType && expressionType.BuiltinType == VariantType.Int;
        if (!isEnumCast && !IsTypeCompatible(type, expressionType, true, expression))
        {
            PushError($"Cannot {usage} a value of type \"{expressionType}\" as \"{type}\".", expression);
            return;
        }

        var valueType = TypeFromVariant(expression.ReducedValue, expression);
        if (expressionType.IsVariant() && !isEnumCast && !IsTypeCompatible(type, valueType, true, expression))
        {
            PushError($"Cannot {usage} a value of type \"{valueType}\" as \"{type}\".", expression);
            return;
        }

        if (type.TypeKind == DataType.Kind.Enum && valueType.BuiltinType == VariantType.Int && expression.ReducedValue.Value is long enumValue && !EnumHasValue(type, enumValue))
        {
            _parser.PushWarning(expression, GDScriptWarning.Code.IntAsEnumWithoutMatch, usage, VariantOps.Stringify(expression.ReducedValue), type.ToString());
        }

        if (valueType.BuiltinType == type.BuiltinType)
        {
            expression.SetDatatype(type);
            return;
        }

        if (!_env.Construct(type.BuiltinType, [expression.ReducedValue], out var convertedTo))
        {
            PushError($"Failed to convert a value of type \"{valueType}\" to \"{type}\".", expression);
            return;
        }

        if (type.BuiltinType == VariantType.Int && valueType.BuiltinType == VariantType.Float)
        {
            _parser.PushWarning(expression, GDScriptWarning.Code.NarrowingConversion);
        }

        expression.ReducedValue = convertedTo;
        expression.SetDatatype(type);
    }

    // When an array literal is stored (or passed as function argument) to a typed context, we then assume the array is typed.
    // This function determines which type is that (if any).
    private void UpdateArrayLiteralElementType(ArrayNode array, DataType elementType)
    {
        var expectedType = elementType.Copy();
        expectedType.ContainerElementTypes.Clear(); // Nested types (like `Array[Array[int]]`) are not currently supported.

        foreach (var elementNode in array.Elements)
        {
            if (elementNode.IsConstant)
            {
                UpdateConstExpressionBuiltinType(elementNode, expectedType, "include");
            }
            var actualType = elementNode.GetDatatype();
            if (actualType.HasNoType() || actualType.IsVariant() || !actualType.IsHardType())
            {
                MarkNodeUnsafe(elementNode);
                continue;
            }
            if (!IsTypeCompatible(expectedType, actualType, true, array))
            {
                if (IsTypeCompatible(actualType, expectedType))
                {
                    MarkNodeUnsafe(elementNode);
                    continue;
                }
                PushError($"Cannot have an element of type \"{actualType}\" in an array of type \"Array[{expectedType}]\".", elementNode);
                return;
            }
        }

        var arrayType = array.GetDatatype();
        arrayType.SetContainerElementType(0, expectedType);
        array.SetDatatype(arrayType);
    }

    // When a dictionary literal is stored (or passed as function argument) to a typed context, we then assume the dictionary is typed.
    // This function determines which type is that (if any).
    private void UpdateDictionaryLiteralElementType(DictionaryNode dictionary, DataType keyElementType, DataType valueElementType)
    {
        var expectedKeyType = keyElementType.Copy();
        var expectedValueType = valueElementType.Copy();
        expectedKeyType.ContainerElementTypes.Clear(); // Nested types (like `Dictionary[String, Array[int]]`) are not currently supported.
        expectedValueType.ContainerElementTypes.Clear();

        foreach (var element in dictionary.Elements)
        {
            var keyElementNode = element.Key;
            if (keyElementNode.IsConstant)
            {
                UpdateConstExpressionBuiltinType(keyElementNode, expectedKeyType, "include");
            }
            var actualKeyType = keyElementNode.GetDatatype();
            if (actualKeyType.HasNoType() || actualKeyType.IsVariant() || !actualKeyType.IsHardType())
            {
                MarkNodeUnsafe(keyElementNode);
            }
            else if (!IsTypeCompatible(expectedKeyType, actualKeyType, true, dictionary))
            {
                if (IsTypeCompatible(actualKeyType, expectedKeyType))
                {
                    MarkNodeUnsafe(keyElementNode);
                }
                else
                {
                    PushError($"Cannot have a key of type \"{actualKeyType}\" in a dictionary of type \"Dictionary[{expectedKeyType}, {expectedValueType}]\".", keyElementNode);
                    return;
                }
            }

            var valueElementNode = element.Value;
            if (valueElementNode.IsConstant)
            {
                UpdateConstExpressionBuiltinType(valueElementNode, expectedValueType, "include");
            }
            var actualValueType = valueElementNode.GetDatatype();
            if (actualValueType.HasNoType() || actualValueType.IsVariant() || !actualValueType.IsHardType())
            {
                MarkNodeUnsafe(valueElementNode);
            }
            else if (!IsTypeCompatible(expectedValueType, actualValueType, true, dictionary))
            {
                if (IsTypeCompatible(actualValueType, expectedValueType))
                {
                    MarkNodeUnsafe(valueElementNode);
                }
                else
                {
                    PushError($"Cannot have a value of type \"{actualValueType}\" in a dictionary of type \"Dictionary[{expectedKeyType}, {expectedValueType}]\".", valueElementNode);
                    return;
                }
            }
        }

        var dictionaryType = dictionary.GetDatatype();
        dictionaryType.SetContainerElementType(0, expectedKeyType);
        dictionaryType.SetContainerElementType(1, expectedValueType);
        dictionary.SetDatatype(dictionaryType);
    }

    private void ReduceAssignment(AssignmentNode assignment)
    {
        ReduceExpression(assignment.AssignedValue);

        // Increment assignment count for local variables.
        // Before we reduce the assignee because we don't want to warn about not being assigned when performing the assignment.
        // Also remove one usage since assignment isn't usage (reducing the assignee counts one).
        if (assignment.Assignee is IdentifierNode { Source: IdentifierNode.IdentifierSource.LocalVariable, VariableSource: not null } assigneeId)
        {
            assigneeId.VariableSource.Assignments++;
            assigneeId.VariableSource.Usages--;
        }
        else if (assignment.Assignee is IdentifierNode { Source: IdentifierNode.IdentifierSource.FunctionParameter, ParameterSource: not null } assigneeParameter)
        {
            assigneeParameter.ParameterSource.Usages--;
        }

        ReduceExpression(assignment.Assignee);

        {
            var isSubscript = false;
            var @base = assignment.Assignee;
            while (@base != null && @base.Type == NodeType.Subscript)
            {
                isSubscript = true;
                @base = ((SubscriptNode)@base).Base;
            }
            if (@base != null && @base.Type == NodeType.Identifier)
            {
                var id = (IdentifierNode)@base;
                if (_currentLambda != null && _currentLambda.CapturesIndices.ContainsKey(id.Name))
                {
                    var needWarn = false;
                    if (isSubscript)
                    {
                        var idType = id.Datatype;
                        if (idType.IsHardType())
                        {
                            switch (idType.TypeKind)
                            {
                                case DataType.Kind.Builtin:
                                    needWarn = !VariantOps.IsTypeShared(idType.BuiltinType);
                                    break;
                                case DataType.Kind.Enum:
                                    needWarn = true;
                                    break;
                            }
                        }
                    }
                    else
                    {
                        needWarn = true;
                    }
                    if (needWarn)
                    {
                        _parser.PushWarning(assignment, GDScriptWarning.Code.ConfusableCaptureReassignment, id.Name);
                    }
                }
            }
        }

        WarnConfusableTemporaryModification(assignment);

        if (assignment.AssignedValue == null || assignment.Assignee == null)
        {
            return;
        }

        var assigneeType = assignment.Assignee.GetDatatype();

        if (assigneeType.IsConstant)
        {
            PushError("Cannot assign a new value to a constant.", assignment.Assignee);
            return;
        }
        else if (assignment.Assignee is SubscriptNode { Base.IsConstant: true } constantSubscript)
        {
            var baseType = constantSubscript.Base!.Datatype;
            if (baseType.TypeKind != DataType.Kind.Script && baseType.TypeKind != DataType.Kind.Class)
            {
                // Static variables.
                PushError("Cannot assign a new value to a constant.", assignment.Assignee);
                return;
            }
        }
        else if (assigneeType.IsReadOnly)
        {
            PushError("Cannot assign a new value to a read-only property.", assignment.Assignee);
            return;
        }
        else if (assignment.Assignee.Type == NodeType.Subscript)
        {
            var sub = (SubscriptNode?)assignment.Assignee;
            while (sub != null && sub.Base != null)
            {
                var baseType = sub.Base.Datatype;
                if (baseType.IsHardType() && baseType.IsReadOnly)
                {
                    if (baseType.TypeKind == DataType.Kind.Builtin && !VariantOps.IsTypeShared(baseType.BuiltinType))
                    {
                        PushError("Cannot assign a new value to a read-only property.", assignment.Assignee);
                        return;
                    }
                }
                else
                {
                    break;
                }
                sub = sub.Base as SubscriptNode;
            }
        }

        // Check if assigned value is an array/dictionary literal, so we can make it a typed container too if appropriate.
        if (assignment.AssignedValue.Type == NodeType.Array && assigneeType.IsHardType() && assigneeType.HasContainerElementType(0))
        {
            UpdateArrayLiteralElementType((ArrayNode)assignment.AssignedValue, assigneeType.GetContainerElementType(0));
        }
        else if (assignment.AssignedValue.Type == NodeType.Dictionary && assigneeType.IsHardType() && assigneeType.HasContainerElementTypes())
        {
            UpdateDictionaryLiteralElementType((DictionaryNode)assignment.AssignedValue, assigneeType.GetContainerElementTypeOrVariant(0), assigneeType.GetContainerElementTypeOrVariant(1));
        }

        if (assignment.AssignmentOperation == AssignmentNode.Operation.None && assigneeType.IsHardType() && assignment.AssignedValue.IsConstant)
        {
            UpdateConstExpressionBuiltinType(assignment.AssignedValue, assigneeType, "assign");
        }

        var assignedValueType = assignment.AssignedValue.GetDatatype();

        var assigneeIsVariant = assigneeType.IsVariant();
        var assigneeIsHard = assigneeType.IsHardType();
        var assignedIsVariant = assignedValueType.IsVariant();
        var assignedIsHard = assignedValueType.IsHardType();
        var compatible = true;
        var downgradesAssignee = false;
        var downgradesAssigned = false;
        var opType = assignedValueType.Copy();
        if (assignment.AssignmentOperation != AssignmentNode.Operation.None && !opType.IsVariant())
        {
            opType = GetOperationType(assignment.VariantOp, assigneeType, assignedValueType, out compatible, assignment.AssignedValue);

            if (assigneeIsVariant)
            {
                // variant assignee
                MarkNodeUnsafe(assignment);
            }
            else if (!compatible)
            {
                // incompatible hard types and non-variant assignee
                MarkNodeUnsafe(assignment);
                if (assignedIsVariant)
                {
                    // incompatible hard non-variant assignee and hard variant assigned
                    assignment.UseConversionAssign = true;
                }
                else
                {
                    // incompatible hard non-variant types
                    PushError($"Invalid operands \"{assigneeType}\" and \"{assignedValueType}\" for assignment operator.", assignment);
                }
            }
            else if (opType.Source == DataType.TypeSource.Undetected && !assignedIsVariant)
            {
                // incompatible non-variant types (at least one weak)
                downgradesAssignee = !assigneeIsHard;
                downgradesAssigned = !assignedIsHard;
            }
        }
        assignment.SetDatatype(opType);

        if (assigneeIsVariant)
        {
            if (!assigneeIsHard)
            {
                // weak variant assignee
                MarkNodeUnsafe(assignment);
            }
        }
        else
        {
            if (assigneeIsHard && !assignedIsHard)
            {
                // hard non-variant assignee and weak assigned
                MarkNodeUnsafe(assignment);
                assignment.UseConversionAssign = true;
                downgradesAssigned = downgradesAssigned || (!assignedIsVariant && !IsTypeCompatible(assigneeType, opType, true, assignment.AssignedValue));
            }
            else if (compatible)
            {
                if (opType.IsVariant())
                {
                    // non-variant assignee and variant result
                    MarkNodeUnsafe(assignment);
                    if (assigneeIsHard)
                    {
                        // hard non-variant assignee and variant result
                        assignment.UseConversionAssign = true;
                    }
                    else
                    {
                        // weak non-variant assignee and variant result
                        downgradesAssignee = true;
                    }
                }
                else if (!IsTypeCompatible(assigneeType, opType, assigneeIsHard, assignment.AssignedValue))
                {
                    // non-variant assignee and incompatible result
                    MarkNodeUnsafe(assignment);
                    if (assigneeIsHard)
                    {
                        if (IsTypeCompatible(opType, assigneeType))
                        {
                            // hard non-variant assignee and maybe compatible result
                            assignment.UseConversionAssign = true;
                        }
                        else
                        {
                            // hard non-variant assignee and incompatible result
                            PushError($"Value of type \"{assignedValueType}\" cannot be assigned to a variable of type \"{assigneeType}\".", assignment.AssignedValue);
                        }
                    }
                    else
                    {
                        // weak non-variant assignee and incompatible result
                        downgradesAssignee = true;
                    }
                }
                else if ((assigneeType.HasContainerElementType(0) && !opType.HasContainerElementType(0)) || (assigneeType.HasContainerElementType(1) && !opType.HasContainerElementType(1)))
                {
                    // Typed assignee and untyped result.
                    MarkNodeUnsafe(assignment);
                }
            }
        }

        if (downgradesAssignee)
        {
            DowngradeNodeTypeSource(assignment.Assignee);
        }
        if (downgradesAssigned)
        {
            DowngradeNodeTypeSource(assignment.AssignedValue);
        }

        if (assigneeType.IsHardType() && assigneeType.BuiltinType == VariantType.Int && assignedValueType.BuiltinType == VariantType.Float)
        {
            _parser.PushWarning(assignment.AssignedValue, GDScriptWarning.Code.NarrowingConversion);
        }
        // Check for assignment with operation before assignment.
        if (assignment.AssignmentOperation != AssignmentNode.Operation.None && assignment.Assignee is IdentifierNode id2)
        {
            // Use == 1 here because this assignment was already counted in the beginning of the function.
            if (id2.Source == IdentifierNode.IdentifierSource.LocalVariable && id2.VariableSource != null && id2.VariableSource.Assignments == 1)
            {
                _parser.PushWarning(assignment, GDScriptWarning.Code.UnassignedVariableOpAssign, id2.Name, VariantOps.GetOperatorName(assignment.VariantOp));
            }
        }
    }

    private void ReduceAwait(AwaitNode node)
    {
        if (node.ToAwait == null)
        {
            node.SetDatatype(new DataType { TypeKind = DataType.Kind.Variant });
            return;
        }

        if (node.ToAwait.Type == NodeType.Call)
        {
            ReduceCall((CallNode)node.ToAwait, true);
        }
        else
        {
            ReduceExpression(node.ToAwait);
        }

        var awaitType = node.ToAwait.GetDatatype();
        // We cannot infer the type of the result of waiting for a signal.
        if (awaitType.IsHardType() && awaitType.TypeKind == DataType.Kind.Builtin && awaitType.BuiltinType == VariantType.Signal)
        {
            awaitType.TypeKind = DataType.Kind.Variant;
            awaitType.Source = DataType.TypeSource.Undetected;
        }
        else if (node.ToAwait.IsConstant)
        {
            node.IsConstant = node.ToAwait.IsConstant;
            node.ReducedValue = node.ToAwait.ReducedValue;
        }
        awaitType.IsCoroutine = false;
        node.SetDatatype(awaitType);

        var toAwaitType = node.ToAwait.GetDatatype();
        if (!toAwaitType.IsCoroutine && !toAwaitType.IsVariant() && toAwaitType.BuiltinType != VariantType.Signal)
        {
            _parser.PushWarning(node, GDScriptWarning.Code.RedundantAwait);
        }
    }

    private void ReduceBinaryOp(BinaryOpNode binaryOp)
    {
        ReduceExpression(binaryOp.LeftOperand);
        ReduceExpression(binaryOp.RightOperand);

        var leftType = binaryOp.LeftOperand?.GetDatatype() ?? new DataType();
        var rightType = binaryOp.RightOperand?.GetDatatype() ?? new DataType();

        if (!leftType.IsSet() || !rightType.IsSet())
        {
            return;
        }

        if (binaryOp.VariantOp == VariantOperator.Divide
            && leftType.BuiltinType is VariantType.Int or VariantType.Vector2I or VariantType.Vector3I or VariantType.Vector4I
            && (rightType.BuiltinType == VariantType.Int || rightType.BuiltinType == leftType.BuiltinType))
        {
            _parser.PushWarning(binaryOp, GDScriptWarning.Code.IntegerDivision);
        }

        var left = binaryOp.LeftOperand!;
        var right = binaryOp.RightOperand!;
        if (left.IsConstant && right.IsConstant && !VariantOps.IsTypeShared(left.ReducedValue.Type) && !VariantOps.IsTypeShared(right.ReducedValue.Type))
        {
            binaryOp.IsConstant = true;
            if (binaryOp.VariantOp < VariantOperator.Max)
            {
                binaryOp.ReducedValue = VariantOps.Evaluate(binaryOp.VariantOp, left.ReducedValue, right.ReducedValue, out var valid);
                if (!valid)
                {
                    if (binaryOp.ReducedValue.Type == VariantType.String)
                    {
                        PushError($"{VariantOps.ToGodotString(binaryOp.ReducedValue)} in operator {VariantOps.GetOperatorName(binaryOp.VariantOp)}.", binaryOp);
                    }
                    else
                    {
                        PushError($"Invalid operands to operator {VariantOps.GetOperatorName(binaryOp.VariantOp)}, {Variant.GetTypeName(left.ReducedValue.Type)} and {Variant.GetTypeName(right.ReducedValue.Type)}.", binaryOp);
                    }
                }
            }
            else
            {
                _parser.InternalErrors.Add("Parser bug: unknown binary operation.");
            }
            binaryOp.SetDatatype(TypeFromVariant(binaryOp.ReducedValue, binaryOp));

            return;
        }

        var result = new DataType();

        if (binaryOp.VariantOp is VariantOperator.Equal or VariantOperator.NotEqual
            && ((leftType.TypeKind == DataType.Kind.Builtin && leftType.BuiltinType == VariantType.Nil) || (rightType.TypeKind == DataType.Kind.Builtin && rightType.BuiltinType == VariantType.Nil)))
        {
            // "==" and "!=" operators always return a boolean when comparing to null.
            result.Source = DataType.TypeSource.AnnotatedExplicit;
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = VariantType.Bool;
        }
        else if (binaryOp.VariantOp == VariantOperator.Module && leftType.BuiltinType == VariantType.String)
        {
            // The modulo operator (%) on string acts as formatting and will always return a string.
            result.Source = leftType.Source;
            result.TypeKind = DataType.Kind.Builtin;
            result.BuiltinType = VariantType.String;
        }
        else if (leftType.IsVariant() || rightType.IsVariant())
        {
            // Cannot infer type because one operand can be anything.
            result.TypeKind = DataType.Kind.Variant;
            MarkNodeUnsafe(binaryOp);
        }
        else if (binaryOp.VariantOp < VariantOperator.Max)
        {
            result = GetOperationType(binaryOp.VariantOp, leftType, rightType, out var valid, binaryOp);
            if (!valid)
            {
                PushError($"Invalid operands \"{leftType}\" and \"{rightType}\" for \"{VariantOps.GetOperatorName(binaryOp.VariantOp)}\" operator.", binaryOp);
            }
            else if (!result.IsHardType())
            {
                MarkNodeUnsafe(binaryOp);
            }
        }
        else
        {
            _parser.InternalErrors.Add("Parser bug: unknown binary operation.");
        }

        binaryOp.SetDatatype(result);
    }
}
