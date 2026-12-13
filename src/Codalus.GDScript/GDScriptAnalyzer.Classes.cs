// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (resolve_class_member, resolve_class_interface,
// resolve_class_body), tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine
// contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    private void ResolveClassMember(ClassNode @class, string name, Node? source = null)
    {
        if (!@class.HasMember(name))
        {
            return;
        }
        ResolveClassMember(@class, @class.MembersIndices[name], source);
    }

    private void ResolveClassMember(ClassNode @class, int index, Node? source = null)
    {
        if (index < 0 || index >= @class.Members.Count)
        {
            return;
        }

        var member = @class.Members[index];
        if (source == null && _parser.HasClass(@class))
        {
            source = member.GetSourceNode();
        }

        var parserRef = EnsureCachedExternalParserForClass(@class, null, "Trying to resolve class member", source);
        try
        {
            ResolveClassMemberInner(@class, index, member, source, parserRef);
        }
        finally
        {
            EnsureCachedExternalParserForClass(member.GetDatatype().ClassType, @class, "Trying to resolve datatype of class member", source);
            var memberType = member.GetDatatype();
            for (var i = 0; i < memberType.GetContainerElementTypeCount(); ++i)
            {
                EnsureCachedExternalParserForClass(memberType.GetContainerElementType(i).ClassType, @class, "Trying to resolve datatype of class member", source);
            }
        }
    }

    private void ResolveClassMemberInner(ClassNode @class, int index, ClassNode.Member member, Node? source, GDScriptParserRef? parserRef)
    {
        if (member.GetDatatype().IsResolving())
        {
            PushError($"Could not resolve member \"{member.GetName()}\": Cyclic reference.", source);
            return;
        }

        if (member.GetDatatype().IsSet())
        {
            return;
        }

        // If it's already resolving, that's ok.
        if (!@class.BaseType.IsResolving())
        {
            var err = ResolveClassInheritance(@class);
            if (err != GodotError.Ok)
            {
                return;
            }
        }

        if (!_parser.HasClass(@class))
        {
            if (parserRef == null)
            {
                // Error already pushed.
                return;
            }

            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (err != GodotError.Ok)
            {
                PushError($"Could not parse script \"{@class.GetDatatype().ScriptPath}\": {GodotErrors.GetName(err)} (While resolving external class member \"{member.GetName()}\").", source);
                return;
            }

            var otherAnalyzer = parserRef.GetAnalyzer();
            var otherParser = parserRef.GetParser();

            var errorCount = otherParser.ErrorList.Count;
            otherAnalyzer.ResolveClassMember(@class, index);
            if (otherParser.ErrorList.Count > errorCount)
            {
                PushError($"Could not resolve external class member \"{member.GetName()}\".", source);
                return;
            }

            return;
        }

        var previousClass = _parser.CurrentClass;
        _parser.CurrentClass = @class;

        var resolvingDatatype = new DataType { TypeKind = DataType.Kind.Resolving };

        {
            var memberNode = member.GetSourceNode();
            if (memberNode != null && memberNode.Type != NodeType.Annotation)
            {
                // Apply @warning_ignore annotations before resolving member.
                foreach (var annotation in memberNode.Annotations)
                {
                    if (annotation.Name == "@warning_ignore")
                    {
                        ResolveAnnotation(annotation);
                        annotation.Apply(_parser, memberNode, @class);
                    }
                }
            }
            switch (member.Type)
            {
                case ClassNode.Member.MemberType.Variable:
                {
                    var variable = member.Variable;
                    var previousStaticContext = _staticContext;
                    _staticContext = variable.IsStatic;

                    CheckClassMemberNameConflict(@class, variable.Identifier!.Name, variable);

                    variable.SetDatatype(resolvingDatatype);
                    ResolveVariable(variable, false);
                    ResolvePendingLambdaBodies();

                    // Apply annotations.
                    foreach (var annotation in variable.Annotations)
                    {
                        if (annotation.Name != "@warning_ignore")
                        {
                            ResolveAnnotation(annotation);
                            annotation.Apply(_parser, variable, @class);
                        }
                    }

                    _staticContext = previousStaticContext;

                    if (variable.Exported && variable.Onready)
                    {
                        _parser.PushWarning(variable, GDScriptWarning.Code.OnreadyWithExport);
                    }
                    if (variable.Initializer != null)
                    {
                        // Check if it is call to get_node() on self (using shorthand $ or not), so we can check if @onready is needed.
                        // This could be improved by traversing the expression fully and checking the presence of get_node at any level.
                        if (!variable.IsStatic && !variable.Onready && variable.Initializer.Type is NodeType.GetNode or NodeType.Call or NodeType.Cast)
                        {
                            Node? expr = variable.Initializer;
                            if (expr.Type == NodeType.Cast)
                            {
                                expr = ((CastNode)expr).Operand;
                            }
                            var isGetNode = expr?.Type == NodeType.GetNode;
                            var isUsingShorthand = isGetNode;
                            if (!isGetNode && expr?.Type == NodeType.Call)
                            {
                                isUsingShorthand = false;
                                var call = (CallNode)expr;
                                if (call.FunctionName == "get_node")
                                {
                                    switch (call.GetCalleeType())
                                    {
                                        case NodeType.Identifier:
                                            isGetNode = true;
                                            break;
                                        case NodeType.Subscript:
                                        {
                                            var subscript = (SubscriptNode)call.Callee!;
                                            isGetNode = subscript.IsAttribute && subscript.Base?.Type == NodeType.Self;
                                            break;
                                        }
                                    }
                                }
                            }
                            if (isGetNode)
                            {
                                var offendingSyntax = "get_node()";
                                if (isUsingShorthand)
                                {
                                    var getNodeNode = (GetNodeNode)expr!;
                                    offendingSyntax = getNodeNode.UseDollar ? "$" : "%";
                                }
                                _parser.PushWarning(variable, GDScriptWarning.Code.GetNodeDefaultWithoutOnready, offendingSyntax);
                            }
                        }
                    }
                    break;
                }
                case ClassNode.Member.MemberType.Constant:
                {
                    var constant = member.Constant;
                    CheckClassMemberNameConflict(@class, constant.Identifier!.Name, constant);
                    constant.SetDatatype(resolvingDatatype);
                    ResolveConstant(constant, false);

                    // Apply annotations.
                    foreach (var annotation in constant.Annotations)
                    {
                        ResolveAnnotation(annotation);
                        annotation.Apply(_parser, constant, @class);
                    }
                    break;
                }
                case ClassNode.Member.MemberType.Signal:
                {
                    var signal = member.Signal;
                    CheckClassMemberNameConflict(@class, signal.Identifier!.Name, signal);

                    signal.SetDatatype(resolvingDatatype);

                    // This is the _only_ way to declare a signal. Therefore, we can generate its
                    // MethodInfo inline so it's a tiny bit more efficient.
                    var mi = new MethodInfo { Name = signal.Identifier.Name };

                    foreach (var param in signal.Parameters)
                    {
                        var paramType = TypeFromMetatype(ResolveDatatype(param.DatatypeSpecifier));
                        param.SetDatatype(paramType);
                        if (param.DatatypeSpecifier == null)
                        {
                            _parser.PushWarning(param, GDScriptWarning.Code.UntypedDeclaration, "Parameter", param.Identifier!.Name);
                        }
                        mi.Arguments.Add(paramType.ToPropertyInfo(param.Identifier!.Name));
                        // Signals do not support parameter default values.
                    }
                    signal.SetDatatype(MakeSignalType(mi));
                    signal.MethodInfo = mi;

                    // Apply annotations.
                    foreach (var annotation in signal.Annotations)
                    {
                        ResolveAnnotation(annotation);
                        annotation.Apply(_parser, signal, @class);
                    }
                    break;
                }
                case ClassNode.Member.MemberType.Enum:
                {
                    var @enum = member.MEnum;
                    CheckClassMemberNameConflict(@class, @enum.Identifier!.Name, @enum);

                    @enum.SetDatatype(resolvingDatatype);
                    var enumType = MakeClassEnumType(@enum.Identifier.Name, @class, _parser.ScriptPath, true);

                    var prevEnum = _currentEnum;
                    _currentEnum = @enum;

                    var dictionary = new GodotDictionary();
                    for (var j = 0; j < @enum.Values.Count; j++)
                    {
                        var element = @enum.Values[j];

                        if (element.CustomValue != null)
                        {
                            ReduceExpression(element.CustomValue);
                            if (!element.CustomValue.IsConstant)
                            {
                                PushError("Enum values must be constant.", element.CustomValue);
                            }
                            else if (element.CustomValue.ReducedValue.Type != VariantType.Int)
                            {
                                PushError("Enum values must be integers.", element.CustomValue);
                            }
                            else
                            {
                                element.Val = element.CustomValue.ReducedValue.AsInt();
                                element.Resolved = true;
                            }
                        }
                        else
                        {
                            if (element.Index > 0)
                            {
                                element.Val = element.ParentEnum!.Values[element.Index - 1].Val + 1;
                            }
                            else
                            {
                                element.Val = 0;
                            }
                            element.Resolved = true;
                        }

                        enumType.EnumValues[element.Identifier!.Name] = element.Val;
                        dictionary.Set(Variant.FromString(element.Identifier.Name), element.Val);

                        // Named enum identifiers do not shadow anything since you can only access them with `NamedEnum.ENUM_VALUE`.
                        if (@enum.Identifier.Name.Length == 0)
                        {
                            IsShadowing(element.Identifier, "enum member", false);
                        }
                    }

                    _currentEnum = prevEnum;

                    dictionary.IsReadOnly = true;
                    @enum.SetDatatype(enumType);
                    @enum.Dictionary = new Variant(VariantType.Dictionary, dictionary);

                    // Apply annotations.
                    foreach (var annotation in @enum.Annotations)
                    {
                        ResolveAnnotation(annotation);
                        annotation.Apply(_parser, @enum, @class);
                    }
                    break;
                }
                case ClassNode.Member.MemberType.Function:
                    foreach (var annotation in member.Function.Annotations)
                    {
                        ResolveAnnotation(annotation);
                        annotation.Apply(_parser, member.Function, @class);
                    }
                    ResolveFunctionSignature(member.Function, source);
                    break;
                case ClassNode.Member.MemberType.EnumValue:
                {
                    var enumValue = member.EnumValue;
                    enumValue.Identifier!.SetDatatype(resolvingDatatype);

                    if (enumValue.CustomValue != null)
                    {
                        CheckClassMemberNameConflict(@class, enumValue.Identifier.Name, enumValue.CustomValue);

                        var prevEnum = _currentEnum;
                        _currentEnum = enumValue.ParentEnum;
                        ReduceExpression(enumValue.CustomValue);
                        _currentEnum = prevEnum;

                        if (!enumValue.CustomValue.IsConstant)
                        {
                            PushError("Enum values must be constant.", enumValue.CustomValue);
                        }
                        else if (enumValue.CustomValue.ReducedValue.Type != VariantType.Int)
                        {
                            PushError("Enum values must be integers.", enumValue.CustomValue);
                        }
                        else
                        {
                            enumValue.Val = enumValue.CustomValue.ReducedValue.AsInt();
                            enumValue.Resolved = true;
                        }
                    }
                    else
                    {
                        CheckClassMemberNameConflict(@class, enumValue.Identifier.Name, enumValue.ParentEnum!);

                        if (enumValue.Index > 0)
                        {
                            var prevName = enumValue.ParentEnum!.Values[enumValue.Index - 1].Identifier!.Name;
                            ResolveClassMember(@class, prevName, enumValue.Identifier);
                            enumValue.Val = enumValue.ParentEnum.Values[enumValue.Index - 1].Val + 1;
                        }
                        else
                        {
                            enumValue.Val = 0;
                        }
                        enumValue.Resolved = true;
                    }

                    // Also update the original references.
                    if (enumValue.ParentEnum != null && enumValue.Index >= 0 && enumValue.Index < enumValue.ParentEnum.Values.Count)
                    {
                        enumValue.ParentEnum.Values[enumValue.Index] = enumValue.Clone();
                    }

                    enumValue.Identifier.SetDatatype(MakeClassEnumType(UnnamedEnum, @class, _parser.ScriptPath, false));
                    break;
                }
                case ClassNode.Member.MemberType.Class:
                    CheckClassMemberNameConflict(@class, member.MClass.Identifier!.Name, member.MClass);
                    // If it's already resolving, that's ok.
                    if (!member.MClass.BaseType.IsResolving())
                    {
                        ResolveClassInheritance(member.MClass, source);
                    }
                    break;
                case ClassNode.Member.MemberType.Group:
                    // No-op, but needed to silence warnings.
                    break;
                case ClassNode.Member.MemberType.Undefined:
                    _parser.InternalErrors.Add("Trying to resolve undefined member.");
                    break;
            }
        }

        _parser.CurrentClass = previousClass;
    }

    private void ResolveClassInterface(ClassNode @class, Node? source = null)
    {
        if (source == null && _parser.HasClass(@class))
        {
            source = @class;
        }

        var parserRef = EnsureCachedExternalParserForClass(@class, null, "Trying to resolve class interface", source);

        if (@class.ResolvedInterface)
        {
            return;
        }

        var hasStaticData = @class.HasStaticData;

        if (!_parser.HasClass(@class))
        {
            if (parserRef == null)
            {
                // Error already pushed.
                return;
            }

            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (err != GodotError.Ok)
            {
                PushError($"Could not parse script \"{@class.GetDatatype().ScriptPath}\": {GodotErrors.GetName(err)}.", source);
                return;
            }

            var otherAnalyzer = parserRef.GetAnalyzer();
            var otherParser = parserRef.GetParser();

            var errorCount = otherParser.ErrorList.Count;
            otherAnalyzer.ResolveClassInterface(@class);
            if (otherParser.ErrorList.Count > errorCount)
            {
                PushError($"Could not resolve class \"{@class.Fqcn}\".", source);
                return;
            }

            return;
        }

        @class.ResolvedInterface = true;

        if (ResolveClassInheritance(@class) != GodotError.Ok)
        {
            return;
        }

        var baseType = @class.BaseType;
        if (baseType.TypeKind == DataType.Kind.Class && baseType.ClassType != null)
        {
            ResolveClassInterface(baseType.ClassType, @class);
        }

        for (var i = 0; i < @class.Members.Count; i++)
        {
            ResolveClassMember(@class, i);

            if (!hasStaticData)
            {
                var member = @class.Members[i];
                if (member.Type == ClassNode.Member.MemberType.Class)
                {
                    hasStaticData = member.MClass.HasStaticData;
                }
            }
        }

        if (!hasStaticData && @class.AnnotatedStaticUnload)
        {
            Node? staticUnload = null;
            foreach (var node in @class.Annotations)
            {
                if (node.Name == "@static_unload")
                {
                    staticUnload = node;
                    break;
                }
            }
            _parser.PushWarning(staticUnload ?? @class, GDScriptWarning.Code.RedundantStaticUnload);
        }
    }

    private void ResolveClassInterface(ClassNode @class, bool recursive)
    {
        ResolveClassInterface(@class);

        if (recursive)
        {
            for (var i = 0; i < @class.Members.Count; i++)
            {
                var member = @class.Members[i];
                if (member.Type == ClassNode.Member.MemberType.Class)
                {
                    ResolveClassInterface(member.MClass, true);
                }
            }
        }
    }

    private void ResolveClassBody(ClassNode @class, Node? source = null)
    {
        if (source == null && _parser.HasClass(@class))
        {
            source = @class;
        }

        var parserRef = EnsureCachedExternalParserForClass(@class, null, "Trying to resolve class body", source);

        if (@class.ResolvedBody)
        {
            return;
        }

        if (!_parser.HasClass(@class))
        {
            if (parserRef == null)
            {
                // Error already pushed.
                return;
            }

            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.Parsed);
            if (err != GodotError.Ok)
            {
                PushError($"Could not parse script \"{@class.GetDatatype().ScriptPath}\": {GodotErrors.GetName(err)}.", source);
                return;
            }

            var otherAnalyzer = parserRef.GetAnalyzer();
            var otherParser = parserRef.GetParser();

            var errorCount = otherParser.ErrorList.Count;
            otherAnalyzer.ResolveClassBody(@class);
            if (otherParser.ErrorList.Count > errorCount)
            {
                PushError($"Could not resolve class \"{@class.Fqcn}\".", source);
                return;
            }

            return;
        }

        @class.ResolvedBody = true;

        var previousClass = _parser.CurrentClass;
        _parser.CurrentClass = @class;

        ResolveClassInterface(@class, source);

        var baseType = @class.BaseType;
        if (baseType.TypeKind == DataType.Kind.Class && baseType.ClassType != null)
        {
            ResolveClassBody(baseType.ClassType, @class);
        }

        // Do functions, properties, and groups now.
        for (var i = 0; i < @class.Members.Count; i++)
        {
            var member = @class.Members[i];
            if (member.Type == ClassNode.Member.MemberType.Function)
            {
                // Apply annotations.
                foreach (var annotation in member.Function.Annotations)
                {
                    ResolveAnnotation(annotation);
                    annotation.Apply(_parser, member.Function, @class);
                }
                ResolveFunctionBody(member.Function);
            }
            else if (member.Type == ClassNode.Member.MemberType.Variable && member.Variable.Property != VariableNode.PropertyStyle.None)
            {
                var variable = member.Variable;
                if (variable.Property == VariableNode.PropertyStyle.Inline)
                {
                    if (variable.Getter != null)
                    {
                        variable.Getter.ReturnType = variable.DatatypeSpecifier;
                        variable.Getter.SetDatatype(member.GetDatatype());

                        ResolveFunctionBody(variable.Getter);
                    }
                    if (variable.Setter != null)
                    {
                        if (variable.Setter.Parameters.Count == 0)
                        {
                            continue;
                        }
                        variable.Setter.Parameters[0].DatatypeSpecifier = variable.DatatypeSpecifier;
                        variable.Setter.Parameters[0].SetDatatype(member.GetDatatype());

                        ResolveFunctionBody(variable.Setter);
                    }
                }
            }
            else if (member.Type == ClassNode.Member.MemberType.Group)
            {
                // Apply annotation (`@export_{category,group,subgroup}`).
                ResolveAnnotation(member.Annotation);
                member.Annotation.Apply(_parser, null, @class);
            }
        }

        // Check unused variables and datatypes of property getters and setters.
        for (var i = 0; i < @class.Members.Count; i++)
        {
            var member = @class.Members[i];
            if (member.Type == ClassNode.Member.MemberType.Variable)
            {
                var variable = member.Variable;
                if (variable.Usages == 0 && variable.Identifier!.Name.StartsWith('_'))
                {
                    _parser.PushWarning(variable.Identifier, GDScriptWarning.Code.UnusedPrivateClassVariable, variable.Identifier.Name);
                }

                if (variable.Property == VariableNode.PropertyStyle.Setget)
                {
                    FunctionNode? getterFunction = null;
                    FunctionNode? setterFunction = null;

                    var hasValidGetter = false;
                    var hasValidSetter = false;

                    if (variable.GetterPointer != null)
                    {
                        if (@class.HasFunction(variable.GetterPointer.Name))
                        {
                            getterFunction = @class.GetMember(variable.GetterPointer.Name).Function;
                        }

                        if (getterFunction == null)
                        {
                            PushError($"Getter \"{variable.GetterPointer.Name}\" not found.", variable);
                        }
                        else
                        {
                            var returnDatatype = getterFunction.GetDatatype();
                            if (getterFunction.ReturnType != null)
                            {
                                returnDatatype = getterFunction.ReturnType.GetDatatype();
                                returnDatatype.IsMetaType = false;
                            }
                            returnDatatype = returnDatatype.AsHardType();

                            if (getterFunction.Parameters.Count != 0 || returnDatatype.HasNoType())
                            {
                                PushError($"Function \"{getterFunction.Identifier!.Name}\" cannot be used as getter because of its signature.", variable);
                            }
                            else if (!IsTypeCompatible(variable.GetDatatype(), returnDatatype, true))
                            {
                                PushError($"Function with return type \"{returnDatatype}\" cannot be used as getter for a property of type \"{variable.GetDatatype()}\".", variable);
                            }
                            else
                            {
                                hasValidGetter = true;
                                if (variable.GetDatatype().BuiltinType == VariantType.Int && returnDatatype.BuiltinType == VariantType.Float)
                                {
                                    _parser.PushWarning(variable, GDScriptWarning.Code.NarrowingConversion);
                                }
                            }
                        }
                    }

                    if (variable.SetterPointer != null)
                    {
                        if (@class.HasFunction(variable.SetterPointer.Name))
                        {
                            setterFunction = @class.GetMember(variable.SetterPointer.Name).Function;
                        }

                        if (setterFunction == null)
                        {
                            PushError($"Setter \"{variable.SetterPointer.Name}\" not found.", variable);
                        }
                        else if (setterFunction.Parameters.Count != 1)
                        {
                            PushError($"Function \"{setterFunction.Identifier!.Name}\" cannot be used as setter because of its signature.", variable);
                        }
                        else if (!IsTypeCompatible(variable.GetDatatype(), setterFunction.Parameters[0].GetDatatype(), true))
                        {
                            PushError($"Function with argument type \"{setterFunction.Parameters[0].GetDatatype()}\" cannot be used as setter for a property of type \"{variable.GetDatatype()}\".", variable);
                        }
                        else
                        {
                            hasValidSetter = true;

                            if (variable.GetDatatype().BuiltinType == VariantType.Float && setterFunction.Parameters[0].GetDatatype().BuiltinType == VariantType.Int)
                            {
                                _parser.PushWarning(variable, GDScriptWarning.Code.NarrowingConversion);
                            }
                        }
                    }

                    if (variable.GetDatatype().IsVariant() && hasValidGetter && hasValidSetter)
                    {
                        if (!IsTypeCompatible(getterFunction!.GetDatatype().AsHardType(), setterFunction!.Parameters[0].GetDatatype(), true))
                        {
                            PushError($"Getter with type \"{getterFunction.GetDatatype().ToStringStrict()}\" cannot be used along with setter of type \"{setterFunction.Parameters[0].GetDatatype()}\".", variable);
                        }
                    }
                }
            }
            else if (member.Type == ClassNode.Member.MemberType.Signal)
            {
                if (member.Signal.Usages == 0)
                {
                    _parser.PushWarning(member.Signal.Identifier!, GDScriptWarning.Code.UnusedSignal, member.Signal.Identifier!.Name);
                }
            }
        }

        if (_pendingBodyResolutionLambdas.Count > 0)
        {
            _parser.InternalErrors.Add("GDScript bug (please report): Not all pending lambda bodies were resolved in time.");
            ResolvePendingLambdaBodies();
        }

        // Resolve base abstract class/method implementation requirements.
        if (!@class.IsAbstract)
        {
            var implementedFuncs = new HashSet<string>(StringComparer.Ordinal);
            var baseClass = @class;
            while (baseClass != null)
            {
                if (!baseClass.IsAbstract && baseClass != @class)
                {
                    break;
                }
                foreach (var member in baseClass.Members)
                {
                    if (member.Type == ClassNode.Member.MemberType.Function)
                    {
                        if (member.Function.IsAbstract)
                        {
                            if (baseClass == @class)
                            {
                                var className = @class.Identifier == null ? GodotString.GetFile(@class.Fqcn) : @class.Identifier.Name;
                                PushError($"Class \"{className}\" is not abstract but contains abstract methods. Mark the class as \"@abstract\" or remove \"@abstract\" from all methods in this class.", @class);
                                break;
                            }
                            else if (!implementedFuncs.Contains(member.Function.Identifier!.Name))
                            {
                                var className = @class.Identifier == null ? GodotString.GetFile(@class.Fqcn) : @class.Identifier.Name;
                                var baseClassName = baseClass.Identifier == null ? GodotString.GetFile(baseClass.Fqcn) : baseClass.Identifier.Name;
                                PushError($"Class \"{className}\" must implement \"{baseClassName}.{member.Function.Identifier.Name}()\" and other inherited abstract methods or be marked as \"@abstract\".", @class, ExtendsRange(@class));
                                break;
                            }
                        }
                        else
                        {
                            implementedFuncs.Add(member.Function.Identifier!.Name);
                        }
                    }
                }
                if (baseClass.BaseType.TypeKind == DataType.Kind.Class)
                {
                    baseClass = baseClass.BaseType.ClassType;
                }
                else if (baseClass.BaseType.TypeKind == DataType.Kind.Script)
                {
                    var baseParserRef = _parser.GetDependedParserFor(baseClass.BaseType.ScriptPath);
                    if (baseParserRef == null)
                    {
                        break;
                    }
                    baseClass = baseParserRef.GetParser().Head;
                }
                else
                {
                    break;
                }
            }
        }

        _parser.CurrentClass = previousClass;
    }

    private void ResolveClassBody(ClassNode @class, bool recursive)
    {
        ResolveClassBody(@class);

        if (recursive)
        {
            for (var i = 0; i < @class.Members.Count; i++)
            {
                var member = @class.Members[i];
                if (member.Type == ClassNode.Member.MemberType.Class)
                {
                    ResolveClassBody(member.MClass, true);
                }
            }
        }
    }
}
