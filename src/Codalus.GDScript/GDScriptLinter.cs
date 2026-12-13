// Ported from Godot Engine's modules/gdscript/gdscript_linter.h and gdscript_linter.cpp, tag 4.8-stable. Godot Engine
// is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky,
// Ariel Manzur.
//
// Godot's checks are function pointers over a dynamic_cast of each node; here each check tests the node's type.

namespace Codalus.GDScript;

/// <summary>
/// Godot's <c>GDScriptLinter</c>: emits warnings based on a completely analyzed AST.
/// </summary>
/// <remarks>
/// The linter pass can be skipped if it is not needed, e.g. in release builds or when analyzing for editor features
/// like autocompletion. As such the linter must not have an influence on compilation i.e. it can't modify the AST.
/// Especially expensive warnings should be implemented through this pass.
/// </remarks>
public sealed class GDScriptLinter
{
    private static readonly Action<Node, GDScriptParser>[] s_checks =
    [
        ConfusableIdentifier.CheckAssignable,
        ConfusableIdentifier.CheckClass,
        ConfusableIdentifier.CheckEnum,
        ConfusableIdentifier.CheckFor,
        ConfusableIdentifier.CheckFunction,
        ConfusableIdentifier.CheckPattern,
        ConfusableIdentifier.CheckSignal,

        OnreadyWithCast.CheckVariable,
    ];

    private readonly GDScriptParser _tree;

    public GDScriptLinter(GDScriptParser tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        _tree = tree;
    }

    /// <summary>Godot's <c>lint()</c>.</summary>
    public GodotError Lint()
    {
        // We use the fact that all nodes form a linked list for memory management purposes to iterate all nodes without actually walking the tree.
        // The iteration order is undefined, this should not matter since the tree is immutable for the linter.
        for (var curr = _tree.NodeList; curr != null; curr = curr.Next)
        {
            if (curr.StartLine == -1)
            {
                // Sometimes we allocate synthetic nodes with no correspondence in code e.g. identifiers containing the synthetic names of getter functions.
                // We shouldn't analyze those nodes directly, since suppressing them with `@warning_ignore` would be impossible.
                continue;
            }
            foreach (var check in s_checks)
            {
                check(curr, _tree);
            }
        }

        _tree.ApplyPendingWarnings();
        return _tree.ErrorList.Count == 0 ? GodotError.Ok : GodotError.ParseError;
    }

    private static class ConfusableIdentifier
    {
        private static void Check(IdentifierNode? identifier, GDScriptParser sink)
        {
            // Check for synthetic nodes (`start_line != -1`) manually, since this is not called directly by `GDScriptLinter`.
            if (identifier != null && identifier.StartLine != -1 && UnicodeSecurity.SpoofCheck(identifier.Name))
            {
                sink.PushWarning(identifier, GDScriptWarning.Code.ConfusableIdentifier, identifier.Name);
            }
        }

        public static void CheckClass(Node node, GDScriptParser sink)
        {
            if (node is ClassNode @class)
            {
                Check(@class.Identifier, sink);
            }
        }

        public static void CheckAssignable(Node node, GDScriptParser sink)
        {
            if (node is AssignableNode variable)
            {
                Check(variable.Identifier, sink);
            }
        }

        public static void CheckFunction(Node node, GDScriptParser sink)
        {
            if (node is FunctionNode function)
            {
                Check(function.Identifier, sink);
            }
        }

        public static void CheckSignal(Node node, GDScriptParser sink)
        {
            if (node is SignalNode signal)
            {
                Check(signal.Identifier, sink);
            }
        }

        public static void CheckFor(Node node, GDScriptParser sink)
        {
            if (node is ForNode @for)
            {
                Check(@for.Variable, sink);
            }
        }

        public static void CheckEnum(Node node, GDScriptParser sink)
        {
            if (node is EnumNode @enum)
            {
                Check(@enum.Identifier, sink);
                foreach (var value in @enum.Values)
                {
                    Check(value.Identifier, sink);
                }
            }
        }

        public static void CheckPattern(Node node, GDScriptParser sink)
        {
            if (node is PatternNode { Pattern: PatternNode.PatternType.Bind } pattern)
            {
                Check(pattern.Bind, sink);
            }
        }
    }

    private static class OnreadyWithCast
    {
        public static void CheckVariable(Node node, GDScriptParser sink)
        {
            if (node is not VariableNode variable || !variable.Onready || variable.Initializer is not CastNode cast)
            {
                return;
            }

            if (cast.Operand is not GetNodeNode getNode)
            {
                return;
            }

            sink.PushWarning(cast, GDScriptWarning.Code.OnreadyWithCast, (getNode.UseDollar ? "$" : "%") + getNode.FullPath);
        }
    }
}
