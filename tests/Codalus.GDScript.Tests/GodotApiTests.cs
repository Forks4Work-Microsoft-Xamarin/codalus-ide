using Codalus.GDScript.Api;

namespace Codalus.GDScript.Tests;

/// <summary>The engine's API compiled from Godot's class reference (<c>eng/godot-api.py</c>, ADR 0121).</summary>
public sealed class GodotApiTests
{
    private static GodotApi Api => GodotApi.Load();

    [Fact]
    public void It_is_Godot_4_8()
    {
        Assert.Equal("4.8-stable", Api.Tag);
        Assert.Equal("4.8.stable", Api.Version);
        Assert.Same(Api, GodotApi.Load());
    }

    [Fact]
    public void Node2D_inherits_Node()
    {
        ClassInfo node2D = Api.Find("Node2D")!;

        Assert.Equal(ClassKind.Object, node2D.Kind);
        Assert.Equal("CanvasItem", node2D.Inherits);
        Assert.True(node2D.IsSubclassOf("Node"));
        Assert.True(Api.IsSubclassOf("Node2D", "Object"));
        Assert.False(Api.IsSubclassOf("Node", "Node2D"));
        Assert.Equal(["Node2D", "CanvasItem", "Node", "Object"], node2D.SelfAndBases().Select(c => c.Name));
    }

    [Fact]
    public void Node_get_node_returns_a_Node_and_takes_a_NodePath()
    {
        ApiMethod getNode = Api.FindMethod("Node2D", "get_node")!;

        Assert.Equal("Node", getNode.DeclaringClass!.Name);
        Assert.Equal("Node", getNode.ReturnType.Name);
        ApiParameter path = Assert.Single(getNode.Parameters);
        Assert.Equal("path", path.Name);
        Assert.Equal("NodePath", path.Type.Name);
        Assert.True(getNode.IsConst);
        Assert.False(string.IsNullOrEmpty(getNode.Description));
    }

    [Fact]
    public void Members_are_found_through_inheritance_with_their_types()
    {
        ApiProperty processMode = Api.FindProperty("Sprite2D", "process_mode")!;
        Assert.Equal(ApiTypeKind.Enum, processMode.Type.Kind);
        Assert.Equal("Node.ProcessMode", processMode.Type.EnumName);
        ApiEnumeration mode = Api.FindEnumByName(processMode.Type.EnumName!)!;
        Assert.Contains(mode.Values, v => v.Name == "PROCESS_MODE_INHERIT");
        Assert.Same(mode, Api.FindConstant("Sprite2D", "PROCESS_MODE_ALWAYS")!.Enum);

        Assert.Equal("Node", Api.FindSignal("Sprite2D", "ready")!.DeclaringClass!.Name);
        Assert.True(Api.FindMethod("Node", "_ready")!.IsVirtual);
        Assert.Equal(ApiTypeKind.TypedArray, Api.FindMethod("Node", "get_children")!.ReturnType.Kind);
        Assert.Equal("Node", Api.FindMethod("Node", "get_children")!.ReturnType.ElementType!.Name);
        Assert.Equal("Error", Api.FindMethod("Object", "connect")!.ReturnType.EnumName);
        Assert.True(Api.FindEnumByName("Error") is { DeclaringClass.Kind: ClassKind.Global });
    }

    [Fact]
    public void Vector2_is_a_built_in_type_with_operators_and_constructors()
    {
        ClassInfo vector2 = Api.Find("Vector2")!;

        Assert.True(vector2.IsBuiltIn);
        Assert.Null(vector2.Base);
        Assert.Equal("Vector2", vector2.FindOperator("+", "Vector2")!.ReturnType.Name);
        Assert.Equal("Vector2", vector2.FindOperator("*", "float")!.ReturnType.Name);
        Assert.Equal("Vector2", vector2.FindOperator("unary-", null)!.ReturnType.Name);
        Assert.Null(vector2.FindOperator("+", "String"));
        Assert.Contains(vector2.Constructors, c => c.Parameters.Count == 2 && c.Parameters[0].Type.Name == "float");
        Assert.Equal("float", vector2.GetProperty("x")!.Type.Name);
        Assert.Equal("Vector2.Axis", vector2.GetEnum("Axis")!.QualifiedName);
        Assert.Contains(Api.BuiltInTypes, c => c.Name == "PackedStringArray");
        Assert.Contains(Api.BuiltInTypes, c => c.Name == "int");
        Assert.DoesNotContain(Api.BuiltInTypes, c => c.Name is "Object" or "Variant" or "@GlobalScope");
    }

