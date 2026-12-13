using System.Text;
using System.Text.RegularExpressions;
using Codalus.GDScript.Api;
using Codalus.GDScript.Host.Semantics;
using Codalus.Workbench.Localization.Internal;

namespace Codalus.GDScript.Host.Features;

/// <summary>How a symbol is shown: its declaration as GDScript writes it, and its documentation in Markdown.</summary>
internal static partial class Describe
{
    private const int MaxValueLength = 60;

    /// <summary>The Godot version the engine's API comes from (<c>4.8</c>).</summary>
    public static string GodotVersion
    {
        get
        {
            var tag = GodotApi.Load().Tag;
            var dash = tag.IndexOf('-', StringComparison.Ordinal);
            return dash > 0 ? tag[..dash] : tag;
        }
    }

    /// <summary>The declaration of <paramref name="symbol"/>, one line of GDScript.</summary>
    public static string Signature(Symbol symbol)
    {
        if (symbol.Api is { } api)
        {
            return Engine(symbol.Kind, api);
        }

        if (symbol.Autoload is { } autoload)
        {
            return $"{autoload.Name} = \"{autoload.ResPath}\"";
        }

        var script = symbol.Script!;
        string Text(Node? node) => node is null || !Syntax.HasOffsets(node) ? string.Empty : Shorten(script.Text.Text[node.StartOffset..Math.Min(node.EndOffset, script.Text.Length)]);

        switch (symbol.Node)
        {
            case ClassNode @class when symbol.Kind == SymbolKind.ScriptClass:
                return $"class_name {symbol.Name}{Extends(script, @class)}";
            case ClassNode @class:
                return $"class {symbol.Name}{Extends(script, @class)}";
            case FunctionNode function:
                var parameters = string.Join(", ", function.Parameters.Select(p => Text(p)));
                if (function.RestParameter is { } rest)
                {
                    parameters = parameters.Length == 0 ? "..." + Text(rest) : parameters + ", ..." + Text(rest);
                }

                return $"{(function.IsStatic ? "static " : string.Empty)}func {symbol.Name}({parameters}){(function.ReturnType is { } returnType ? " -> " + TypeText(script, returnType) : string.Empty)}";
            case SignalNode signal:
                return signal.Parameters.Count == 0 ? $"signal {symbol.Name}" : $"signal {symbol.Name}({string.Join(", ", signal.Parameters.Select(p => Text(p)))})";
            case EnumNode @enum when symbol.EnumValue is { } value:
                return (@enum.Identifier is { } enumName ? enumName.Name + "." : string.Empty) + symbol.Name + (value.CustomValue is { } custom ? " = " + Text(custom) : string.Empty);
            case EnumNode @enum:
                var values = string.Join(", ", @enum.Values.Select(v => v.Identifier?.Name).OfType<string>());
                return $"enum {symbol.Name} {{ {Shorten(values)} }}";
            case ParameterNode parameter:
                return Text(parameter);
            case AssignableNode assignable:
                var keyword = assignable is ConstantNode ? "const" : (assignable as VariableNode)?.IsStatic == true ? "static var" : "var";
                var declaration = new StringBuilder($"{keyword} {symbol.Name}");
                var inferred = assignable.DatatypeSpecifier is null ? Inferred(assignable.GetDatatype()) : null;
                if (assignable.DatatypeSpecifier is { } type)
                {
                    declaration.Append(": ").Append(TypeText(script, type));
                }
                else if (inferred is not null)
                {
                    declaration.Append(": ").Append(inferred);
                }

                if (assignable.Initializer is { } initializer)
                {
                    declaration.Append(assignable.InferDatatype && assignable.DatatypeSpecifier is null && inferred is null ? " := " : " = ").Append(Text(initializer));
                }

                return declaration.ToString();
            case IdentifierNode when symbol.Kind == SymbolKind.Iterator:
                return symbol.ForStatement?.DatatypeSpecifier is { } iteratorType ? $"for {symbol.Name}: {Text(iteratorType)}"
                    : Inferred(symbol.Node.GetDatatype()) is { } iteratorInferred ? $"for {symbol.Name}: {iteratorInferred}"
                    : $"for {symbol.Name}";
            default:
                return symbol.Name;
        }
    }

    // The type Godot's analyzer gave a declaration without one (`var speed := 2.0`, a loop variable), as Godot writes it;
    // null when it's only known at run time.
    private static string? Inferred(DataType type) =>
        type.IsSet() && type.TypeKind != DataType.Kind.Variant && type.ToString() is { Length: > 0 } name && name != "null" ? name : null;

