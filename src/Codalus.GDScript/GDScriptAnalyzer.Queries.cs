namespace Codalus.GDScript;

// Types of engine members, for GDScriptAnalysis's member lists: the same types the analyzer gives them.
public sealed partial class GDScriptAnalyzer
{
    internal DataType TypeOfProperty(PropertyInfo property, bool isReadOnly)
    {
        // A class the API doesn't have is a Variant, without the error the analyzer reports for it.
        var className = property.ClassName.Length == 0 ? "Object" : property.ClassName;
        if (property.Type == VariantType.Object && !_env.IsGlobalClass(className) && !ClassExists(className))
        {
            return new DataType { Source = DataType.TypeSource.AnnotatedExplicit, TypeKind = DataType.Kind.Variant, BuiltinType = VariantType.Object, IsReadOnly = isReadOnly };
        }
        var type = TypeFromProperty(property, false, null);
        type.IsReadOnly = isReadOnly;
        return type;
    }

    internal static DataType TypeOfMethod(MethodInfo method) => MakeCallableType(method);

    internal static DataType TypeOfSignal(MethodInfo signal) => MakeSignalType(signal);

    internal DataType TypeOfNativeEnum(string enumName, string nativeClass, bool meta) => MakeNativeEnumType(enumName, nativeClass, meta);

    internal DataType TypeOfBuiltinEnum(string enumName, VariantType builtinType) => MakeBuiltinEnumType(enumName, builtinType, true);

    internal DataType TypeOfConstant(Variant value) => TypeFromVariant(value, null);
}