    [Fact]
    public void Input_is_a_singleton()
    {
        Assert.True(Api.Find("Input")!.IsSingleton);
        Assert.Same(Api.Find("Input"), Api.FindSingleton("Input"));
        Assert.Contains(Api.Singletons, c => c.Name == "Engine");
        Assert.False(Api.Find("Node")!.IsSingleton);
        Assert.Null(Api.FindSingleton("Node"));
    }

    [Fact]
    public void GDScript_has_preload_and_the_export_annotation()
    {
        ApiMethod preload = Api.FindGlobalFunction("preload")!;
        Assert.Same(Api.GDScript, preload.DeclaringClass);
        Assert.Equal("Resource", preload.ReturnType.Name);

        ApiAnnotation export = Api.FindAnnotation("@export")!;
        Assert.Same(export, Api.FindAnnotation("export"));
        Assert.Empty(export.Parameters);
        Assert.True(Api.FindAnnotation("@export_range")!.IsVararg);

        Assert.Same(Api.GlobalScope, Api.FindGlobalFunction("print")!.DeclaringClass);
        Assert.True(Api.FindGlobalFunction("print")!.IsVararg);
        Assert.Equal("3.14159265358979", Api.FindGlobalConstant("PI")!.Value);
        Assert.Equal(0, Api.FindGlobalConstant("OK")!.IntegerValue);
    }

    [Fact]
    public void String_has_length()
    {
        ClassInfo text = Api.Find("String")!;
        ApiMethod length = text.GetMethod("length")!;

        Assert.True(text.IsBuiltIn);
        Assert.Equal("int", length.ReturnType.Name);
        Assert.Empty(length.Parameters);
    }

    [Fact]
    public void Descriptions_are_one_sentence_of_Markdown()
    {
        string description = Api.Find("Node2D")!.GetMethod("look_at")!.Description!;

        Assert.EndsWith(".", description, StringComparison.Ordinal);
        Assert.Contains("`point`", description, StringComparison.Ordinal);
        Assert.DoesNotContain("[param", description, StringComparison.Ordinal);
        Assert.All(Api.Classes, c => Assert.DoesNotContain("[code]", c.Description ?? "", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("int", ApiTypeKind.Plain, "int", null)]
    [InlineData("void", ApiTypeKind.Void, "void", null)]
    [InlineData("Array[Node]", ApiTypeKind.TypedArray, "Array", null)]
    [InlineData("Dictionary[String, Array[int]]", ApiTypeKind.TypedDictionary, "Dictionary", null)]
    [InlineData("enum::Node.ProcessMode", ApiTypeKind.Enum, "int", "Node.ProcessMode")]
    [InlineData("bitfield::KeyModifierMask", ApiTypeKind.Bitfield, "int", "KeyModifierMask")]
    public void Types_are_read_as_the_file_writes_them(string text, ApiTypeKind kind, string name, string? enumName)
    {
        ApiType type = ApiType.Parse(text);

        Assert.Equal(kind, type.Kind);
        Assert.Equal(name, type.Name);
        Assert.Equal(enumName, type.EnumName);
        if (kind == ApiTypeKind.TypedDictionary)
        {
            Assert.Equal("String", type.KeyType!.Name);
            Assert.Equal("int", type.ElementType!.ElementType!.Name);
        }
    }
}
