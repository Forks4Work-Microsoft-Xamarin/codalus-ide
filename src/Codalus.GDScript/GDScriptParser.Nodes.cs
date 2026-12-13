// Ported from Godot Engine's modules/gdscript/gdscript_parser.h and gdscript_parser.cpp (the parser's nodes), tag
// 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// Godot's unions (a member's node, an identifier's source, a subscript's index or attribute, a property's setter or
// setter name...) share one field here, read through typed properties. Every node also keeps its UTF-16 offsets.
// The documentation comments (doc_data) Godot fills in editor builds are kept. Runtime-only fields stay as data
// (rpc_config, default_arg_values, a preload's resource) for the analyzer and compiler ports.

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptParser::Node::Type</c>.</summary>
public enum NodeType
{
    None,
    Annotation,
    Array,
    Assert,
    Assignment,
    Await,
    BinaryOperator,
    Break,
    Breakpoint,
    Call,
    Cast,
    Class,
    Constant,
    Continue,
    Dictionary,
    Enum,
    For,
    Function,
    GetNode,
    Identifier,
    If,
    Lambda,
    Literal,
    Match,
    MatchBranch,
    Parameter,
    Pass,
    Pattern,
    Preload,
    Return,
    Self,
    Signal,
    Subscript,
    Suite,
    TernaryOperator,
    Type,
    TypeTest,
    UnaryOperator,
    Variable,
    While,
}

/// <summary>Godot's <c>GDScriptParser::Node</c>.</summary>
public abstract class Node
{
    public NodeType Type = NodeType.None;

    // Negative values indicate a node which was used for sentence level recovery.
    public int StartLine = -1;
    public int StartColumn = -1;
    public int EndLine = -1;
    public int EndColumn = -1;

    /// <summary>The node's start, as a 0-based UTF-16 offset into the source (not in Godot); -1 like the lines.</summary>
    public int StartOffset = -1;

    /// <summary>The node's end (exclusive), as a 0-based UTF-16 offset into the source (not in Godot).</summary>
    public int EndOffset = -1;

    public Node? Next;
    public List<AnnotationNode> Annotations = [];

    public DataType Datatype = new();

    public virtual DataType GetDatatype() => Datatype.Copy();

    public virtual void SetDatatype(DataType datatype) => Datatype = datatype.Copy();

    public virtual bool IsExpression() => false;
}

/// <summary>Godot's <c>GDScriptParser::ExpressionNode</c>: base type for all expression kinds.</summary>
public abstract class ExpressionNode : Node
{
    public bool Reduced;
    public bool IsConstant;
    public Variant ReducedValue;

    public override bool IsExpression() => true;
}

/// <summary>Godot's <c>GDScriptParser::AnnotationInfo</c>: an annotation's targets, arguments and action.</summary>
public sealed class AnnotationInfo
{
    [Flags]
    public enum TargetKind : uint
    {
        None = 0,
        Script = 1 << 0,
        Class = 1 << 1,
        Variable = 1 << 2,
        Constant = 1 << 3,
        Signal = 1 << 4,
        Function = 1 << 5,
        Statement = 1 << 6,
        Standalone = 1 << 7,
        ClassLevel = Class | Variable | Constant | Signal | Function,
    }

    public TargetKind Target = TargetKind.None; // Flags.
    public required Func<GDScriptParser, AnnotationNode, Node?, ClassNode?, bool> Apply;
    public MethodInfo Info = new();
}

public sealed class AnnotationNode : Node
{
    public string Name = "";
    public List<ExpressionNode> Arguments = [];
    public List<Variant> ResolvedArguments = [];

    /// <summary>Information of the annotation. Might be null for unknown annotations.</summary>
    public AnnotationInfo? Info;
    public PropertyInfo ExportInfo = new();
    public bool IsResolved;
    public bool IsApplied;

    public AnnotationNode()
    {
        Type = NodeType.Annotation;
    }