    /// <summary>A type annotation's text (a return type's node starts at its arrow).</summary>
    public static string TypeText(ScriptAnalysis script, Node type) =>
        Syntax.HasOffsets(type) ? script.Text.Text[type.StartOffset..Math.Min(type.EndOffset, script.Text.Length)].TrimStart('-', '>', ':', ' ', '\t').Trim() : string.Empty;

    private static string Extends(ScriptAnalysis script, ClassNode @class)
    {
        if (@class.ExtendsPath.Length > 0)
        {
            return $" extends \"{@class.ExtendsPath}\"" + string.Concat(@class.Extends.Select(e => "." + e.Name));
        }

        return @class.Extends.Count > 0 ? " extends " + string.Join('.', @class.Extends.Select(e => e.Name)) : string.Empty;
    }

    private static string Engine(SymbolKind kind, ApiMember api)
    {
        var owner = api.DeclaringClass is { Kind: not ClassKind.Global } declaring ? declaring.Name + "." : string.Empty;
        return api switch
        {
            ClassInfo c when c.IsBuiltIn => $"class {c.Name}",
            ClassInfo c => c.Inherits is { } inherits ? $"class {c.Name} extends {inherits}" : $"class {c.Name}",
            ApiMethod m => $"{(m.IsStatic ? "static " : string.Empty)}func {owner}{m.Name}({Parameters(m.Parameters, m.IsVararg)}){(m.ReturnType.IsVoid ? " -> void" : " -> " + m.ReturnType.DisplayName)}",
            ApiProperty p => $"var {owner}{p.Name}: {p.Type.DisplayName}" + (p.DefaultValue is { } value ? " = " + Shorten(value) : string.Empty),
            ApiSignal s => $"signal {owner}{s.Name}({Parameters(s.Parameters, false)})",
            ApiConstant k when k.Enum is { } @enum => $"{@enum.QualifiedName}.{k.Name} = {k.Value}",
            ApiConstant k => $"const {owner}{k.Name} = {Shorten(k.Value)}",
            ApiEnumeration e => $"{(e.IsBitfield ? "flags" : "enum")} {e.QualifiedName}",
            ApiAnnotation a => $"{a.Name}({Parameters(a.Parameters, a.IsVararg)})",
            _ => kind + " " + api.Name,
        };
    }

    public static string Parameters(IReadOnlyList<ApiParameter> parameters, bool vararg)
    {
        var text = string.Join(", ", parameters.Select(p => p.ToString()));
        return vararg ? text.Length == 0 ? "..." : text + ", ..." : text;
    }

