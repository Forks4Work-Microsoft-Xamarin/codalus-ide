// Ported from Godot Engine's modules/gdscript/gdscript_analyzer.cpp (make_global_class_meta_type,
// reduce_identifier_from_base, reduce_identifier, reduce_lambda, reduce_literal, reduce_preload, reduce_self,
// reduce_subscript, reduce_ternary_op, reduce_type_test, reduce_unary_op), tag 4.8-stable. Godot Engine is
// MIT-licensed: Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptAnalyzer
{
    private static Variant ScriptValue(GDScriptResource? script) => script == null
        ? Variant.Nil
        : new Variant(VariantType.Object, new GodotObject { ClassName = script.ClassName, Script = script, IsScriptResource = true, Path = script.Path });

    private DataType MakeGlobalClassMetaType(string className, Node? source)
    {
        var path = _env.GetGlobalClassPath(className);
        if (HasExtension(path, "gd"))
        {
            var parserRef = _parser.GetDependedParserFor(path);
            if (parserRef == null)
            {
                PushError($"Could not find script for class \"{className}\".", source);
                return new DataType { Source = DataType.TypeSource.Undetected, TypeKind = DataType.Kind.Variant };
            }

            var err = parserRef.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
            if (err != GodotError.Ok)
            {
                PushError($"Could not resolve class \"{className}\", because of a parser error.", source);
                return new DataType { Source = DataType.TypeSource.Undetected, TypeKind = DataType.Kind.Variant };
            }

            return parserRef.GetParser().Head!.GetDatatype();
        }
        else
        {
            return MakeScriptMetaType(_env.LoadScript(path));
        }
    }

    private void ReduceIdentifierFromBaseSetClass(IdentifierNode identifier, DataType identifierDatatype)
    {
        identifier.SetDatatype(identifierDatatype);
        GetDependedShallowScript(identifierDatatype.ScriptPath, out var err);
        if (err != GodotError.Ok)
        {
            PushError($"Error while getting cache for script \"{identifierDatatype.ScriptPath}\".", identifier);
            return;
        }
        if (identifierDatatype.ClassType != null)
        {
            identifier.ReducedValue = ScriptValue(_parser.Cache!.GetScriptForClass(identifierDatatype.ClassType, identifierDatatype.ScriptPath));
        }
        identifier.IsConstant = true;
    }

    private void ReduceIdentifierFromBase(IdentifierNode identifier, DataType? baseOrNull = null)
    {
        if (!identifier.GetDatatype().HasNoType())
        {
            return;
        }

        var @base = baseOrNull == null ? TypeFromMetatype(_parser.CurrentClass!.GetDatatype()) : baseOrNull.Copy();

        var name = identifier.Name;

        if (@base.TypeKind == DataType.Kind.Enum)
        {
            if (@base.IsMetaType)
            {
                if (@base.EnumValues.TryGetValue(name, out var enumValue))
                {
                    identifier.SetDatatype(TypeFromMetatype(@base));
                    identifier.IsConstant = true;
                    identifier.ReducedValue = enumValue;
                    return;
                }

                // Enum does not have this value, return.
                return;
            }
            else
            {
                PushError("Cannot get property from enum value.", identifier);
                return;
            }
        }

        if (@base.TypeKind == DataType.Kind.Builtin)
        {
            if (@base.IsMetaType)
            {
                var valid = false;

                if (_env.HasBuiltinConstant(@base.BuiltinType, name))
                {
                    valid = true;

                    var constantValue = _env.GetBuiltinConstantValue(@base.BuiltinType, name);

                    identifier.IsConstant = true;
                    identifier.ReducedValue = constantValue;
                    identifier.SetDatatype(TypeFromVariant(constantValue, identifier));
                }

                if (!valid)
                {
                    var enumName = _env.GetBuiltinEnumForEnumeration(@base.BuiltinType, name);
                    if (enumName.Length > 0)
                    {
                        valid = true;

                        identifier.IsConstant = true;
                        identifier.ReducedValue = _env.GetBuiltinEnumValues(@base.BuiltinType, enumName).FirstOrDefault(v => v.Name == name).Value;
                        identifier.SetDatatype(MakeBuiltinEnumType(enumName, @base.BuiltinType, false));
                    }
                }

                if (!valid && _env.HasBuiltinEnum(@base.BuiltinType, name))
                {
                    valid = true;

                    identifier.SetDatatype(MakeBuiltinEnumType(name, @base.BuiltinType, true));
                }

                if (!valid && @base.IsHardType())
                {
                    PushError($"Cannot find member \"{name}\" in base \"{@base}\".", identifier);
                }
            }
            else
            {
                switch (@base.BuiltinType)
                {
                    case VariantType.Nil:
                        if (@base.IsHardType())
                        {
                            PushError($"Cannot get property \"{name}\" on a null object.", identifier);
                        }
                        return;
                    case VariantType.Dictionary:
                        identifier.SetDatatype(new DataType { TypeKind = DataType.Kind.Variant });
                        return;
                    default:
                        if (_env.GetBuiltinMember(@base.BuiltinType, name) is { } prop)
                        {
                            identifier.SetDatatype(TypeFromProperty(prop, false, identifier));
                            return;
                        }
                        if (_env.HasBuiltinMethod(@base.BuiltinType, name))
                        {
                            identifier.SetDatatype(MakeCallableType(_env.GetBuiltinMethodInfo(@base.BuiltinType, name)!));
                            return;
                        }
                        if (@base.IsHardType())
                        {
                            PushError($"Cannot find member \"{name}\" in base \"{@base}\".", identifier);
                        }
                        break;
                }
            }
            return;
        }

        var baseClass = @base.ClassType;
        var scriptClasses = new List<ClassNode>();
        var isBase = true;

        if (baseClass != null)
        {
            GetClassNodeCurrentScopeClasses(baseClass, scriptClasses, identifier);
        }

        var isConstructor = @base.IsMetaType && identifier.Name == "new";

        foreach (var scriptClass in scriptClasses)
        {
            if (baseOrNull == null && scriptClass.Identifier != null && scriptClass.Identifier.Name == name)
            {
                ReduceIdentifierFromBaseSetClass(identifier, scriptClass.GetDatatype());
                if (scriptClass.Outer != null)
                {
                    identifier.Source = IdentifierNode.IdentifierSource.MemberClass;
                }
                return;
            }

            if (isConstructor)
            {
                name = "_init";
            }

            if (scriptClass.HasMember(name))
            {
                ResolveClassMember(scriptClass, name, identifier);

                var member = scriptClass.GetMember(name);
                switch (member.Type)
                {
                    case ClassNode.Member.MemberType.Constant:
                        identifier.SetDatatype(member.GetDatatype());
                        identifier.IsConstant = true;
                        identifier.ReducedValue = member.Constant.Initializer?.ReducedValue ?? Variant.Nil;
                        identifier.Source = IdentifierNode.IdentifierSource.MemberConstant;
                        identifier.ConstantSource = member.Constant;
                        return;

                    case ClassNode.Member.MemberType.EnumValue:
                        identifier.SetDatatype(member.GetDatatype());
                        identifier.IsConstant = true;
                        identifier.ReducedValue = member.EnumValue.Val;
                        identifier.Source = IdentifierNode.IdentifierSource.MemberConstant;
                        return;

                    case ClassNode.Member.MemberType.Enum:
                        identifier.SetDatatype(member.GetDatatype());
                        identifier.IsConstant = true;
                        identifier.ReducedValue = member.MEnum.Dictionary;
                        identifier.Source = IdentifierNode.IdentifierSource.MemberConstant;
                        return;

                    case ClassNode.Member.MemberType.Variable:
                        if (isBase && (!@base.IsMetaType || member.Variable.IsStatic))
                        {
                            identifier.SetDatatype(member.GetDatatype());
                            identifier.Source = member.Variable.IsStatic ? IdentifierNode.IdentifierSource.StaticVariable : IdentifierNode.IdentifierSource.MemberVariable;
                            identifier.VariableSource = member.Variable;
                            member.Variable.Usages += 1;
                            return;
                        }
                        break;

                    case ClassNode.Member.MemberType.Signal:
                        if (isBase && !@base.IsMetaType)
                        {
                            identifier.SetDatatype(member.GetDatatype());
                            identifier.Source = IdentifierNode.IdentifierSource.MemberSignal;
                            identifier.SignalSource = member.Signal;
                            member.Signal.Usages += 1;
                            return;
                        }
                        break;

                    case ClassNode.Member.MemberType.Function:
                        if (isBase && (!@base.IsMetaType || member.Function.IsStatic || isConstructor))
                        {
                            identifier.SetDatatype(MakeCallableType(member.Function.Info));
                            identifier.Source = IdentifierNode.IdentifierSource.MemberFunction;
                            identifier.FunctionSource = member.Function;
                            identifier.FunctionSourceIsStatic = member.Function.IsStatic;
                            return;
                        }
                        break;

                    case ClassNode.Member.MemberType.Class:
                        ReduceIdentifierFromBaseSetClass(identifier, member.GetDatatype());
                        identifier.Source = IdentifierNode.IdentifierSource.MemberClass;
                        return;
                }
            }

            if (isBase)
            {
                isBase = scriptClass.BaseType.ClassType != null;
                if (!isBase && baseOrNull != null)
                {
                    break;
                }
            }
        }

        // Non-GDScript scripts (Godot reads their property, method, signal and constant lists) aren't modeled: the
        // project's scripts are GDScript, and other languages' members are found at run time.

        // Check native members. No need for native class recursion because Node exposes all Object's properties.
        var native = @base.NativeType;

        if (ClassExists(native))
        {
            if (isConstructor)
            {
                name = "_init";
            }

            if (_env.HasProperty(native, name))
            {
                if (_env.GetPropertyInfo(native, name) is { } property)
                {
                    var hasSetter = _env.HasPropertySetter(native, name);
                    var ptype = TypeFromProperty(property, false, identifier);
                    ptype.IsReadOnly = !hasSetter;
                    identifier.SetDatatype(ptype);
                    identifier.Source = IdentifierNode.IdentifierSource.InheritedVariable;
                }
                return;
            }
            if (_env.GetMethodInfo(native, name) is { } methodInfo)
            {
                // Method is callable.
                identifier.SetDatatype(MakeCallableType(methodInfo));
                identifier.Source = IdentifierNode.IdentifierSource.InheritedVariable;
                return;
            }
            if (_env.GetSignal(native, name) is { } signalInfo)
            {
                // Signal is a type too.
                identifier.SetDatatype(MakeSignalType(signalInfo));
                identifier.Source = IdentifierNode.IdentifierSource.InheritedVariable;
                return;
            }
            if (_env.HasEnum(native, name))
            {
                identifier.SetDatatype(MakeNativeEnumType(name, native));
                identifier.Source = IdentifierNode.IdentifierSource.MemberConstant;
                return;
            }

            if (_env.GetIntegerConstant(native, name) is { } intConstant)
            {
                identifier.IsConstant = true;
                identifier.ReducedValue = intConstant;
                identifier.Source = IdentifierNode.IdentifierSource.MemberConstant;

                // Check whether this constant, which exists, belongs to an enum
                var enumName = _env.GetIntegerConstantEnum(native, name);
                if (enumName.Length > 0)
                {
                    identifier.SetDatatype(MakeNativeEnumType(enumName, native, false));
                }
                else
                {
                    identifier.SetDatatype(TypeFromVariant(intConstant, identifier));
                }
            }
        }
    }

    private void ReduceIdentifier(IdentifierNode identifier, bool canBeBuiltin = false)
    {
        // TODO: This is an opportunity to further infer types.

        // Check if we are inside an enum. This allows enum values to access other elements of the same enum.
        if (_currentEnum != null)
        {
            foreach (var element in _currentEnum.Values)
            {
                if (element.Identifier?.Name == identifier.Name)
                {
                    var enumName = _currentEnum.Identifier?.Name ?? UnnamedEnum;
                    var type = MakeClassEnumType(enumName, _parser.CurrentClass!, _parser.ScriptPath, false);
                    if (element.ParentEnum?.Identifier != null)
                    {
                        type.EnumType = element.ParentEnum.Identifier.Name;
                    }
                    identifier.SetDatatype(type);

                    if (element.Resolved)
                    {
                        identifier.IsConstant = true;
                        identifier.ReducedValue = element.Val;
                    }
                    else
                    {
                        PushError("Cannot use another enum element before it was declared.", identifier);
                    }
                    return; // Found anyway.
                }
            }
        }

        var foundSource = false;
        // Check if identifier is local.
        // If that's the case, the declaration already was solved before.
        switch (identifier.Source)
        {
            case IdentifierNode.IdentifierSource.FunctionParameter:
                identifier.SetDatatype(identifier.ParameterSource!.GetDatatype());
                foundSource = true;
                identifier.ParameterSource.Usages++;
                break;
            case IdentifierNode.IdentifierSource.LocalConstant:
                identifier.ConstantSource!.Usages++;
                goto case IdentifierNode.IdentifierSource.MemberConstant;
            case IdentifierNode.IdentifierSource.MemberConstant:
                identifier.SetDatatype(identifier.ConstantSource!.GetDatatype());
                identifier.IsConstant = true;
                // TODO: Constant should have a value on the node itself.
                identifier.ReducedValue = identifier.ConstantSource.Initializer?.ReducedValue ?? Variant.Nil;
                foundSource = true;
                break;
            case IdentifierNode.IdentifierSource.MemberSignal:
                identifier.SignalSource!.Usages++;
                MarkLambdaUseSelf();
                break;
            case IdentifierNode.IdentifierSource.InheritedVariable:
                MarkLambdaUseSelf();
                break;
            case IdentifierNode.IdentifierSource.MemberVariable:
            case IdentifierNode.IdentifierSource.StaticVariable:
            case IdentifierNode.IdentifierSource.LocalVariable:
                if (identifier.Source == IdentifierNode.IdentifierSource.MemberVariable)
                {
                    MarkLambdaUseSelf();
                }
                if (identifier.Source != IdentifierNode.IdentifierSource.StaticVariable)
                {
                    identifier.VariableSource!.Usages++;
                }
                identifier.SetDatatype(identifier.VariableSource!.GetDatatype());
                foundSource = true;
                if (identifier.VariableSource.Assignments == 0 && !(identifier.GetDatatype().IsHardType() && identifier.GetDatatype().TypeKind == DataType.Kind.Builtin))
                {
                    _parser.PushWarning(identifier, GDScriptWarning.Code.UnassignedVariable, identifier.Name);
                }
                break;
            case IdentifierNode.IdentifierSource.LocalIterator:
                identifier.SetDatatype(identifier.BindSource!.GetDatatype());
                foundSource = true;
                identifier.BindSource.Usages++;
                break;
            case IdentifierNode.IdentifierSource.LocalBind:
            {
                var result = identifier.BindSource!.GetDatatype();
                result.IsConstant = true;
                identifier.SetDatatype(result);
                foundSource = true;
                identifier.BindSource.Usages++;
                break;
            }
        }

        if (!foundSource && identifier.Suite != null && identifier.Suite.HasLocal(identifier.Name))
        {
            _parser.PushWarning(identifier, GDScriptWarning.Code.ConfusableLocalUsage, identifier.Name);
        }

        // Not a local, so check members.

        if (!foundSource)
        {
            ReduceIdentifierFromBase(identifier);
            if (identifier.Source != IdentifierNode.IdentifierSource.UndefinedSource || identifier.GetDatatype().IsSet())
            {
                // Found.
                foundSource = true;
            }
        }

        if (foundSource)
        {
            var sourceIsInstanceVariable = identifier.Source is IdentifierNode.IdentifierSource.MemberVariable or IdentifierNode.IdentifierSource.InheritedVariable;
            var sourceIsInstanceFunction = identifier.Source == IdentifierNode.IdentifierSource.MemberFunction && !identifier.FunctionSourceIsStatic;
            var sourceIsSignal = identifier.Source == IdentifierNode.IdentifierSource.MemberSignal;

            if (_staticContext && (sourceIsInstanceVariable || sourceIsInstanceFunction || sourceIsSignal))
            {
                // Get the parent function above any lambda.
                var parentFunction = _parser.CurrentFunction;
                while (parentFunction?.SourceLambda != null)
                {
                    parentFunction = parentFunction.SourceLambda.ParentFunction;
                }

                var sourceType = sourceIsInstanceVariable ? "non-static variable" : sourceIsInstanceFunction ? "non-static function" : "signal";

                if (parentFunction != null)
                {
                    PushError($"Cannot access {sourceType} \"{identifier.Name}\" from the static function \"{parentFunction.Identifier?.Name}()\".", identifier);
                }
                else
                {
                    PushError($"Cannot access {sourceType} \"{identifier.Name}\" from a static variable initializer.", identifier);
                }
            }

            if (_currentLambda != null)
            {
                // If the identifier is a member variable (including the native class properties), member function, or a signal,
                // we consider the lambda to be using `self`, so we keep a reference to the current instance.
                if (sourceIsInstanceVariable || sourceIsInstanceFunction || sourceIsSignal)
                {
                    MarkLambdaUseSelf();
                    return; // No need to capture.
                }

                switch (identifier.Source)
                {
                    case IdentifierNode.IdentifierSource.FunctionParameter:
                    case IdentifierNode.IdentifierSource.LocalVariable:
                    case IdentifierNode.IdentifierSource.LocalIterator:
                    case IdentifierNode.IdentifierSource.LocalBind:
                        break; // Need to capture.
                    default:
                        return; // No need to capture.
                }

                var functionTest = _currentLambda.Function;
                // Make sure we aren't capturing variable in the same lambda.
                // This also add captures for nested lambdas.
                while (functionTest != null && functionTest != identifier.SourceFunction && functionTest.SourceLambda != null && !functionTest.SourceLambda.CapturesIndices.ContainsKey(identifier.Name))
                {
                    functionTest.SourceLambda.CapturesIndices[identifier.Name] = functionTest.SourceLambda.Captures.Count;
                    functionTest.SourceLambda.Captures.Add(identifier);
                    functionTest = functionTest.SourceLambda.ParentFunction;
                }
            }

            return;
        }

        var name = identifier.Name;
        identifier.Source = IdentifierNode.IdentifierSource.UndefinedSource;

        // Not a local or a member, so check globals.

        var builtinType = GDScriptParser.GetBuiltinType(name);
        if (builtinType < VariantType.VariantMax)
        {
            if (canBeBuiltin)
            {
                identifier.SetDatatype(MakeBuiltinMetaType(builtinType));
                return;
            }
            else
            {
                PushError("Builtin type cannot be used as a name on its own.", identifier);
            }
        }

        if (ClassExists(name))
        {
            identifier.Source = IdentifierNode.IdentifierSource.NativeClass;
            identifier.SetDatatype(MakeNativeMetaType(name));
            return;
        }

        if (_env.IsGlobalClass(name))
        {
            identifier.SetDatatype(MakeGlobalClassMetaType(name, identifier));
            return;
        }

        // Try singletons.
        // Do this before globals because this might be a singleton loading another one before it's compiled.
        if (_env.GetAutoload(name) is { IsSingleton: true } autoload)
        {
            // Singleton exists, so it's at least a Node.
            var result = new DataType
            {
                Source = DataType.TypeSource.AnnotatedExplicit,
                TypeKind = DataType.Kind.Native,
                BuiltinType = VariantType.Object,
                NativeType = "Node",
            };
            var resourceType = _env.GetResourceType(autoload.Path);
            var scriptPath = resourceType switch
            {
                "GDScript" => autoload.Path,
                // Godot reads the running scene's node; the IDE reads the scene file's root script.
                "PackedScene" => _env.Project.GetSceneRootScript(autoload.Path) ?? "",
                _ => "",
            };
            if (scriptPath.Length > 0)
            {
                var singleParser = _parser.GetDependedParserFor(scriptPath);
                if (singleParser != null)
                {
                    var err = singleParser.RaiseStatus(GDScriptParserRef.Status.InheritanceSolved);
                    if (err == GodotError.Ok)
                    {
                        result = TypeFromMetatype(singleParser.GetParser().Head!.GetDatatype());
                    }
                }
            }
            result.IsConstant = true;
            identifier.SetDatatype(result);
            return;
        }

        if (_env.IsGlobalConstant(name))
        {
            var enumName = _env.GetGlobalConstantEnum(name);
            long value = _env.GetGlobalConstantValue(name);
            if (enumName.Length > 0)
            {
                identifier.SetDatatype(MakeGlobalEnumType(enumName, "", false));
            }
            else
            {
                identifier.SetDatatype(TypeFromVariant(value, identifier));
            }
            identifier.IsConstant = true;
            identifier.ReducedValue = value;
            return;
        }

        if (_env.HasLanguageConstant(name))
        {
            var constant = GodotApiEnvironment.GetLanguageConstant(name);
            identifier.SetDatatype(TypeFromVariant(constant, identifier));
            identifier.IsConstant = true;
            identifier.ReducedValue = constant;
            return;
        }

        if (_env.IsGlobalEnum(name))
        {
            identifier.SetDatatype(MakeGlobalEnumType(name, "", true));
            if (!canBeBuiltin)
            {
                PushError($"Global enum \"{name}\" cannot be used on its own.", identifier);
            }
            return;
        }

        if (_env.HasUtilityFunction(name) || _env.GDScriptFunctionExists(name))
        {
            identifier.IsConstant = true;
            identifier.ReducedValue = VariantOps.Opaque(VariantType.Callable);
            var methodInfo = _env.GDScriptFunctionExists(name)
                ? _env.GetGDScriptFunctionInfo(name)
                : _env.GetUtilityFunctionInfo(name);
            identifier.SetDatatype(MakeCallableType(methodInfo ?? new MethodInfo { Name = name }));
            return;
        }

        // Allow "Variant" here since it might be used for nested enums.
        if (canBeBuiltin && name == "Variant")
        {
            identifier.SetDatatype(new DataType
            {
                TypeKind = DataType.Kind.Variant,
                Source = DataType.TypeSource.AnnotatedExplicit,
                IsMetaType = true,
                IsPseudoType = true,
            });
            return;
        }

        // Not found.
        PushError($"Identifier \"{name}\" not declared in the current scope.", identifier);
        identifier.SetDatatype(new DataType { TypeKind = DataType.Kind.Variant }); // Just so type is set to something.
    }

    private void ReduceLambda(LambdaNode lambda)
    {
        // Lambda is always a Callable.
        lambda.SetDatatype(new DataType
        {
            Source = DataType.TypeSource.AnnotatedInferred,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = VariantType.Callable,
        });

        if (lambda.Function == null)
        {
            return;
        }

        var previousLambda = _currentLambda;
        _currentLambda = lambda;
        ResolveFunctionSignature(lambda.Function, lambda, true);
        _currentLambda = previousLambda;

        _pendingBodyResolutionLambdas.Add(lambda);
    }

    private void ReduceLiteral(LiteralNode literal)
    {
        literal.ReducedValue = literal.Value;
        literal.IsConstant = true;

        literal.SetDatatype(TypeFromVariant(literal.ReducedValue, literal));
    }

    private void ReducePreload(PreloadNode preload)
    {
        if (preload.Path == null)
        {
            return;
        }

        ReduceExpression(preload.Path);

        if (!preload.Path.IsConstant)
        {
            PushError("Preloaded path must be a constant string.", preload.Path);
            return;
        }

        Variant resource = Variant.Nil;
        if (!VariantOps.CanConvertStrict(preload.Path.ReducedValue.Type, VariantType.String))
        {
            PushError("Preloaded path must be a constant string.", preload.Path);
        }
        else
        {
            preload.ResolvedPath = preload.Path.ReducedValue.ToString();
            // TODO: Save this as script dependency.
            if (GodotString.IsRelativePath(preload.ResolvedPath))
            {
                preload.ResolvedPath = GodotString.PathJoin(GodotString.GetBaseDir(_parser.ScriptPath), preload.ResolvedPath);
            }
            preload.ResolvedPath = GodotString.SimplifyPath(preload.ResolvedPath);
            var resType = _env.ResourceExists(preload.ResolvedPath) ? _env.GetResourceType(preload.ResolvedPath) : "";
            if (resType.Length == 0)
            {
                if (_env.ResourceExists(preload.ResolvedPath))
                {
                    PushError($"Preload file \"{preload.ResolvedPath}\" has no resource loaders (unrecognized file extension).", preload.Path);
                }
                else
                {
                    PushError($"Preload file \"{preload.ResolvedPath}\" does not exist.", preload.Path);
                }
            }
            else
            {
                // Must load GDScript separately to permit cyclic references
                // as ResourceLoader::load() detects and rejects those.
                if (resType == "GDScript")
                {
                    var res = GetDependedShallowScript(preload.ResolvedPath, out var err);
                    preload.Resource = res;
                    resource = ScriptValue(res);
                    if (err != GodotError.Ok)
                    {
                        PushError($"Could not preload resource script \"{preload.ResolvedPath}\".", preload.Path);
                    }
                }
                else
                {
                    var obj = new GodotObject { ClassName = resType, Path = preload.ResolvedPath };
                    preload.Resource = obj;
                    resource = new Variant(VariantType.Object, obj);
                }
            }
        }

        preload.IsConstant = true;
        preload.ReducedValue = resource;
        preload.SetDatatype(TypeFromVariant(preload.ReducedValue, preload));

        // TODO: Not sure if this is necessary anymore.
        // 'type_from_variant()' should call 'resolve_class_inheritance()' which would call 'ensure_cached_external_parser_for_class()'
        // Better safe than sorry.
        EnsureCachedExternalParserForClass(preload.GetDatatype().ClassType, null, "Trying to resolve preload", preload);
    }

    private void ReduceSelf(SelfNode self)
    {
        self.IsConstant = false;
        self.SetDatatype(TypeFromMetatype(_parser.CurrentClass!.GetDatatype()));
        MarkLambdaUseSelf();
    }

    private void ReduceSubscript(SubscriptNode subscript, bool canBePseudoType = false)
    {
        if (subscript.Base == null)
        {
            return;
        }
        if (subscript.Base.Type == NodeType.Identifier)
        {
            ReduceIdentifier((IdentifierNode)subscript.Base, true);
        }
        else if (subscript.Base.Type == NodeType.Subscript)
        {
            ReduceSubscript((SubscriptNode)subscript.Base, true);
        }
        else
        {
            ReduceExpression(subscript.Base);
        }

        var resultType = new DataType();

        if (subscript.IsAttribute)
        {
            if (subscript.Attribute == null)
            {
                return;
            }

            var baseType = subscript.Base.GetDatatype();
            var valid = false;

            // If the base is a metatype, use the analyzer instead.
            if (subscript.Base.IsConstant && !baseType.IsMetaType)
            {
                // GH-92534. If the base is a GDScript, use the analyzer instead.
                var baseIsGDScript = false;
                if (subscript.Base.ReducedValue.Type == VariantType.Object)
                {
                    var gdscript = GDScriptOf(subscript.Base.ReducedValue);
                    if (gdscript != null)
                    {
                        baseIsGDScript = true;
                        // Makes a metatype from a constant GDScript, since `base_type` is not a metatype.
                        var baseTypeMeta = TypeFromVariant(subscript.Base.ReducedValue, subscript);
                        // First try to reduce the attribute from the metatype.
                        ReduceIdentifierFromBase(subscript.Attribute, baseTypeMeta);
                        var attrType = subscript.Attribute.GetDatatype();
                        if (attrType.IsSet())
                        {
                            valid = !attrType.IsPseudoType || canBePseudoType;
                            resultType = attrType;
                            subscript.IsConstant = subscript.Attribute.IsConstant;
                            subscript.ReducedValue = subscript.Attribute.ReducedValue;
                        }
                        if (!valid)
                        {
                            // If unsuccessful, reset and return to the normal route.
                            subscript.Attribute.SetDatatype(new DataType());
                        }
                    }
                }
                if (!baseIsGDScript)
                {
                    // Just try to get it.
                    var value = GetNamed(subscript.Base.ReducedValue, subscript.Attribute.Name, out valid);
                    if (valid)
                    {
                        subscript.IsConstant = true;
                        subscript.ReducedValue = value;
                        resultType = TypeFromVariant(value, subscript);
                    }
                }
            }

            if (valid)
            {
                // Do nothing.
            }
            else if (baseType.IsVariant() || !baseType.IsHardType())
            {
                valid = !baseType.IsPseudoType || canBePseudoType;
                resultType.TypeKind = DataType.Kind.Variant;
                if (baseType.IsVariant() && baseType.IsHardType() && baseType.IsMetaType && baseType.IsPseudoType)
                {
                    // Special case: it may be a global enum with pseudo base (e.g. Variant.Type).
                    var enumName = "";
                    if (subscript.Base.Type == NodeType.Identifier)
                    {
                        enumName = ((IdentifierNode)subscript.Base).Name + EnumSeparator + subscript.Attribute.Name;
                    }
                    if (_env.IsGlobalEnum(enumName))
                    {
                        resultType = MakeGlobalEnumType(enumName, "");
                    }
                    else
                    {
                        valid = false;
                        MarkNodeUnsafe(subscript);
                    }
                }
                else
                {
                    MarkNodeUnsafe(subscript);
                }
            }
            else
            {
                ReduceIdentifierFromBase(subscript.Attribute, baseType);
                var attrType = subscript.Attribute.GetDatatype();
                if (attrType.IsSet())
                {
                    if (baseType.BuiltinType == VariantType.Dictionary && baseType.HasContainerElementTypes())
                    {
                        var keyType = baseType.GetContainerElementTypeOrVariant(0).BuiltinType;
                        valid = keyType is VariantType.Nil or VariantType.String or VariantType.StringName;
                        if (baseType.HasContainerElementType(1))
                        {
                            resultType = baseType.GetContainerElementType(1);
                            resultType.Source = baseType.Source;
                        }
                        else
                        {
                            resultType.BuiltinType = VariantType.Nil;
                            resultType.TypeKind = DataType.Kind.Variant;
                            resultType.Source = DataType.TypeSource.Undetected;
                        }
                    }
                    else
                    {
                        valid = !attrType.IsPseudoType || canBePseudoType;
                        resultType = attrType;
                        subscript.IsConstant = subscript.Attribute.IsConstant;
                        subscript.ReducedValue = subscript.Attribute.ReducedValue;
                    }
                }
                else if (!baseType.IsMetaType || !baseType.IsConstant)
                {
                    valid = baseType.TypeKind != DataType.Kind.Builtin;
                    if (valid)
                    {
                        _parser.PushWarning(subscript, GDScriptWarning.Code.UnsafePropertyAccess, subscript.Attribute.Name, baseType.ToString());
                    }
                    resultType.TypeKind = DataType.Kind.Variant;
                    MarkNodeUnsafe(subscript);
                }
            }

            if (!valid)
            {
                var attrType = subscript.Attribute.GetDatatype();
                if (!canBePseudoType && (attrType.IsPseudoType || resultType.IsPseudoType))
                {
                    PushError($"Type \"{subscript.Attribute.Name}\" in base \"{TypeFromMetatype(baseType)}\" cannot be used on its own.", subscript.Attribute);
                }
                else
                {
                    PushError($"Cannot find member \"{subscript.Attribute.Name}\" in base \"{TypeFromMetatype(baseType)}\".", subscript.Attribute);
                }
                resultType.TypeKind = DataType.Kind.Variant;
            }
        }
        else
        {
            if (subscript.Index == null)
            {
                return;
            }
            ReduceExpression(subscript.Index);

            // The port leaves values it doesn't compute opaque; those are typed like any other expression.
            if (subscript.Base.IsConstant && subscript.Index.IsConstant
                && !VariantOps.IsOpaque(subscript.Base.ReducedValue) && !VariantOps.IsOpaque(subscript.Index.ReducedValue)
                && GetIndexed(subscript.Base.ReducedValue, subscript.Index.ReducedValue, out var indexed) is var value)
            {
                // Just try to get it.
                // TODO: Check if `p_subscript->base->reduced_value` is GDScript.
                if (!indexed)
                {
                    PushError($"Cannot get index \"{VariantOps.ToGodotString(subscript.Index.ReducedValue)}\" from \"{VariantOps.ToGodotString(subscript.Base.ReducedValue)}\".", subscript.Index);
                    resultType.TypeKind = DataType.Kind.Variant;
                }
                else
                {
                    subscript.IsConstant = true;
                    subscript.ReducedValue = value;
                    resultType = TypeFromVariant(value, subscript);
                }
            }
            else
            {
                resultType = ReduceIndexedSubscriptType(subscript);
            }
        }

        subscript.SetDatatype(resultType);

        WarnConfusableTemporaryModification(subscript);
    }

    // The part of reduce_subscript for a `base[index]` that isn't constant.
    private DataType ReduceIndexedSubscriptType(SubscriptNode subscript)
    {
        var resultType = new DataType();
        var baseType = subscript.Base!.GetDatatype();
        var indexType = subscript.Index!.GetDatatype();

        if (baseType.IsVariant())
        {
            resultType.TypeKind = DataType.Kind.Variant;
            MarkNodeUnsafe(subscript);
            return resultType;
        }

        if (baseType.TypeKind == DataType.Kind.Builtin && !indexType.IsVariant())
        {
            // Check if indexing is valid.
            var error = indexType.TypeKind != DataType.Kind.Builtin && baseType.BuiltinType != VariantType.Dictionary;
            if (!error)
            {
                var index = indexType.BuiltinType;
                switch (baseType.BuiltinType)
                {
                    // Expect int or real as index.
                    case VariantType.PackedByteArray:
                    case VariantType.PackedFloat32Array:
                    case VariantType.PackedFloat64Array:
                    case VariantType.PackedInt32Array:
                    case VariantType.PackedInt64Array:
                    case VariantType.PackedStringArray:
                    case VariantType.PackedVector2Array:
                    case VariantType.PackedVector3Array:
                    case VariantType.PackedColorArray:
                    case VariantType.PackedVector4Array:
                    case VariantType.Array:
                    case VariantType.String:
                        error = index != VariantType.Int && index != VariantType.Float;
                        break;
                    // Expect String only.
                    case VariantType.Rect2:
                    case VariantType.Rect2I:
                    case VariantType.Plane:
                    case VariantType.Quaternion:
                    case VariantType.Aabb:
                    case VariantType.Object:
                        error = index != VariantType.String && index != VariantType.StringName;
                        break;
                    // Expect String or number.
                    case VariantType.Basis:
                    case VariantType.Vector2:
                    case VariantType.Vector2I:
                    case VariantType.Vector3:
                    case VariantType.Vector3I:
                    case VariantType.Vector4:
                    case VariantType.Vector4I:
                    case VariantType.Transform2D:
                    case VariantType.Transform3D:
                    case VariantType.Projection:
                        error = index != VariantType.Int && index != VariantType.Float && index != VariantType.String && index != VariantType.StringName;
                        break;
                    // Expect String or int.
                    case VariantType.Color:
                        error = index != VariantType.Int && index != VariantType.String && index != VariantType.StringName;
                        break;
                    // Support depends on if the dictionary has a typed key, otherwise anything is valid.
                    case VariantType.Dictionary:
                        if (baseType.HasContainerElementType(0))
                        {
                            var keyType = baseType.GetContainerElementType(0);
                            if (!keyType.IsVariant() && keyType.IsHardType())
                            {
                                switch (index)
                                {
                                    // Null value will be treated as an empty object, allow.
                                    case VariantType.Nil:
                                        error = keyType.BuiltinType != VariantType.Object;
                                        break;
                                    // Objects are parsed for validity in a similar manner to container types.
                                    case VariantType.Object:
                                        error = keyType.BuiltinType == VariantType.Object ? !keyType.CanReference(indexType, _env) : keyType.BuiltinType != VariantType.Nil;
                                        break;
                                    // String and StringName interchangeable in this context.
                                    case VariantType.String:
                                    case VariantType.StringName:
                                        error = keyType.BuiltinType != VariantType.StringName && keyType.BuiltinType != VariantType.String;
                                        break;
                                    // Ints are valid indices for floats, but not the other way around.
                                    case VariantType.Int:
                                        error = keyType.BuiltinType != VariantType.Int && keyType.BuiltinType != VariantType.Float;
                                        break;
                                    // All other cases require the types to match exactly.
                                    default:
                                        error = keyType.BuiltinType != index;
                                        break;
                                }
                            }
                        }
                        break;
                    // Don't support indexing, but we will check it later.
                    default:
                        break;
                }

                if (error)
                {
                    PushError($"Invalid index type \"{indexType}\" for a base of type \"{baseType}\".", subscript.Index);
                }
            }
        }
        else if (baseType.TypeKind != DataType.Kind.Builtin && !indexType.IsVariant())
        {
            if (indexType.BuiltinType != VariantType.String && indexType.BuiltinType != VariantType.StringName)
            {
                PushError($"Only \"String\" or \"StringName\" can be used as index for type \"{baseType}\", but received \"{indexType}\".", subscript.Index);
            }
        }

        // Check resulting type if possible.
        resultType.BuiltinType = VariantType.Nil;
        resultType.TypeKind = DataType.Kind.Builtin;
        resultType.Source = baseType.IsHardType() ? DataType.TypeSource.AnnotatedInferred : DataType.TypeSource.Inferred;

        if (baseType.TypeKind != DataType.Kind.Builtin)
        {
            baseType.BuiltinType = VariantType.Object;
        }
        switch (baseType.BuiltinType)
        {
            // Can't index at all.
            case VariantType.Rid:
            case VariantType.Bool:
            case VariantType.Callable:
            case VariantType.Float:
            case VariantType.Int:
            case VariantType.Nil:
            case VariantType.NodePath:
            case VariantType.Signal:
            case VariantType.StringName:
                resultType.TypeKind = DataType.Kind.Variant;
                PushError($"Cannot use subscript operator on a base of type \"{baseType}\".", subscript.Base);
                break;
            // Return int.
            case VariantType.PackedByteArray:
            case VariantType.PackedInt32Array:
            case VariantType.PackedInt64Array:
            case VariantType.Vector2I:
            case VariantType.Vector3I:
            case VariantType.Vector4I:
                resultType.BuiltinType = VariantType.Int;
                break;
            // Return float.
            case VariantType.PackedFloat32Array:
            case VariantType.PackedFloat64Array:
            case VariantType.Vector2:
            case VariantType.Vector3:
            case VariantType.Vector4:
            case VariantType.Quaternion:
                resultType.BuiltinType = VariantType.Float;
                break;
            // Return String.
            case VariantType.PackedStringArray:
            case VariantType.String:
                resultType.BuiltinType = VariantType.String;
                break;
            // Return Vector2.
            case VariantType.PackedVector2Array:
            case VariantType.Transform2D:
            case VariantType.Rect2:
                resultType.BuiltinType = VariantType.Vector2;
                break;
            // Return Vector2I.
            case VariantType.Rect2I:
                resultType.BuiltinType = VariantType.Vector2I;
                break;
            // Return Vector3.
            case VariantType.PackedVector3Array:
            case VariantType.Aabb:
            case VariantType.Basis:
                resultType.BuiltinType = VariantType.Vector3;
                break;
            // Return Color.
            case VariantType.PackedColorArray:
                resultType.BuiltinType = VariantType.Color;
                break;
            // Return Vector4.
            case VariantType.PackedVector4Array:
                resultType.BuiltinType = VariantType.Vector4;
                break;
            // Depends on the index.
            case VariantType.Transform3D:
            case VariantType.Projection:
            case VariantType.Plane:
            case VariantType.Color:
            case VariantType.Object:
                resultType.TypeKind = DataType.Kind.Variant;
                resultType.Source = DataType.TypeSource.Undetected;
                break;
            // Can have an element type.
            case VariantType.Array:
                if (baseType.HasContainerElementType(0))
                {
                    resultType = baseType.GetContainerElementType(0);
                    resultType.Source = baseType.Source;
                }
                else
                {
                    resultType.TypeKind = DataType.Kind.Variant;
                    resultType.Source = DataType.TypeSource.Undetected;
                }
                break;
            // Can have two element types, but we only care about the value.
            case VariantType.Dictionary:
                if (baseType.HasContainerElementType(1))
                {
                    resultType = baseType.GetContainerElementType(1);
                    resultType.Source = baseType.Source;
                }
                else
                {
                    resultType.TypeKind = DataType.Kind.Variant;
                    resultType.Source = DataType.TypeSource.Undetected;
                }
                break;
        }
        return resultType;
    }

    private static readonly string[] s_xyzw = ["x", "y", "z", "w"];
    private static readonly string[] s_rgba = ["r", "g", "b", "a"];

    // Variant::get_named() on a constant the port computes: vector and color components, dictionary keys.
    private static Variant GetNamed(Variant value, string name, out bool valid)
    {
        valid = false;
        switch (value.Value)
        {
            case GodotStruct s:
            {
                var names = value.Type switch
                {
                    VariantType.Vector2 or VariantType.Vector2I or VariantType.Vector3 or VariantType.Vector3I
                        or VariantType.Vector4 or VariantType.Vector4I or VariantType.Quaternion => s_xyzw,
                    VariantType.Color => s_rgba,
                    _ => [],
                };
                var index = Array.IndexOf(names, name);
                if (index >= 0 && index < s.Components.Length)
                {
                    valid = true;
                    return ComponentValue(value.Type, s.Components[index]);
                }
                return Variant.Nil;
            }
            case GodotDictionary d when d.TryGetValue(Variant.FromString(name), out var entry):
                valid = true;
                return entry;
            default:
                return Variant.Nil;
        }
    }

    private static Variant ComponentValue(VariantType type, double component) =>
        VariantOps.IsIntegerVector(type) ? (long)component : component;

    // Variant::get() on a constant the port computes: array, string, vector and dictionary elements.
    private static Variant GetIndexed(Variant value, Variant index, out bool valid)
    {
        valid = false;
        long? position = index.Value switch
        {
            long l => l,
            double d => (long)d,
            _ => null,
        };
        switch (value.Value)
        {
            case GodotArray a when position != null:
            {
                var i = position.Value < 0 ? position.Value + a.Items.Count : position.Value;
                if (i >= 0 && i < a.Items.Count)
                {
                    valid = true;
                    return a.Items[(int)i];
                }
                return Variant.Nil;
            }
            case string text when value.Type == VariantType.String && position != null:
            {
                var i = position.Value < 0 ? position.Value + text.Length : position.Value;
                if (i >= 0 && i < text.Length)
                {
                    valid = true;
                    return text.Substring((int)i, 1);
                }
                return Variant.Nil;
            }
            case GodotStruct s when position != null && value.Type is VariantType.Vector2 or VariantType.Vector2I or VariantType.Vector3
                or VariantType.Vector3I or VariantType.Vector4 or VariantType.Vector4I or VariantType.Quaternion or VariantType.Color:
                if (position.Value >= 0 && position.Value < s.Components.Length)
                {
                    valid = true;
                    return ComponentValue(value.Type, s.Components[(int)position.Value]);
                }
                return Variant.Nil;
            case GodotStruct when VariantOps.IsStringLike(index.Type):
                return GetNamed(value, index.ToString(), out valid);
            case GodotDictionary d when d.TryGetValue(index, out var entry):
                valid = true;
                return entry;
            default:
                return Variant.Nil;
        }
    }

    private void ReduceTernaryOp(TernaryOpNode ternaryOp, bool isRoot = false)
    {
        ReduceExpression(ternaryOp.Condition);
        ReduceExpression(ternaryOp.TrueExpr, isRoot);
        ReduceExpression(ternaryOp.FalseExpr, isRoot);

        var result = new DataType();

        if (ternaryOp.Condition is { IsConstant: true } && ternaryOp.TrueExpr is { IsConstant: true } && ternaryOp.FalseExpr is { IsConstant: true })
        {
            ternaryOp.IsConstant = true;
            ternaryOp.ReducedValue = VariantOps.Booleanize(ternaryOp.Condition.ReducedValue) ? ternaryOp.TrueExpr.ReducedValue : ternaryOp.FalseExpr.ReducedValue;
        }

        var trueType = ternaryOp.TrueExpr?.GetDatatype() ?? new DataType { TypeKind = DataType.Kind.Variant };
        var falseType = ternaryOp.FalseExpr?.GetDatatype() ?? new DataType { TypeKind = DataType.Kind.Variant };

        if (trueType.IsVariant() || falseType.IsVariant())
        {
            result.TypeKind = DataType.Kind.Variant;
        }
        else
        {
            result = trueType.Copy();
            if (!IsTypeCompatible(trueType, falseType))
            {
                result = falseType.Copy();
                if (!IsTypeCompatible(falseType, trueType))
                {
                    result.TypeKind = DataType.Kind.Variant;
                    _parser.PushWarning(ternaryOp, GDScriptWarning.Code.IncompatibleTernary);
                }
            }
        }
        result.Source = trueType.IsHardType() && falseType.IsHardType() ? DataType.TypeSource.AnnotatedInferred : DataType.TypeSource.Inferred;

        ternaryOp.SetDatatype(result);
    }

    private void ReduceTypeTest(TypeTestNode typeTest)
    {
        typeTest.SetDatatype(new DataType
        {
            Source = DataType.TypeSource.AnnotatedExplicit,
            TypeKind = DataType.Kind.Builtin,
            BuiltinType = VariantType.Bool,
        });

        if (typeTest.Operand == null || typeTest.TestType == null)
        {
            return;
        }

        ReduceExpression(typeTest.Operand);
        var operandType = typeTest.Operand.GetDatatype();
        var testType = TypeFromMetatype(ResolveDatatype(typeTest.TestType));
        typeTest.TestDatatype = testType.Copy();

        if (!operandType.IsSet() || !testType.IsSet())
        {
            return;
        }

        if (typeTest.Operand.IsConstant)
        {
            typeTest.IsConstant = true;
            typeTest.ReducedValue = false;

            if (!IsTypeCompatibleStrictCollections(testType, operandType))
            {
                PushError($"Expression is of type \"{operandType}\" so it can't be of type \"{testType}\".", typeTest.Operand);
            }
            else if (IsTypeCompatibleStrictCollections(testType, TypeFromVariant(typeTest.Operand.ReducedValue, typeTest.Operand)))
            {
                typeTest.ReducedValue = testType.BuiltinType != VariantType.Object || typeTest.Operand.ReducedValue.Type != VariantType.Nil;
            }

            return;
        }

        if (!IsTypeCompatible(testType, operandType) && !IsTypeCompatible(operandType, testType))
        {
            if (operandType.IsHardType())
            {
                PushError($"Expression is of type \"{operandType}\" so it can't be of type \"{testType}\".", typeTest.Operand);
            }
            else
            {
                DowngradeNodeTypeSource(typeTest.Operand);
            }
        }
    }

    private void ReduceUnaryOp(UnaryOpNode unaryOp)
    {
        ReduceExpression(unaryOp.Operand);

        var result = new DataType();

        if (unaryOp.Operand == null)
        {
            result.TypeKind = DataType.Kind.Variant;
            unaryOp.SetDatatype(result);
            return;
        }

        var operandType = unaryOp.Operand.GetDatatype();

        if (unaryOp.Operand.IsConstant)
        {
            unaryOp.IsConstant = true;
            unaryOp.ReducedValue = VariantOps.Evaluate(unaryOp.VariantOp, unaryOp.Operand.ReducedValue, Variant.Nil, out _);
            result = TypeFromVariant(unaryOp.ReducedValue, unaryOp);
        }

        if (operandType.IsVariant())
        {
            result.TypeKind = DataType.Kind.Variant;
            MarkNodeUnsafe(unaryOp);
        }
        else
        {
            result = GetOperationType(unaryOp.VariantOp, operandType, out var valid, unaryOp);

            if (!valid)
            {
                PushError($"Invalid operand of type \"{operandType}\" for unary operator \"{VariantOps.GetOperatorName(unaryOp.VariantOp)}\".", unaryOp);
            }
        }

        unaryOp.SetDatatype(result);
    }
}