    public bool Apply(GDScriptParser parser, Node? target, ClassNode? @class)
    {
        if (IsApplied)
        {
            return true;
        }
        IsApplied = true;
        return GDScriptParser.ValidAnnotations[Name].Apply(parser, this, target, @class);
    }

    public bool AppliesTo(AnnotationInfo.TargetKind targetKinds) => Info != null && (Info.Target & targetKinds) != 0;
}

public sealed class ArrayNode : ExpressionNode
{
    public List<ExpressionNode> Elements = [];

    public ArrayNode()
    {
        Type = NodeType.Array;
    }
}

public sealed class AssertNode : Node
{
    public ExpressionNode? Condition;
    public ExpressionNode? Message;

    public AssertNode()
    {
        Type = NodeType.Assert;
    }
}

/// <summary>Godot's <c>GDScriptParser::AssignableNode</c>.</summary>
public abstract class AssignableNode : Node
{
    public IdentifierNode? Identifier;
    public ExpressionNode? Initializer;
    public TypeNode? DatatypeSpecifier;
    public bool InferDatatype;
    public bool UseConversionAssign;
    public int Usages;
}

public sealed class AssignmentNode : ExpressionNode
{
    // Assignment is not really an expression but it's easier to parse as if it were.
    public enum Operation
    {
        None,
        Addition,
        Subtraction,
        Multiplication,
        Division,
        Modulo,
        Power,
        BitShiftLeft,
        BitShiftRight,
        BitAnd,
        BitOr,
        BitXor,
    }

    public Operation AssignmentOperation = Operation.None;
    public VariantOperator VariantOp = VariantOperator.Max;
    public ExpressionNode? Assignee;
    public ExpressionNode? AssignedValue;
    public bool UseConversionAssign;

    public AssignmentNode()
    {
        Type = NodeType.Assignment;
    }
}

public sealed class AwaitNode : ExpressionNode
{
    public ExpressionNode? ToAwait;

    public AwaitNode()
    {
        Type = NodeType.Await;
    }
}

public sealed class BinaryOpNode : ExpressionNode
{
    public enum OpType
    {
        Addition,
        Subtraction,
        Multiplication,
        Division,
        Modulo,
        Power,
        BitLeftShift,
        BitRightShift,
        BitAnd,
        BitOr,
        BitXor,
        LogicAnd,
        LogicOr,
        ContentTest,
        CompEqual,
        CompNotEqual,
        CompLess,
        CompLessEqual,
        CompGreater,
        CompGreaterEqual,
    }

    public OpType Operation = OpType.Addition;
    public VariantOperator VariantOp = VariantOperator.Max;
    public ExpressionNode? LeftOperand;
    public ExpressionNode? RightOperand;

    public BinaryOpNode()
    {
        Type = NodeType.BinaryOperator;
    }
}

public sealed class BreakNode : Node
{
    public BreakNode()
    {
        Type = NodeType.Break;
    }
}

public sealed class BreakpointNode : Node
{
    public BreakpointNode()
    {
        Type = NodeType.Breakpoint;
    }
}

public sealed class CallNode : ExpressionNode
{
    public ExpressionNode? Callee;
    public List<ExpressionNode> Arguments = [];
    public string FunctionName = "";
    public bool IsSuper;
    public bool IsStatic;

    public CallNode()
    {
        Type = NodeType.Call;
    }

    public NodeType GetCalleeType() => Callee?.Type ?? NodeType.None;
}

public sealed class CastNode : ExpressionNode
{
    public ExpressionNode? Operand;
    public TypeNode? CastType;

    public CastNode()
    {
        Type = NodeType.Cast;
    }
}

public sealed class EnumNode : Node
{
    /// <summary>Godot's <c>EnumNode::Value</c> (a value type in Godot: cloned where Godot copies it).</summary>
    public sealed class Value
    {
        public IdentifierNode? Identifier;
        public ExpressionNode? CustomValue;
        public EnumNode? ParentEnum;
        public int Index = -1;
        public bool Resolved;
        public long Val;
        public int Line;
        public int StartColumn;
        public int EndColumn;
        public MemberDocData DocData = new();

