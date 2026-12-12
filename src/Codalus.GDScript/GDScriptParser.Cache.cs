// Ported from Godot Engine's modules/gdscript/gdscript_parser.cpp (get_depended_parser_for, get_depended_parsers) and
// the parser state Godot's analyzer reaches as a friend class, tag 4.8-stable. Godot Engine is MIT-licensed:
// Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptParser
{
    private readonly Dictionary<string, GDScriptParserRef?> _dependedParsers = new(StringComparer.Ordinal);

    /// <summary>The project's parsers this parser reaches other scripts through (Godot's GDScriptCache), or null.</summary>
    public GDScriptCache? Cache { get; set; }

    /// <summary>
    /// Godot's <c>get_depended_parser_for()</c>: the cached parser of another script this one uses, kept for this parser
    /// so the same tree is used every time. Null when the file doesn't exist or there's no cache.
    /// </summary>
    public GDScriptParserRef? GetDependedParserFor(string path)
    {
        if (_dependedParsers.TryGetValue(path, out var parserRef))
        {
            return parserRef;
        }
        if (Cache == null)
        {
            return null;
        }
        parserRef = Cache.GetParser(path, GDScriptParserRef.Status.Empty, out _, _scriptPath);
        if (parserRef != null)
        {
            _dependedParsers[path] = parserRef;
        }
        return parserRef;
    }

    /// <summary>Godot's <c>get_depended_parsers()</c>.</summary>
    public IReadOnlyDictionary<string, GDScriptParserRef?> GetDependedParsers() => _dependedParsers;

    // The analyzer and the linter are friend classes of Godot's parser: these are the members they use.
    internal List<ParserError> ErrorList => _errors;

    // The last allocated node: every node links to the one allocated before it (Godot's `list`).
    internal Node? NodeList => _list;

    // Links a node the analyzer allocates (Godot's analyzer calls the parser's alloc_node).
    internal void LinkNode(Node node)
    {
        node.Next = _list;
        _list = node;
    }

    internal ClassNode? Head => _head;

    internal ClassNode? CurrentClass
    {
        get => _currentClass;
        set => _currentClass = value;
    }

    internal FunctionNode? CurrentFunction
    {
        get => _currentFunction;
        set => _currentFunction = value;
    }

    internal LambdaNode? CurrentLambda
    {
        get => _currentLambda;
        set => _currentLambda = value;
    }

    internal SuiteNode? CurrentSuite
    {
        get => _currentSuite;
        set => _currentSuite = value;
    }

    internal void AnalyzerPushError(string message, Node? origin) => PushError(message, origin);

    internal void AnalyzerPushError(string message, SourceRange range) => PushError(message, range);

    internal void AddUnsafeLine(int line) => _unsafeLines.Add(line);

    // Restores the parser's errors after the analyzer ran on a tree with parse errors (Godot's analyze() clears them).
    internal void ReplaceErrors(IEnumerable<ParserError> errors)
    {
        _errors.Clear();
        _errors.AddRange(errors);
    }

    private void ClearDependedParsers() => _dependedParsers.Clear();
}