    /// <summary>The documentation of <paramref name="symbol"/> in Markdown: its description, and where it comes from.</summary>
    public static string Documentation(Symbol symbol)
    {
        var text = new StringBuilder();
        if (symbol.Api is { } api)
        {
            if (api.Description is { Length: > 0 } description)
            {
                text.Append(description).Append("\n\n");
            }

            if (api.Deprecated is { } deprecated)
            {
                text.Append('*').Append(Localizer.Format("gdscript.hover.deprecated", "Deprecated. {0}", deprecated).Trim()).Append("*\n\n");
            }

            if (api.Experimental is { } experimental)
            {
                text.Append('*').Append(Localizer.Format("gdscript.hover.experimental", "Experimental. {0}", experimental).Trim()).Append("*\n\n");
            }

            text.Append(Localizer.Format("gdscript.hover.fromGodot", "From the class reference of Godot {0}.", GodotVersion));
            if (DocsLink(api) is { } link)
            {
                text.Append(" [").Append(Localizer.Get("gdscript.hover.onlineDocumentation", "Online documentation")).Append("](").Append(link).Append(')');
            }

            return text.ToString();
        }

        if (symbol.Autoload is { } autoload)
        {
            return Localizer.Format("gdscript.hover.autoload", "Autoload of the project, from {0}.", autoload.ResPath);
        }

        var kind = KindText(symbol);
        if (kind.Length > 0)
        {
            text.Append('*').Append(kind).Append("*\n\n");
        }

        var doc = symbol.Node switch
        {
            _ when symbol.EnumValue is { } value => Doc(value.DocData),
            ClassNode c => Doc(c.DocData),
            FunctionNode f => Doc(f.DocData),
            VariableNode v => Doc(v.DocData),
            ConstantNode k => Doc(k.DocData),
            SignalNode s => Doc(s.DocData),
            EnumNode e => Doc(e.DocData),
            _ => string.Empty,
        };
        if (doc.Length > 0)
        {
            text.Append(doc).Append("\n\n");
        }

        if (symbol.Owner is not null || symbol.Kind == SymbolKind.ScriptClass)
        {
            text.Append(Localizer.Format("gdscript.hover.declaredIn", "Declared in {0}.", symbol.Script!.ResPath));
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>What kind of local a symbol is, localized; empty for members (their declaration says).</summary>
    public static string KindText(Symbol symbol) => symbol.Kind switch
    {
        SymbolKind.LocalVariable => Localizer.Get("gdscript.hover.localVariable", "Local variable"),
        SymbolKind.LocalConstant => Localizer.Get("gdscript.hover.localConstant", "Local constant"),
        SymbolKind.Parameter => Localizer.Get("gdscript.hover.parameter", "Parameter"),
        SymbolKind.Iterator => Localizer.Get("gdscript.hover.loopVariable", "Loop variable"),
        SymbolKind.PatternBind => Localizer.Get("gdscript.hover.patternBinding", "Pattern binding"),
        _ => string.Empty,
    };

    private static string Doc(MemberDocData data)
    {
        var text = BbCode(data.Description);
        if (data.IsDeprecated)
        {
            text += "\n\n*" + Localizer.Format("gdscript.hover.deprecated", "Deprecated. {0}", BbCode(data.DeprecatedMessage)).Trim() + "*";
        }

        if (data.IsExperimental)
        {
            text += "\n\n*" + Localizer.Format("gdscript.hover.experimental", "Experimental. {0}", BbCode(data.ExperimentalMessage)).Trim() + "*";
        }

        return text.Trim();
    }

    private static string Doc(ClassDocData data)
    {
        var text = BbCode(data.Brief);
        if (data.Description.Length > 0)
        {
            text = text.Length == 0 ? BbCode(data.Description) : text + "\n\n" + BbCode(data.Description);
        }

        if (data.IsDeprecated)
        {
            text += "\n\n*" + Localizer.Format("gdscript.hover.deprecated", "Deprecated. {0}", BbCode(data.DeprecatedMessage)).Trim() + "*";
        }

        return text.Trim();
    }

    [GeneratedRegex(@"\[(/?)(b|i|u|s|code|kbd|codeblock|center)\]")]
    private static partial Regex BbTag();

    [GeneratedRegex(@"\[(?:method|member|signal|constant|enum|annotation|param|theme_item) ([^\]]+)\]")]
    private static partial Regex BbReference();

    [GeneratedRegex(@"\[url=([^\]]+)\]([^\[]*)\[/url\]")]
    private static partial Regex BbUrl();

    /// <summary>A documentation comment's BBCode (Godot's markup) as Markdown: bold, italics, code, references, links.</summary>
    public static string BbCode(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        text = BbUrl().Replace(text, m => $"[{m.Groups[2].Value}]({m.Groups[1].Value})");
        text = BbReference().Replace(text, m => $"`{m.Groups[1].Value}`");
        text = BbTag().Replace(text, m => m.Groups[2].Value switch
        {
            "b" => "**",
            "i" => "*",
            "s" => "~~",
            "code" or "kbd" => "`",
            "codeblock" => m.Groups[1].Value.Length == 0 ? "\n```gdscript\n" : "\n```\n",
            _ => string.Empty,
        });
        return text.Replace("[br]", "\n", StringComparison.Ordinal);
    }

    /// <summary>The page of Godot's online documentation for an engine member or class.</summary>
    private static string? DocsLink(ApiMember api)
    {
        var docs = GodotApi.Load().DocsUrl.TrimEnd('/');
        var (@class, anchor) = api switch
        {
            ClassInfo c when c.Kind != ClassKind.Global => (c, null),
            ApiMethod m => (m.DeclaringClass, "method"),
            ApiProperty p => (p.DeclaringClass, "property"),
            ApiSignal s => (s.DeclaringClass, "signal"),
            ApiConstant k => (k.DeclaringClass, k.Enum is null ? "constant" : null),
            ApiEnumeration e => (e.DeclaringClass, "enum"),
            _ => (null, null),
        };
        if (@class is null)
        {
            return null;
        }

        var page = @class.Name.ToLowerInvariant().Replace("@", string.Empty, StringComparison.Ordinal);
        var url = $"{docs}/classes/class_{page}.html";
        return anchor is null || api is ClassInfo ? url : $"{url}#class-{page}-{anchor}-{api.Name.ToLowerInvariant().Replace('_', '-')}";
    }

    private static string Shorten(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= MaxValueLength ? text : text[..(MaxValueLength - 1)] + "…";
    }
}