        public Value Clone() => (Value)MemberwiseClone();
    }

    public IdentifierNode? Identifier;
    public List<Value> Values = [];
    public Variant Dictionary;
    public MemberDocData DocData = new();

    public EnumNode()
    {
        Type = NodeType.Enum;
    }
}

public sealed class ClassNode : Node
{
    /// <summary>Godot's <c>ClassNode::Member</c>.</summary>
    public sealed class Member
    {
        public enum MemberType
        {
            Undefined,
            Class,
            Constant,
            Function,
            Signal,
            Variable,
            Enum,
            EnumValue, // For unnamed enums.
            Group, // For member grouping.
        }

        public MemberType Type = MemberType.Undefined;

        // Godot's union of m_class, constant, function, signal, variable, m_enum and annotation.
        private readonly Node? _node;

        public EnumNode.Value EnumValue = new();

        public Member()
        {
        }

        public Member(ClassNode @class)
        {
            Type = MemberType.Class;
            _node = @class;
        }

        public Member(ConstantNode constant)
        {
            Type = MemberType.Constant;
            _node = constant;
        }

        public Member(VariableNode variable)
        {
            Type = MemberType.Variable;
            _node = variable;
        }

        public Member(SignalNode signal)
        {
            Type = MemberType.Signal;
            _node = signal;
        }

        public Member(FunctionNode function)
        {
            Type = MemberType.Function;
            _node = function;
        }

        public Member(EnumNode @enum)
        {
            Type = MemberType.Enum;
            _node = @enum;
        }

        public Member(EnumNode.Value enumValue)
        {
            Type = MemberType.EnumValue;
            EnumValue = enumValue.Clone();
        }

        public Member(AnnotationNode annotation)
        {
            Type = MemberType.Group;
            _node = annotation;
        }

        public ClassNode MClass => (ClassNode)_node!;

        public ConstantNode Constant => (ConstantNode)_node!;

        public FunctionNode Function => (FunctionNode)_node!;

        public SignalNode Signal => (SignalNode)_node!;

        public VariableNode Variable => (VariableNode)_node!;

        public EnumNode MEnum => (EnumNode)_node!;

        public AnnotationNode Annotation => (AnnotationNode)_node!;

        public string GetName() => Type switch
        {
            MemberType.Undefined => "<undefined member>",
            // All class-type members have an id.
            MemberType.Class => MClass.Identifier!.Name,
            MemberType.Constant => Constant.Identifier!.Name,
            MemberType.Function => Function.Identifier!.Name,
            MemberType.Signal => Signal.Identifier!.Name,
            MemberType.Variable => Variable.Identifier!.Name,
            // All enum-type members have an id.
            MemberType.Enum => MEnum.Identifier!.Name,
            MemberType.EnumValue => EnumValue.Identifier!.Name,
            MemberType.Group => Annotation.ExportInfo.Name,
            _ => "",
        };

        public string GetTypeName() => Type switch
        {
            MemberType.Undefined => "???",
            MemberType.Class => "class",
            MemberType.Constant => "constant",
            MemberType.Function => "function",
            MemberType.Signal => "signal",
            MemberType.Variable => "variable",
            MemberType.Enum => "enum",
            MemberType.EnumValue => "enum value",
            MemberType.Group => "group",
            _ => "",
        };

        public int GetLine() => Type switch
        {
            MemberType.EnumValue => EnumValue.Line,
            MemberType.Undefined => -1, // Godot: "Reaching undefined member type."
            _ => _node!.StartLine,
        };

        public DataType GetDatatype() => Type switch
        {
            MemberType.EnumValue => EnumValue.Identifier!.GetDatatype(),
            MemberType.Group or MemberType.Undefined => new DataType(),
            _ => _node!.GetDatatype(),
        };

        public Node? GetSourceNode() => Type switch
        {
            MemberType.EnumValue => EnumValue.Identifier,
            MemberType.Undefined => null,
            _ => _node,
        };
    }

    public IdentifierNode? Identifier;
    public string IconPath = "";
    public string SimplifiedIconPath = "";
    public List<Member> Members = [];
    public Dictionary<string, int> MembersIndices = new(StringComparer.Ordinal);
    public ClassNode? Outer;
    public bool ExtendsUsed;
    public bool OnreadyUsed;
    public bool IsAbstract;
    public bool HasStaticData;
    public bool AnnotatedStaticUnload;
    public string ExtendsPath = "";
    public List<IdentifierNode> Extends = []; // List for indexing: extends A.B.C
    public DataType BaseType = new();
    public string Fqcn = ""; // Fully-qualified class name. Identifies uniquely any class in the project.

    // Range for a class's "extends <CLASS_NAME>" line.
    // Used as range for some warnings/errors.
    public int ExtendsStartLine = -1;
    public int ExtendsStartColumn = -1;
    public int ExtendsEndLine = -1;
    public int ExtendsEndColumn = -1;
    public int ExtendsStartOffset = -1;
    public int ExtendsEndOffset = -1;

    public ClassDocData DocData = new();

    public bool ResolvedInterface;
    public bool ResolvedBody;

    public ClassNode()
    {
        Type = NodeType.Class;
    }

    // EnumValue docs are parsed after itself, so we need a method to add/modify the doc property later.
    public void SetEnumValueDocData(string name, MemberDocData docData)
    {
        if (MembersIndices.TryGetValue(name, out var index) && index < Members.Count)
        {
            Members[index].EnumValue.DocData = docData;
        }
    }

    public string GetGlobalName() => Outer == null && Identifier != null ? Identifier.Name : "";

    public Member GetMember(string name) => Members[MembersIndices[name]];

    public bool HasMember(string name) => MembersIndices.ContainsKey(name);

    public bool HasFunction(string name) => HasMember(name) && Members[MembersIndices[name]].Type == Member.MemberType.Function;

    public void AddMember(ClassNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(ConstantNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(FunctionNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(SignalNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(VariableNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(EnumNode member) => AddMember(member.Identifier!.Name, new Member(member));

    public void AddMember(EnumNode.Value enumValue) => AddMember(enumValue.Identifier!.Name, new Member(enumValue));

    public void AddMemberGroup(AnnotationNode annotationNode)
    {
        // Avoid name conflict. See GH-78252.
        var name = $"@group_{Members.Count}_{annotationNode.ExportInfo.Name}";
        AddMember(name, new Member(annotationNode));
    }

    private void AddMember(string name, Member member)
    {
        MembersIndices[name] = Members.Count;
        Members.Add(member);
    }
}

public sealed class ConstantNode : AssignableNode
{
    public MemberDocData DocData = new();

    public ConstantNode()
    {
        Type = NodeType.Constant;
    }
}

public sealed class ContinueNode : Node
{
    public ContinueNode()
    {
        Type = NodeType.Continue;
    }
}

public sealed class DictionaryNode : ExpressionNode
{
    public sealed record Pair(ExpressionNode Key, ExpressionNode Value);

    public enum Style
    {
        LuaTable,
        PythonDict,
    }

    public List<Pair> Elements = [];
    public Style DictionaryStyle = Style.PythonDict;

    public DictionaryNode()
    {
        Type = NodeType.Dictionary;
    }
}

public sealed class ForNode : Node
{
    public IdentifierNode? Variable;
    public TypeNode? DatatypeSpecifier;
    public bool UseConversionAssign;
    public ExpressionNode? List;
    public SuiteNode? Loop;

    public ForNode()
    {
        Type = NodeType.For;
    }
}

public sealed class FunctionNode : Node
{
    public IdentifierNode? Identifier;
    public List<ParameterNode> Parameters = [];
    public Dictionary<string, int> ParametersIndices = new(StringComparer.Ordinal);
    public ParameterNode? RestParameter;
    public TypeNode? ReturnType;
    public SuiteNode? Body;
    public bool IsAbstract;
    public bool IsStatic; // For lambdas it's determined in the analyzer.
    public bool IsCoroutine;
    public Variant RpcConfig;
    public MethodInfo Info = new();
    public LambdaNode? SourceLambda;
    public List<Variant> DefaultArgValues = [];

    public int HeaderEndLine;
    public int HeaderEndColumn;
    public int HeaderEndOffset;
    public MemberDocData DocData = new();
    public int MinLocalDocLine;
    public string Signature = ""; // For autocompletion.

    public bool ResolvedSignature;
    public bool ResolvedBody;

    public FunctionNode()
    {
        Type = NodeType.Function;
    }

    public bool IsVararg() => RestParameter != null;
}

public sealed class GetNodeNode : ExpressionNode
{
    public string FullPath = "";
    public bool UseDollar = true;

    public GetNodeNode()
    {
        Type = NodeType.GetNode;
    }
}

public sealed class IdentifierNode : ExpressionNode
{
    public enum IdentifierSource
    {
        UndefinedSource,
        FunctionParameter,
        LocalVariable,
        LocalConstant,
        LocalIterator, // `for` loop iterator.
        LocalBind, // Pattern bind.
        MemberVariable,
        MemberConstant,
        MemberFunction,
        MemberSignal,
        MemberClass,
        InheritedVariable,
        StaticVariable,
        NativeClass,
    }

    public string Name = "";
    public SuiteNode? Suite; // The block in which the identifier is used.
    public IdentifierSource Source = IdentifierSource.UndefinedSource;

    // Godot's union of parameter_source, bind_source, variable_source, constant_source, signal_source and
    // function_source.
    private Node? _source;

    public bool FunctionSourceIsStatic; // For non-GDScript scripts.

    public FunctionNode? SourceFunction; // TODO: Rename to disambiguate `function_source`.

    public int Usages; // Useful for binds/iterator variable.

    public IdentifierNode()
    {
        Type = NodeType.Identifier;
    }

    public ParameterNode? ParameterSource { get => _source as ParameterNode; set => _source = value; }

    public IdentifierNode? BindSource { get => _source as IdentifierNode; set => _source = value; }

    public VariableNode? VariableSource { get => _source as VariableNode; set => _source = value; }

    public ConstantNode? ConstantSource { get => _source as ConstantNode; set => _source = value; }

    public SignalNode? SignalSource { get => _source as SignalNode; set => _source = value; }

    public FunctionNode? FunctionSource { get => _source as FunctionNode; set => _source = value; }
}

public sealed class IfNode : Node
{
    public ExpressionNode? Condition;
    public SuiteNode? TrueBlock;
    public SuiteNode? FalseBlock;

    public IfNode()
    {
        Type = NodeType.If;
    }
}

public sealed class LambdaNode : ExpressionNode
{
    public FunctionNode? Function;
    public FunctionNode? ParentFunction;
    public LambdaNode? ParentLambda;
    public List<IdentifierNode> Captures = [];
    public Dictionary<string, int> CapturesIndices = new(StringComparer.Ordinal);
    public bool UseSelf;

    public LambdaNode()
    {
        Type = NodeType.Lambda;
    }

    public bool HasName() => Function?.Identifier != null;
}

public sealed class LiteralNode : ExpressionNode
{
    public Variant Value;

    public LiteralNode()
    {
        Type = NodeType.Literal;
    }
}

public sealed class MatchNode : Node
{
    public ExpressionNode? Test;
    public List<MatchBranchNode> Branches = [];

    public MatchNode()
    {
        Type = NodeType.Match;
    }
}

public sealed class MatchBranchNode : Node
{
    public List<PatternNode> Patterns = [];
    public SuiteNode? Block;
    public bool HasWildcard;
    public SuiteNode? GuardBody;

    public MatchBranchNode()
    {
        Type = NodeType.MatchBranch;
    }
}

public sealed class ParameterNode : AssignableNode
{
    public ParameterNode()
    {
        Type = NodeType.Parameter;
    }
}

public sealed class PassNode : Node
{
    public PassNode()
    {
        Type = NodeType.Pass;
    }
}

public sealed class PatternNode : Node
{
    public enum PatternType
    {
        Literal,
        Expression,
        Bind,
        Array,
        Dictionary,
        Rest,
        Wildcard,
    }

    public sealed record Pair(ExpressionNode? Key, PatternNode? ValuePattern);

    public PatternType Pattern = PatternType.Literal;

    // Godot's union of literal, bind and expression.
    private ExpressionNode? _expression;

    public List<PatternNode> Array = [];
    public bool RestUsed; // For array/dict patterns.
    public List<Pair> Dictionary = [];
    public OrderedDictionary<string, IdentifierNode> Binds = new(StringComparer.Ordinal);

    public PatternNode()
    {
        Type = NodeType.Pattern;
    }

    public LiteralNode? Literal { get => _expression as LiteralNode; set => _expression = value; }

    public IdentifierNode? Bind { get => _expression as IdentifierNode; set => _expression = value; }

    public ExpressionNode? Expression { get => _expression; set => _expression = value; }

    public bool HasBind(string name) => Binds.ContainsKey(name);

    public IdentifierNode GetBind(string name) => Binds[name];
}

public sealed class PreloadNode : ExpressionNode
{
    public ExpressionNode? Path;
    public string ResolvedPath = "";

    /// <summary>Godot's loaded <c>Ref&lt;Resource&gt;</c>, set by the analyzer.</summary>
    public object? Resource;

    public PreloadNode()
    {
        Type = NodeType.Preload;
    }
}

public sealed class ReturnNode : Node
{
    public ExpressionNode? ReturnValue;
    public bool VoidReturn;
    public bool UseConversion;

    public ReturnNode()
    {
        Type = NodeType.Return;
    }
}

public sealed class SelfNode : ExpressionNode
{
    public ClassNode? CurrentClass;

    public SelfNode()
    {
        Type = NodeType.Self;
    }
}

public sealed class SignalNode : Node
{
    public IdentifierNode? Identifier;
    public List<ParameterNode> Parameters = [];
    public Dictionary<string, int> ParametersIndices = new(StringComparer.Ordinal);
    public MethodInfo MethodInfo = new();
    public MemberDocData DocData = new();

    public int Usages;

    public SignalNode()
    {
        Type = NodeType.Signal;
    }
}

public sealed class SubscriptNode : ExpressionNode
{
    public ExpressionNode? Base;

    // Godot's union of index and attribute.
    private ExpressionNode? _indexOrAttribute;

    public bool IsAttribute;

    public SubscriptNode()
    {
        Type = NodeType.Subscript;
    }

    public ExpressionNode? Index { get => _indexOrAttribute; set => _indexOrAttribute = value; }

    public IdentifierNode? Attribute { get => _indexOrAttribute as IdentifierNode; set => _indexOrAttribute = value; }
}

public sealed class SuiteNode : Node
{
    /// <summary>Godot's <c>SuiteNode::Local</c>.</summary>
    public sealed class Local
    {
        public enum LocalType
        {
            Undefined,
            Constant,
            Variable,
            Parameter,
            ForVariable,
            PatternBind,
        }

        public LocalType Type = LocalType.Undefined;

        // Godot's union of constant, variable, parameter and bind.
        private readonly Node? _node;

        public string Name = "";
        public FunctionNode? SourceFunction;

        public int StartLine;
        public int StartColumn;
        public int EndLine;
        public int EndColumn;

        public Local()
        {
        }

        public Local(ConstantNode constant, FunctionNode? sourceFunction)
            : this(LocalType.Constant, constant, constant.Identifier!.Name, sourceFunction)
        {
        }

        public Local(VariableNode variable, FunctionNode? sourceFunction)
            : this(LocalType.Variable, variable, variable.Identifier!.Name, sourceFunction)
        {
        }

        public Local(ParameterNode parameter, FunctionNode? sourceFunction)
            : this(LocalType.Parameter, parameter, parameter.Identifier!.Name, sourceFunction)
        {
        }

        public Local(IdentifierNode identifier, FunctionNode? sourceFunction)
            : this(LocalType.ForVariable, identifier, identifier.Name, sourceFunction)
        {
        }

        private Local(LocalType type, Node node, string name, FunctionNode? sourceFunction)
        {
            Type = type;
            _node = node;
            Name = name;
            SourceFunction = sourceFunction;

            StartLine = node.StartLine;
            EndLine = node.EndLine;
            StartColumn = node.StartColumn;
            EndColumn = node.EndColumn;
        }

        public ConstantNode? Constant => _node as ConstantNode;

        public VariableNode? Variable => _node as VariableNode;

        public ParameterNode? Parameter => _node as ParameterNode;

        public IdentifierNode? Bind => _node as IdentifierNode;

        public DataType GetDatatype() => Type == LocalType.Undefined || _node == null ? new DataType() : _node.GetDatatype();

        public string GetName() => Type switch
        {
            LocalType.Parameter => "parameter",
            LocalType.Constant => "constant",
            LocalType.Variable => "variable",
            LocalType.ForVariable => "for loop iterator",
            LocalType.PatternBind => "pattern bind",
            LocalType.Undefined => "<undefined>",
            _ => "",
        };
    }

    private static readonly Local s_empty = new();

    public SuiteNode? ParentBlock;
    public List<Node> Statements = [];
    public List<Local> Locals = [];
    public Dictionary<string, int> LocalsIndices = new(StringComparer.Ordinal);

    public FunctionNode? ParentFunction;
    public IfNode? ParentIf;

    public bool HasReturn;
    public bool HasContinue;
    public bool HasUnreachableCode; // Just so warnings aren't given more than once per block.
    public bool IsInLoop; // The block is nested in a loop (directly or indirectly).

    public SuiteNode()
    {
        Type = NodeType.Suite;
    }

    public bool HasLocal(string name)
    {
        if (LocalsIndices.ContainsKey(name))
        {
            return true;
        }
        return ParentBlock != null && ParentBlock.HasLocal(name);
    }

    public Local GetLocal(string name)
    {
        if (LocalsIndices.TryGetValue(name, out var index))
        {
            return Locals[index];
        }
        if (ParentBlock != null)
        {
            return ParentBlock.GetLocal(name);
        }
        return s_empty;
    }

    public void AddLocal(ConstantNode local, FunctionNode? sourceFunction) => AddLocal(new Local(local, sourceFunction));

    public void AddLocal(VariableNode local, FunctionNode? sourceFunction) => AddLocal(new Local(local, sourceFunction));

    public void AddLocal(ParameterNode local, FunctionNode? sourceFunction) => AddLocal(new Local(local, sourceFunction));

    public void AddLocal(Local local)
    {
        LocalsIndices[local.Name] = Locals.Count;
        Locals.Add(local);
    }
}

public sealed class TernaryOpNode : ExpressionNode
{
    // Only one ternary operation exists, so no abstraction here.
    public ExpressionNode? Condition;
    public ExpressionNode? TrueExpr;
    public ExpressionNode? FalseExpr;

    public TernaryOpNode()
    {
        Type = NodeType.TernaryOperator;
    }
}

public sealed class TypeNode : Node
{
    public List<IdentifierNode> TypeChain = [];
    public List<TypeNode> ContainerTypes = [];

    public TypeNode()
    {
        Type = NodeType.Type;
    }

    public TypeNode? GetContainerTypeOrNull(int index) =>
        index >= 0 && index < ContainerTypes.Count ? ContainerTypes[index] : null;
}

public sealed class TypeTestNode : ExpressionNode
{
    public ExpressionNode? Operand;
    public TypeNode? TestType;
    public DataType TestDatatype = new();

    public TypeTestNode()
    {
        Type = NodeType.TypeTest;
    }
}

public sealed class UnaryOpNode : ExpressionNode
{
    public enum OpType
    {
        Positive,
        Negative,
        Complement,
        LogicNot,
    }

    public OpType Operation = OpType.Positive;
    public VariantOperator VariantOp = VariantOperator.Max;
    public ExpressionNode? Operand;

    public UnaryOpNode()
    {
        Type = NodeType.UnaryOperator;
    }
}

public sealed class VariableNode : AssignableNode
{
    public enum PropertyStyle
    {
        None,
        Inline,
        Setget,
    }

    public PropertyStyle Property = PropertyStyle.None;

    // Godot's unions of setter and setter_pointer, getter and getter_pointer.
    private Node? _setter;
    private Node? _getter;

    public IdentifierNode? SetterParameter;

    public bool Exported;
    public bool Onready;
    public PropertyInfo ExportInfo = new();
    public int Assignments;
    public bool IsStatic;
    public MemberDocData DocData = new();

    public VariableNode()
    {
        Type = NodeType.Variable;
    }

    public FunctionNode? Setter { get => _setter as FunctionNode; set => _setter = value; }

    public IdentifierNode? SetterPointer { get => _setter as IdentifierNode; set => _setter = value; }

    public FunctionNode? Getter { get => _getter as FunctionNode; set => _getter = value; }

    public IdentifierNode? GetterPointer { get => _getter as IdentifierNode; set => _getter = value; }
}

public sealed class WhileNode : Node
{
    public ExpressionNode? Condition;
    public SuiteNode? Loop;

    public WhileNode()
    {
        Type = NodeType.While;
    }
}

/// <summary>Godot's <c>GDScriptParser::CompletionType</c>.</summary>
public enum CompletionType
{
    None,
    Annotation, // Annotation (following @).
    AnnotationArguments, // Annotation arguments hint.
    Assign, // Assignment based on type (e.g. enum values).
    Attribute, // After id.| to look for members.
    AttributeMethod, // After id.| to look for methods.
    BuiltInTypeConstantOrStaticMethod, // Constants inside a built-in type (e.g. Color.BLUE) or static methods (e.g. Color.html).
    CallArguments, // Complete with nodes, input actions, enum values (or usual expressions).
    Declaration, // Potential declaration (var, const, class, etc.).
    GetNode, // Get node with $ notation.
    Identifier, // List available identifiers in scope.
    InheritType, // Type after extends. Exclude non-viable types (built-ins, enums, void). Includes subtypes using the argument index.
    Method, // List available methods in scope.
    OverrideMethod, // Override implementation, also for native virtuals.
    PropertyDeclaration, // Property declaration (get, set).
    PropertyDeclarationOrType, // Property declaration (get, set) or a type hint.
    PropertyMethod, // Property setter or getter (list available methods).
    ResourcePath, // For load/preload.
    Subscript, // Inside id[|].
    Super, // super(), used for lookup.
    SuperMethod, // After super.
    TypeAttribute, // Attribute in type name (Type.|).
    TypeName, // Name of type (after :).
    TypeNameOrVoid, // Same as TYPE_NAME, but allows void (in function return type).
}

/// <summary>Godot's <c>GDScriptParser::CompletionCall</c>.</summary>
public sealed class CompletionCall
{
    public Node? Call;
    public int Argument = -1;

    public CompletionCall Copy() => (CompletionCall)MemberwiseClone();
}

/// <summary>Godot's <c>GDScriptParser::CompletionContext</c>.</summary>
public sealed class CompletionContext
{
    public CompletionType Type = CompletionType.None;
    public ClassNode? CurrentClass;
    public FunctionNode? CurrentFunction;
    public SuiteNode? CurrentSuite;
    public int CurrentLine = -1;

    // Godot's union of current_argument and type_chain_index.
    public int CurrentArgument = -1;

    public VariantType BuiltinType = VariantType.VariantMax;
    public Node? Node;

    /// <summary>Godot's <c>Object *base</c>, set by the completion code.</summary>
    public object? Base;
    public GDScriptParser? Parser;
    public CompletionCall Call = new();

    public int TypeChainIndex { get => CurrentArgument; set => CurrentArgument = value; }
}
