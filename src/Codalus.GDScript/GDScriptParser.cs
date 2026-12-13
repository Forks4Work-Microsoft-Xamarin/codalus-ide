// Ported from Godot Engine's modules/gdscript/gdscript_parser.h and gdscript_parser.cpp, tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// The method structure follows Godot's, so later tags can be ported by diff. Not ported, as they need the engine or are
// runtime-only: parse_binary() (the binary token format of exported games), the debug TreePrinter, and
// theme_color_names (the editor's syntax colours). Godot's DEBUG_ENABLED parts (warnings) and TOOLS_ENABLED parts that
// need no engine (comments, documentation comments, function signatures for completion) are always in. Godot's static
// warning settings are a GDScriptWarningSettings the parser takes.
// get_depended_parser_for() and the analyzer's access to the parser are in GDScriptParser.Cache.cs.

#pragma warning disable CA1859 // The expression parse functions keep the rule table's signature, as in Godot.

using System.Globalization;
using System.Text;

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptParser</c>.</summary>
public sealed partial class GDScriptParser
{
    // GDScriptLanguage::get_singleton()->strings.
    private const string InitName = "_init";
    private const string StaticInitName = "_static_init";

    // Higher value means higher precedence (i.e. is evaluated first).
    private enum Precedence
    {
        None,
        Assignment,
        Cast,
        Ternary,
        LogicOr,
        LogicAnd,
        LogicNot,
        ContentTest,
        Comparison,
        BitOr,
        BitXor,
        BitAnd,
        BitShift,
        AdditionSubtraction,
        Factor,
        Sign,
        BitNot,
        Power,
        TypeTest,
        Await,
        Call,
        Attribute,
        Subscript,
        Primary,
    }

    private delegate ExpressionNode? ParseRuleFunction(GDScriptParser parser, ExpressionNode? previousOperand, bool canAssign);

    private readonly record struct ParseRule(ParseRuleFunction? Prefix, ParseRuleFunction? Infix, Precedence Precedence);

    private sealed class PendingWarning
    {
        public required SourceRange Range;
        public GDScriptWarning.Code Code = GDScriptWarning.Code.WarningMax;
        public bool TreatedAsError;
        public required IReadOnlyList<string> Symbols;
    }

    // This function is used to determine that a type is "built-in" as opposed to native
    // and custom classes. So `Variant::NIL` and `Variant::OBJECT` are excluded:
    // `Variant::NIL` - `null` is literal, not a type.
    // `Variant::OBJECT` - `Object` should be treated as a class, not as a built-in type.
    private static readonly Dictionary<string, VariantType> s_builtinTypes = CreateBuiltinTypes();

    private bool _isTool;
    private string _scriptPath = "";
    private bool _forCompletion;
    private bool _parseBody = true;
    private bool _panicMode;
    private bool _canBreak;
    private bool _canContinue;
    private readonly List<bool> _multilineStack = [];

    private ClassNode? _head;
    private Node? _list;
    private readonly List<ParserError> _errors = [];

    private readonly List<GDScriptWarning> _warnings = [];
    private readonly List<PendingWarning> _pendingWarnings = [];
    private bool _isScriptIgnoringWarnings;
    private readonly HashSet<int>[] _warningIgnoredLines = new HashSet<int>[(int)GDScriptWarning.Code.WarningMax];
    private readonly int[] _warningIgnoreStartLines = new int[(int)GDScriptWarning.Code.WarningMax];
    private readonly HashSet<int> _unsafeLines = [];

    private GDScriptTokenizer? _tokenizer;
    private Token _previous = new();
    private Token _current = new();

    private ClassNode? _currentClass;
    private FunctionNode? _currentFunction;
    private LambdaNode? _currentLambda;
    private SuiteNode? _currentSuite;

    private CompletionContext _completionContext = new();
    private readonly List<CompletionCall> _completionCallStack = [];
    private bool _inLambda;
    private bool _lambdaEnded; // Marker for when a lambda ends, to apply an end of statement if needed.

    private readonly List<AnnotationNode> _annotationStack = [];

    private readonly List<Node> _nodesInProgress = [];

    private int _maxScriptDocLine = int.MaxValue;
    private int _minMemberDocLine = 1;

    public GDScriptParser()
    {
        for (var i = 0; i < _warningIgnoredLines.Length; i++)
        {
            _warningIgnoredLines[i] = [];
            _warningIgnoreStartLines[i] = int.MaxValue;
        }
    }

    /// <summary>The project's warning settings (Godot's static ones, from the project settings).</summary>
    public GDScriptWarningSettings WarningSettings { get; set; } = GDScriptWarningSettings.Default;

    /// <summary>The engine's classes and the project's global classes, for the annotations the analyzer applies.</summary>
    public IGodotEnvironment Environment { get; set; } = EmptyGodotEnvironment.Instance;

    /// <summary>The width of a tab when comparing indentation (Godot's editor setting).</summary>
    public int TabSize { get; set; } = 4;

    /// <summary>Bugs Godot reports with <c>ERR_FAIL_*</c>/<c>ERR_PRINT</c> (not script errors).</summary>
    public List<string> InternalErrors { get; } = [];

    /// <summary>Godot's <c>comment_data</c>: the comments by line.</summary>
    public IReadOnlyDictionary<int, CommentData> CommentData { get; private set; } = new Dictionary<int, CommentData>();

    /// <summary>The tokenizer's continuation lines (lines that follow a <c>\</c>).</summary>
    public IReadOnlyList<int> ContinuationLines { get; private set; } = [];

    public ClassNode? GetTree() => _head;

    public bool IsTool() => _isTool;

    public string ScriptPath => _scriptPath;

    public CompletionContext GetCompletionContext() => _completionContext;

    public IReadOnlyList<ParserError> GetErrors() => _errors;

    public IReadOnlyList<GDScriptWarning> GetWarnings() => _warnings;

    public IReadOnlySet<int> GetUnsafeLines() => _unsafeLines;

    public int GetLastLineNumber() => _current.EndLine;

    /// <summary>Godot's <c>get_builtin_type</c>: a built-in type by name, excluding <c>Nil</c> and <c>Object</c>.</summary>
    public static VariantType GetBuiltinType(string type) =>
        s_builtinTypes.TryGetValue(type, out var builtin) ? builtin : VariantType.VariantMax;

    private static Dictionary<string, VariantType> CreateBuiltinTypes()
    {
        var types = new Dictionary<string, VariantType>(StringComparer.Ordinal);
        for (var i = 0; i < (int)VariantType.VariantMax; i++)
        {
            var type = (VariantType)i;
            if (type != VariantType.Nil && type != VariantType.Object)
            {
                types[Variant.GetTypeName(type)] = type;
            }
        }
        return types;
    }

    public static IEnumerable<MethodInfo> GetAnnotationList() => ValidAnnotations.Values.Select(a => a.Info);

    public static bool AnnotationExists(string annotationName) => ValidAnnotations.ContainsKey(annotationName);

    private void Clear()
    {
        _isTool = false;
        _scriptPath = "";
        _forCompletion = false;
        _parseBody = true;
        _panicMode = false;
        _canBreak = false;
        _canContinue = false;
        _multilineStack.Clear();
        _head = null;
        _list = null;
        _errors.Clear();
        _warnings.Clear();
        _pendingWarnings.Clear();
        _isScriptIgnoringWarnings = false;
        for (var i = 0; i < _warningIgnoredLines.Length; i++)
        {
            _warningIgnoredLines[i].Clear();
            _warningIgnoreStartLines[i] = int.MaxValue;
        }
        _unsafeLines.Clear();
        _tokenizer = null;
        _previous = new Token();
        _current = new Token();
        _currentClass = null;
        _currentFunction = null;
        _currentLambda = null;
        _currentSuite = null;
        _completionContext = new CompletionContext();
        _completionCallStack.Clear();
        _inLambda = false;
        _lambdaEnded = false;
        _annotationStack.Clear();
        _nodesInProgress.Clear();
        _maxScriptDocLine = int.MaxValue;
        _minMemberDocLine = 1;
        InternalErrors.Clear();
        ClearDependedParsers();
    }

    private void PushError(string message, Node? origin = null)
    {
        // TODO: Errors might point at more than one place at once (e.g. show previous declaration).
        _panicMode = true;
        ParserError err;
        if (origin == null)
        {
            err = new ParserError(message, _previous.StartLine, _previous.StartColumn, _previous.EndLine, _previous.EndColumn)
            {
                StartOffset = _previous.StartOffset,
                EndOffset = _previous.EndOffset,
            };
        }
        else
        {
            err = new ParserError(message, origin.StartLine, origin.StartColumn, origin.EndLine, origin.EndColumn)
            {
                StartOffset = origin.StartOffset,
                EndOffset = origin.EndOffset,
            };
        }

        _errors.Add(err);
    }

    private void PushError(string message, Token origin) => PushError(message, SourceRange.Of(origin));

    private void PushError(string message, SourceRange range)
    {
        _panicMode = true;
        _errors.Add(new ParserError(message, range.StartLine, range.StartColumn, range.EndLine, range.EndColumn)
        {
            StartOffset = range.StartOffset,
            EndOffset = range.EndOffset,
        });
    }

    internal void PushWarning(Node source, GDScriptWarning.Code code, params string[] symbols) => PushWarning(SourceRange.Of(source), code, symbols);

    internal void PushWarning(SourceRange range, GDScriptWarning.Code code, params string[] symbols)
    {
        if (code is < 0 or >= GDScriptWarning.Code.WarningMax)
        {
            InternalErrors.Add("Index p_code is out of bounds.");
            return;
        }

        if (WarningSettings.IsProjectIgnoringWarnings || _isScriptIgnoringWarnings)
        {
            return;
        }

        var warnLevel = WarningSettings.GetLevel(code);
        if (warnLevel == GDScriptWarning.WarnLevel.Ignore)
        {
            return;
        }

        _pendingWarnings.Add(new PendingWarning
        {
            Range = range,
            Code = code,
            TreatedAsError = warnLevel == GDScriptWarning.WarnLevel.Error,
            Symbols = symbols,
        });
    }

    /// <summary>
    /// Godot's <c>apply_pending_warnings</c>: turns the warnings raised so far into warnings (or errors, for those
    /// treated as errors) unless <c>@warning_ignore</c> covers their line. Godot's analyzer calls it once it has applied
    /// the annotations.
    /// </summary>
    public void ApplyPendingWarnings()
    {
        foreach (var pw in _pendingWarnings)
        {
            if (_warningIgnoredLines[(int)pw.Code].Contains(pw.Range.StartLine))
            {
                continue;
            }
            if (_warningIgnoreStartLines[(int)pw.Code] <= pw.Range.StartLine)
            {
                continue;
            }

            var warning = new GDScriptWarning
            {
                WarningCode = pw.Code,
                Symbols = pw.Symbols,
                StartLine = pw.Range.StartLine,
                StartColumn = pw.Range.StartColumn,
                EndLine = pw.Range.EndLine,
                EndColumn = pw.Range.EndColumn,
                StartOffset = pw.Range.StartOffset,
                EndOffset = pw.Range.EndOffset,
            };

            if (pw.TreatedAsError)
            {
                PushError(warning.GetMessage() + " (Warning treated as error.)", pw.Range);
                continue;
            }

            var before = -1;
            for (var i = 0; i < _warnings.Count; i++)
            {
                if (_warnings[i].StartLine > warning.StartLine)
                {
                    break;
                }
                before = i;
            }
            _warnings.Insert(before + 1, warning);
        }

        _pendingWarnings.Clear();
    }

    private void EvaluateWarningDirectoryRulesForScriptPath()
    {
        _isScriptIgnoringWarnings = false;
        foreach (var rule in WarningSettings.DirectoryRules)
        {
            if (_scriptPath.StartsWith(rule.DirectoryPath, StringComparison.Ordinal))
            {
                switch (rule.RuleDecision)
                {
                    case GDScriptWarningSettings.WarningDirectoryRule.Decision.Exclude:
                        _isScriptIgnoringWarnings = true;
                        return; // Stop checking rules.
                    case GDScriptWarningSettings.WarningDirectoryRule.Decision.Include:
                        _isScriptIgnoringWarnings = false;
                        return; // Stop checking rules.
                    default:
                        return; // Unreachable.
                }
            }
        }
    }

    // In some cases it might become necessary to alter the completion context after parsing a subexpression.
    // For example to not override COMPLETE_CALL_ARGUMENTS with COMPLETION_NONE from string literals.
    private void OverrideCompletionContext(Node? forNode, CompletionType type, Node? node, int argument = -1)
    {
        if (!_forCompletion)
        {
            return;
        }
        if (forNode == null || _completionContext.Node != forNode)
        {
            return;
        }
        var context = new CompletionContext
        {
            Type = type,
            CurrentClass = _currentClass,
            CurrentFunction = _currentFunction,
            CurrentSuite = _currentSuite,
            CurrentLine = _tokenizer!.CursorLine,
            CurrentArgument = argument,
            Node = node,
            Parser = this,
        };
        if (_completionCallStack.Count > 0)
        {
            context.Call = _completionCallStack[^1].Copy();
        }
        _completionContext = context;
    }

    // Setting p_force to false will prevent the completion context from being update if a context was already set before.
    // This should only be done when we push context before we consumed any tokens for the corresponding structure.
    // See parse_precedence for an example.
    private void MakeCompletionContext(CompletionType type, Node? node, int argument = -1, bool force = true)
    {
        if (!_forCompletion || (!force && _completionContext.Type != CompletionType.None))
        {
            return;
        }
        if (_previous.CursorPlace != CursorPlace.Middle && _previous.CursorPlace != CursorPlace.End
            && _current.CursorPlace == CursorPlace.None)
        {
            return;
        }
        var context = new CompletionContext
        {
            Type = type,
            CurrentClass = _currentClass,
            CurrentFunction = _currentFunction,
            CurrentSuite = _currentSuite,
            CurrentLine = _tokenizer!.CursorLine,
            CurrentArgument = argument,
            Node = node,
            Parser = this,
        };
        if (_completionCallStack.Count > 0)
        {
            context.Call = _completionCallStack[^1].Copy();
        }
        _completionContext = context;
    }

    private void MakeCompletionContext(CompletionType type, VariantType builtinType, bool force = true)
    {
        if (!_forCompletion || (!force && _completionContext.Type != CompletionType.None))
        {
            return;
        }
        if (_previous.CursorPlace != CursorPlace.Middle && _previous.CursorPlace != CursorPlace.End
            && _current.CursorPlace == CursorPlace.None)
        {
            return;
        }
        var context = new CompletionContext
        {
            Type = type,
            CurrentClass = _currentClass,
            CurrentFunction = _currentFunction,
            CurrentSuite = _currentSuite,
            CurrentLine = _tokenizer!.CursorLine,
            BuiltinType = builtinType,
            Parser = this,
        };
        if (_completionCallStack.Count > 0)
        {
            context.Call = _completionCallStack[^1].Copy();
        }
        _completionContext = context;
    }

    private void PushCompletionCall(Node? call)
    {
        if (!_forCompletion)
        {
            return;
        }
        _completionCallStack.Add(new CompletionCall { Call = call, Argument = 0 });
    }

    private void PopCompletionCall()
    {
        if (!_forCompletion)
        {
            return;
        }
        if (_completionCallStack.Count == 0)
        {
            InternalErrors.Add("Trying to pop empty completion call stack");
            return;
        }
        _completionCallStack.RemoveAt(_completionCallStack.Count - 1);
    }

    private void SetLastCompletionCallArg(int argument)
    {
        if (!_forCompletion)
        {
            return;
        }
        if (_completionCallStack.Count == 0)
        {
            InternalErrors.Add("Trying to set argument on empty completion call stack");
            return;
        }
        _completionCallStack[^1].Argument = argument;
    }

    /// <summary>
    /// Godot's <c>parse()</c>. For completion, the source holds the cursor as the character U+FFFF. Returns true when
    /// the script parsed without errors (Godot's <c>OK</c>; false is <c>ERR_PARSE_ERROR</c>).
    /// </summary>
    public bool Parse(string sourceCode, string scriptPath, bool forCompletion, bool parseBody = true)
    {
        Clear();

        var source = sourceCode;
        var cursorLine = -1;
        var cursorColumn = -1;
        _forCompletion = forCompletion;
        _parseBody = parseBody;

        if (forCompletion)
        {
            // Remove cursor sentinel char.
            var lines = sourceCode.Split('\n');
            cursorLine = 1;
            cursorColumn = 1;
            foreach (var line in lines)
            {
                var found = false;
                foreach (var rune in line.EnumerateRunes())
                {
                    if (rune.Value == 0xFFFF)
                    {
                        found = true;
                        break;
                    }
                    cursorColumn++;
                }
                if (found)
                {
                    break;
                }
                cursorLine++;
                cursorColumn = 1;
            }

            var sentinel = source.IndexOf('￿', StringComparison.Ordinal);
            if (sentinel >= 0)
            {
                source = source.Remove(sentinel, 1);
            }
        }

        var textTokenizer = new GDScriptTokenizer { TabSize = TabSize };
        textTokenizer.SetSourceCode(source);

        _tokenizer = textTokenizer;
        _tokenizer.SetCursorPosition(cursorLine, cursorColumn);

        _scriptPath = GodotString.SimplifyPath(scriptPath);

        EvaluateWarningDirectoryRulesForScriptPath();

        _current = _tokenizer.Scan();
        // Avoid error or newline as the first token.
        // The latter can mess with the parser when opening files filled exclusively with comments and newlines.
        while (_current.Type == TokenType.Error || _current.Type == TokenType.Newline)
        {
            if (_current.Type == TokenType.Error)
            {
                PushError(_current.Literal.ToString(), _current);
            }
            _current = _tokenizer.Scan();
        }

        // Warn about parsing an empty script file:
        if (_current.Type == TokenType.Eof)
        {
            // Create a dummy Node for the warning, pointing to the very beginning of the file
            Node nd = AllocNode<PassNode>();
            nd.StartLine = 1;
            nd.StartColumn = 1;
            nd.EndLine = 1;
            nd.StartOffset = 0;
            PushWarning(nd, GDScriptWarning.Code.EmptyFile);
        }

        PushMultiline(false); // Keep one for the whole parsing.
        ParseProgram();
        PopMultiline();

        CommentData = new Dictionary<int, CommentData>(_tokenizer.Comments);
        ContinuationLines = [.. _tokenizer.ContinuationLines];
        InternalErrors.AddRange(_tokenizer.InternalErrors);

        _tokenizer = null;

        if (_multilineStack.Count > 0)
        {
            InternalErrors.Add("Parser bug: Imbalanced multiline stack.");
        }

        return _errors.Count == 0;
    }

    private Token Advance()
    {
        _lambdaEnded = false; // Empty marker since we're past the end in any case.

        if (_current.Type == TokenType.Eof)
        {
            InternalErrors.Add("GDScript parser bug: Trying to advance past the end of stream.");
            return _current;
        }
        _previous = _current;
        _current = _tokenizer!.Scan();
        while (_current.Type == TokenType.Error)
        {
            PushError(_current.Literal.ToString(), _current);
            _current = _tokenizer.Scan();
        }
        if (_previous.Type != TokenType.Dedent)
        {
            // `DEDENT` belongs to the next non-empty line.
            foreach (var n in _nodesInProgress)
            {
                UpdateExtents(n);
            }
        }
        return _previous;
    }

    private bool Match(TokenType tokenType)
    {
        if (!Check(tokenType))
        {
            return false;
        }
        Advance();
        return true;
    }

    private bool Check(TokenType tokenType)
    {
        if (tokenType == TokenType.Identifier)
        {
            return _current.IsIdentifier();
        }
        return _current.Type == tokenType;
    }

    private bool Consume(TokenType tokenType, string errorMessage)
    {
        if (Match(tokenType))
        {
            return true;
        }
        PushError(errorMessage);
        return false;
    }

    private bool IsAtEnd() => Check(TokenType.Eof);

    private void Synchronize()
    {
        _panicMode = false;
        while (!IsAtEnd())
        {
            if (_previous.Type == TokenType.Newline || _previous.Type == TokenType.Semicolon)
            {
                return;
            }

            switch (_current.Type)
            {
                case TokenType.Class:
                case TokenType.Func:
                case TokenType.Static:
                case TokenType.Var:
                case TokenType.Const:
                case TokenType.Signal:
                // case TokenType.If: // Can also be inside expressions.
                case TokenType.For:
                case TokenType.While:
                case TokenType.Match:
                case TokenType.Return:
                case TokenType.Annotation:
                    return;
                default:
                    // Do nothing.
                    break;
            }

            Advance();
        }
    }

    private void PushMultiline(bool state)
    {
        _multilineStack.Add(state);
        _tokenizer!.SetMultilineMode(state);
        if (state)
        {
            // Consume potential whitespace tokens already waiting in line.
            while (_current.Type == TokenType.Newline || _current.Type == TokenType.Indent || _current.Type == TokenType.Dedent)
            {
                _current = _tokenizer.Scan(); // Don't call advance() here, as we don't want to change the previous token.
            }
        }
    }

    private void PopMultiline()
    {
        if (_multilineStack.Count == 0)
        {
            InternalErrors.Add("Parser bug: trying to pop from multiline stack without available value.");
            return;
        }
        _multilineStack.RemoveAt(_multilineStack.Count - 1);
        _tokenizer!.SetMultilineMode(_multilineStack.Count > 0 && _multilineStack[^1]);
    }

    private bool IsStatementEndToken() =>
        Check(TokenType.Newline) || Check(TokenType.Semicolon) || Check(TokenType.Eof);

    private bool IsStatementEnd() => _lambdaEnded || _inLambda || IsStatementEndToken();

    private void EndStatement(string context)
    {
        var found = false;
        while (IsStatementEnd() && !IsAtEnd())
        {
            // Remove sequential newlines/semicolons.
            if (IsStatementEndToken())
            {
                // Only consume if this is an actual token.
                Advance();
            }
            else if (_lambdaEnded)
            {
                _lambdaEnded = false; // Consume this "token".
                found = true;
                break;
            }
            else
            {
                if (!found)
                {
                    _lambdaEnded = true; // Mark the lambda as done since we found something else to end the statement.
                    found = true;
                }
                break;
            }

            found = true;
        }
        if (!found && !IsAtEnd())
        {
            PushError($"Expected end of statement after {context}, found \"{_current.GetName()}\" instead.");
        }
    }

    private void PushPendingAnnotationsToHead()
    {
        if (_annotationStack.Count > 0)
        {
            foreach (var annot in _annotationStack)
            {
                _head!.Annotations.Add(annot);
            }
            _annotationStack.Clear();
        }
    }

    private void ParseProgram()
    {
        _head = AllocNode<ClassNode>();
        _head.StartLine = 1;
        _head.EndLine = 1;
        _head.StartOffset = 0;
        _head.Fqcn = CanonicalizePath(_scriptPath);
        _currentClass = _head;
        var canHaveClassOrExtends = true;

        while (!Check(TokenType.Eof))
        {
            if (Match(TokenType.Annotation))
            {
                var annotation = ParseAnnotation(AnnotationInfo.TargetKind.Script | AnnotationInfo.TargetKind.ClassLevel | AnnotationInfo.TargetKind.Standalone);
                if (annotation != null)
                {
                    if (annotation.AppliesTo(AnnotationInfo.TargetKind.Class))
                    {
                        // We do not know in advance what the annotation will be applied to: the `head` class or the subsequent inner class.
                        // If we encounter `class_name`, `extends` or pure `SCRIPT` annotation, then it's `head`, otherwise it's an inner class.
                        _annotationStack.Add(annotation);
                    }
                    else if (annotation.AppliesTo(AnnotationInfo.TargetKind.Script))
                    {
                        PushPendingAnnotationsToHead();
                        if (annotation.Name is "@tool" or "@icon" or "@static_unload")
                        {
                            // Some annotations need to be resolved and applied in the parser.
                            // The root class is not in any class, so `head->outer == nullptr`.
                            annotation.Apply(this, _head, null);
                        }
                        _head.Annotations.Add(annotation);
                    }
                    else if (annotation.AppliesTo(AnnotationInfo.TargetKind.Standalone))
                    {
                        if (_previous.Type != TokenType.Newline)
                        {
                            PushError("Expected newline after a standalone annotation.");
                        }
                        if (annotation.Name is "@export_category" or "@export_group" or "@export_subgroup")
                        {
                            _head.AddMemberGroup(annotation);
                            // This annotation must appear after script-level annotations and `class_name`/`extends`,
                            // so we stop looking for script-level stuff.
                            canHaveClassOrExtends = false;
                            break;
                        }
                        if (annotation.Name is "@warning_ignore_start" or "@warning_ignore_restore")
                        {
                            // Some annotations need to be resolved and applied in the parser.
                            annotation.Apply(this, null, null);
                        }
                        else
                        {
                            PushError("Unexpected standalone annotation.");
                        }
                    }
                    else
                    {
                        _annotationStack.Add(annotation);
                        // This annotation must appear after script-level annotations and `class_name`/`extends`,
                        // so we stop looking for script-level stuff.
                        canHaveClassOrExtends = false;
                        break;
                    }
                }
            }
            else
            {
                if (!ParseStandaloneString())
                {
                    break;
                }
            }
        }

        if (_current.Type == TokenType.ClassName || _current.Type == TokenType.Extends)
        {
            // Set range of the class to only start at extends or class_name if present.
            ResetExtents(_head, _current);
        }

        while (canHaveClassOrExtends)
        {
            // Order here doesn't matter, but there should be only one of each at most.
            switch (_current.Type)
            {
                case TokenType.ClassName:
                    PushPendingAnnotationsToHead();
                    Advance();
                    if (_head.Identifier != null)
                    {
                        PushError("\"class_name\" can only be used once.");
                    }
                    else
                    {
                        ParseClassName();
                    }
                    break;
                case TokenType.Extends:
                    PushPendingAnnotationsToHead();
                    Advance();
                    if (_head.ExtendsUsed)
                    {
                        PushError("\"extends\" can only be used once.");
                    }
                    else
                    {
                        ParseExtends();
                        EndStatement("superclass");
                    }
                    break;
                case TokenType.Eof:
                    PushPendingAnnotationsToHead();
                    canHaveClassOrExtends = false;
                    break;
                case TokenType.Literal when ParseStandaloneString():
                    // A standalone string (Godot's `if (parse_standalone_string()) break;`, else falls through).
                    break;
                default:
                    // No tokens are allowed between script annotations and class/extends.
                    canHaveClassOrExtends = false;
                    break;
            }

            if (_panicMode)
            {
                Synchronize();
            }
        }

        foreach (var annotation in _head.Annotations)
        {
            if (annotation.Name == "@abstract")
            {
                // Some annotations need to be resolved and applied in the parser.
                // The root class is not in any class, so `head->outer == nullptr`.
                annotation.Apply(this, _head, null);
            }
        }

        // When the only thing needed is the class name, icon, and abstractness; we don't need to parse the whole file.
        // It really speed up the call to `GDScriptLanguage::get_global_class_name()` especially for large script.
        if (!_parseBody)
        {
            return;
        }

        ParseClassBody(true);

        _head.EndLine = _current.EndLine;
        _head.EndColumn = _current.EndColumn;
        _head.EndOffset = _current.EndOffset;

        CompleteExtents(_head);

        var comments = _tokenizer!.Comments;

        var maxLine = _head.EndLine;
        if (_head.Members.Count > 0)
        {
            maxLine = Math.Min(_maxScriptDocLine, _head.Members[0].GetLine() - 1);
        }

        var docLine = 0;
        while (docLine <= maxLine)
        {
            // Find the start.
            if (comments.TryGetValue(docLine, out var comment) && comment.NewLine && comment.Comment.StartsWith("##", StringComparison.Ordinal))
            {
                // Find the end.
                while (docLine + 1 <= maxLine && comments.TryGetValue(docLine + 1, out var next) && next.NewLine
                    && next.Comment.StartsWith("##", StringComparison.Ordinal))
                {
                    docLine++;
                }
                _head.DocData = ParseClassDocComment(docLine);
                break;
            }
            docLine++;
        }

        if (!Check(TokenType.Eof))
        {
            PushError("Expected end of file.");
        }

        ClearUnusedAnnotations();
    }

    /// <summary>Godot's <c>GDScript::canonicalize_path</c>.</summary>
    private static string CanonicalizePath(string path) =>
        GodotString.GetExtension(path) == "gdc" ? GodotString.GetBasename(path) + ".gd" : path;

    public ClassNode? FindClass(string qualifiedName)
    {
        var head = _head!;
        var first = qualifiedName.Split("::")[0];

        string[] classNames = [];
        ClassNode? result = null;
        // Empty initial name means start at the head.
        if (first.Length == 0 || (head.Identifier != null && first == head.Identifier.Name))
        {
            classNames = qualifiedName.Split("::");
            result = head;
        }
        else if (qualifiedName.StartsWith(_scriptPath, StringComparison.Ordinal))
        {
            // Script path could have a class path separator("::") in it.
            classNames = qualifiedName[_scriptPath.Length..].Split("::");
            result = head;
        }
        else if (head.HasMember(first))
        {
            classNames = qualifiedName.Split("::");
            var member = head.GetMember(first);
            if (member.Type == ClassNode.Member.MemberType.Class)
            {
                result = member.MClass;
            }
        }

        // Starts at index 1 because index 0 was handled above.
        for (var i = 1; result != null && i < classNames.Length; i++)
        {
            var currentName = classNames[i];
            ClassNode? next = null;
            if (result.HasMember(currentName))
            {
                var member = result.GetMember(currentName);
                if (member.Type == ClassNode.Member.MemberType.Class)
                {
                    next = member.MClass;
                }
            }
            result = next;
        }

        return result;
    }

    public bool HasClass(ClassNode @class)
    {
        var head = _head!;
        if (head.Fqcn.Length == 0 && @class.Fqcn.Split("::")[0].Length == 0)
        {
            return @class == head;
        }
        if (@class.Fqcn.StartsWith(head.Fqcn, StringComparison.Ordinal))
        {
            return FindClass(@class.Fqcn[head.Fqcn.Length..]) == @class;
        }

        return false;
    }

    private ClassNode ParseClass(bool isStatic)
    {
        var nClass = AllocNode<ClassNode>();

        MakeCompletionContext(CompletionType.Declaration, nClass);

        var previousClass = _currentClass;
        _currentClass = nClass;
        nClass.Outer = previousClass;

        if (Consume(TokenType.Identifier, "Expected identifier for the class name after \"class\"."))
        {
            nClass.Identifier = ParseIdentifier();
            if (nClass.Outer != null)
            {
                var fqcn = nClass.Outer.Fqcn;
                if (fqcn.Length == 0)
                {
                    fqcn = CanonicalizePath(_scriptPath);
                }
                nClass.Fqcn = fqcn + "::" + nClass.Identifier!.Name;
            }
            else
            {
                nClass.Fqcn = nClass.Identifier!.Name;
            }
        }

        if (Match(TokenType.Extends))
        {
            ParseExtends();
        }

        Consume(TokenType.Colon, "Expected \":\" after class declaration.");

        var multiline = Match(TokenType.Newline);

        if (multiline && !Consume(TokenType.Indent, "Expected indented block after class declaration."))
        {
            _currentClass = previousClass;
            CompleteExtents(nClass);
            return nClass;
        }

        if (Match(TokenType.Extends))
        {
            if (nClass.ExtendsUsed)
            {
                PushError("Cannot use \"extends\" more than once in the same class.");
            }
            ParseExtends();
            EndStatement("superclass");
        }

        ParseClassBody(multiline);
        CompleteExtents(nClass);

        if (multiline)
        {
            Consume(TokenType.Dedent, "Missing unindent at the end of the class body.");
        }

        _currentClass = previousClass;
        return nClass;
    }

    private void ParseClassName()
    {
        if (Consume(TokenType.Identifier, "Expected identifier for the global class name after \"class_name\"."))
        {
            _currentClass!.Identifier = ParseIdentifier();
            _currentClass.Fqcn = _currentClass.Identifier!.Name;
        }

        if (_scriptPath.StartsWith("res://", StringComparison.Ordinal) && _scriptPath.Contains("::", StringComparison.Ordinal))
        {
            PushError("\"class_name\" isn't allowed in built-in scripts.");
        }

        MakeCompletionContext(CompletionType.Declaration, _currentClass);

        if (Match(TokenType.Extends))
        {
            // Allow extends on the same line.
            ParseExtends();
            EndStatement("superclass");
        }
        else
        {
            EndStatement("class_name statement");
        }
    }

    private void ParseExtends()
    {
        _currentClass!.ExtendsUsed = true;
        _currentClass.ExtendsStartLine = _previous.StartLine;
        _currentClass.ExtendsStartColumn = _previous.StartColumn;
        _currentClass.ExtendsStartOffset = _previous.StartOffset;

        var chainIndex = 0;

        if (Match(TokenType.Literal))
        {
            if (_previous.Literal.Type != VariantType.String)
            {
                PushError($"Only strings or identifiers can be used after \"extends\", found \"{Variant.GetTypeName(_previous.Literal.Type)}\" instead.");
            }
            _currentClass.ExtendsPath = _previous.Literal.ToString();

            if (!Match(TokenType.Period))
            {
                SetExtendsEnd();
                return;
            }
        }

        MakeCompletionContext(CompletionType.InheritType, _currentClass, chainIndex++);

        if (!Consume(TokenType.Identifier, "Expected superclass name after \"extends\"."))
        {
            SetExtendsEnd();
            return;
        }
        _currentClass.Extends.Add(ParseIdentifier()!);

        while (Match(TokenType.Period))
        {
            MakeCompletionContext(CompletionType.InheritType, _currentClass, chainIndex++);
            if (!Consume(TokenType.Identifier, "Expected superclass name after \".\"."))
            {
                SetExtendsEnd();
                return;
            }
            _currentClass.Extends.Add(ParseIdentifier()!);
        }

        SetExtendsEnd();
    }

    private void SetExtendsEnd()
    {
        _currentClass!.ExtendsEndLine = _previous.EndLine;
        _currentClass.ExtendsEndColumn = _previous.EndColumn;
        _currentClass.ExtendsEndOffset = _previous.EndOffset;
    }

    private void ParseClassMember<T>(Func<bool, T?> parseFunction, AnnotationInfo.TargetKind target, string memberKind, bool isStatic = false)
        where T : Node
    {
        Advance();

        // Consume annotations.
        var annotations = new List<AnnotationNode>();
        while (_annotationStack.Count > 0)
        {
            var lastAnnotation = _annotationStack[^1];
            if (lastAnnotation.AppliesTo(target))
            {
                annotations.Insert(0, lastAnnotation);
                _annotationStack.RemoveAt(_annotationStack.Count - 1);
            }
            else
            {
                PushError($"Annotation \"{lastAnnotation.Name}\" cannot be applied to a {memberKind}.");
                ClearUnusedAnnotations();
            }
        }

        var member = parseFunction(isStatic);
        if (member == null)
        {
            return;
        }

        var docCommentLine = member.StartLine - 1;

        foreach (var annotation in annotations)
        {
            member.Annotations.Add(annotation);
            if (annotation.StartLine <= docCommentLine)
            {
                docCommentLine = annotation.StartLine - 1;
            }
        }

        if (member is ClassNode classMember)
        {
            if (HasComment(member.StartLine, true))
            {
                // Inline doc comment.
                classMember.DocData = ParseClassDocComment(member.StartLine, true);
            }
            else if (HasComment(docCommentLine, true) && _tokenizer!.Comments[docCommentLine].NewLine)
            {
                // Normal doc comment. Don't check `min_member_doc_line` because a class ends parsing after its members.
                // This may not work correctly for cases like `var a; class B`, but it doesn't matter in practice.
                classMember.DocData = ParseClassDocComment(docCommentLine);
            }
        }
        else
        {
            MemberDocData? docData = null;
            if (HasComment(member.StartLine, true))
            {
                // Inline doc comment.
                docData = ParseDocComment(member.StartLine, true);
            }
            else if (docCommentLine >= _minMemberDocLine && HasComment(docCommentLine, true) && _tokenizer!.Comments[docCommentLine].NewLine)
            {
                // Normal doc comment.
                docData = ParseDocComment(docCommentLine);
            }
            if (docData != null)
            {
                SetMemberDocData(member, docData);
            }
        }

        _minMemberDocLine = member.EndLine + 1; // Prevent multiple members from using the same doc comment.

        var identifier = GetMemberIdentifier(member);
        if (identifier != null)
        {
            if (identifier.Name.Length > 0)
            {
                // Enums may be unnamed.
                if (_currentClass!.MembersIndices.ContainsKey(identifier.Name))
                {
                    PushError($"{GodotString.Capitalize(memberKind)} \"{identifier.Name}\" has the same name as a previously declared {_currentClass.GetMember(identifier.Name).GetTypeName()}.", identifier);
                }
                else
                {
                    AddClassMember(member);
                }
            }
            else
            {
                AddClassMember(member);
            }
        }
    }

    private static IdentifierNode? GetMemberIdentifier(Node member) => member switch
    {
        ClassNode c => c.Identifier,
        ConstantNode c => c.Identifier,
        FunctionNode f => f.Identifier,
        SignalNode s => s.Identifier,
        VariableNode v => v.Identifier,
        EnumNode e => e.Identifier,
        _ => null,
    };

    private static void SetMemberDocData(Node member, MemberDocData docData)
    {
        switch (member)
        {
            case ConstantNode c:
                c.DocData = docData;
                break;
            case FunctionNode f:
                f.DocData = docData;
                break;
            case SignalNode s:
                s.DocData = docData;
                break;
            case VariableNode v:
                v.DocData = docData;
                break;
            case EnumNode e:
                e.DocData = docData;
                break;
        }
    }

    private void AddClassMember(Node member)
    {
        switch (member)
        {
            case ClassNode c:
                _currentClass!.AddMember(c);
                break;
            case ConstantNode c:
                _currentClass!.AddMember(c);
                break;
            case FunctionNode f:
                _currentClass!.AddMember(f);
                break;
            case SignalNode s:
                _currentClass!.AddMember(s);
                break;
            case VariableNode v:
                _currentClass!.AddMember(v);
                break;
            case EnumNode e:
                _currentClass!.AddMember(e);
                break;
        }
    }

    private void ParseClassBody(bool isMultiline)
    {
        var classEnd = false;
        var nextIsStatic = false;
        while (!classEnd && !IsAtEnd())
        {
            var token = _current;
            switch (token.Type)
            {
                case TokenType.Var:
                    ParseClassMember(ParseVariable, AnnotationInfo.TargetKind.Variable, "variable", nextIsStatic);
                    if (nextIsStatic)
                    {
                        _currentClass!.HasStaticData = true;
                    }
                    break;
                case TokenType.Const:
                    ParseClassMember(ParseConstant, AnnotationInfo.TargetKind.Constant, "constant");
                    break;
                case TokenType.Signal:
                    ParseClassMember(ParseSignal, AnnotationInfo.TargetKind.Signal, "signal");
                    break;
                case TokenType.Func:
                    ParseClassMember(ParseFunction, AnnotationInfo.TargetKind.Function, "function", nextIsStatic);
                    break;
                case TokenType.Class:
                    ParseClassMember(ParseClass, AnnotationInfo.TargetKind.Class, "class");
                    break;
                case TokenType.Enum:
                    ParseClassMember(ParseEnum, AnnotationInfo.TargetKind.None, "enum");
                    break;
                case TokenType.Static:
                    Advance();
                    nextIsStatic = true;
                    if (!Check(TokenType.Func) && !Check(TokenType.Var))
                    {
                        PushError("Expected \"func\" or \"var\" after \"static\".");
                    }
                    break;
                case TokenType.Annotation:
                {
                    Advance();

                    // Check for class-level and standalone annotations.
                    var annotation = ParseAnnotation(AnnotationInfo.TargetKind.ClassLevel | AnnotationInfo.TargetKind.Standalone);
                    if (annotation != null)
                    {
                        if (annotation.AppliesTo(AnnotationInfo.TargetKind.Standalone))
                        {
                            if (_previous.Type != TokenType.Newline)
                            {
                                PushError("Expected newline after a standalone annotation.");
                            }
                            if (annotation.Name is "@export_category" or "@export_group" or "@export_subgroup")
                            {
                                _currentClass!.AddMemberGroup(annotation);
                            }
                            else if (annotation.Name is "@warning_ignore_start" or "@warning_ignore_restore")
                            {
                                // Some annotations need to be resolved and applied in the parser.
                                annotation.Apply(this, null, null);
                            }
                            else
                            {
                                PushError("Unexpected standalone annotation.");
                            }
                        }
                        else
                        {
                            // `AnnotationInfo::CLASS_LEVEL`.
                            _annotationStack.Add(annotation);
                        }
                    }
                    break;
                }
                case TokenType.Pass:
                    Advance();
                    EndStatement("\"pass\"");
                    break;
                case TokenType.Dedent:
                    classEnd = true;
                    break;
                case TokenType.Literal when ParseStandaloneString():
                    // A standalone string (Godot's `if (parse_standalone_string()) break;`, else falls through).
                    break;
                default:
                    // Display a completion with identifiers.
                    MakeCompletionContext(CompletionType.Identifier, null);
                    Advance();
                    switch (_previous.GetIdentifier())
                    {
                        case "export":
                            PushError("The \"export\" keyword was removed in Godot 4. Use an export annotation (\"@export\", \"@export_range\", etc.) instead.");
                            break;
                        case "tool":
                            PushError("The \"tool\" keyword was removed in Godot 4. Use the \"@tool\" annotation instead.");
                            break;
                        case "onready":
                            PushError("The \"onready\" keyword was removed in Godot 4. Use the \"@onready\" annotation instead.");
                            break;
                        case "remote":
                            PushError("The \"remote\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"any_peer\" instead.");
                            break;
                        case "remotesync":
                            PushError("The \"remotesync\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"any_peer\" and \"call_local\" instead.");
                            break;
                        case "puppet":
                            PushError("The \"puppet\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"authority\" instead.");
                            break;
                        case "puppetsync":
                            PushError("The \"puppetsync\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"authority\" and \"call_local\" instead.");
                            break;
                        case "master":
                            PushError("The \"master\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"any_peer\" and perform a check inside the function instead.");
                            break;
                        case "mastersync":
                            PushError("The \"mastersync\" keyword was removed in Godot 4. Use the \"@rpc\" annotation with \"any_peer\" and \"call_local\", and perform a check inside the function instead.");
                            break;
                        default:
                            PushError($"Unexpected {_previous.GetDebugName()} in class body.");
                            break;
                    }
                    break;
            }
            if (token.Type != TokenType.Static)
            {
                nextIsStatic = false;
            }
            if (_panicMode)
            {
                Synchronize();
            }
            if (!isMultiline)
            {
                classEnd = true;
            }
        }
    }

    private VariableNode? ParseVariable(bool isStatic) => ParseVariable(isStatic, true);

    private VariableNode? ParseVariable(bool isStatic, bool allowProperty)
    {
        var variable = AllocNode<VariableNode>();

        MakeCompletionContext(CompletionType.Declaration, variable);

        if (!Consume(TokenType.Identifier, "Expected variable name after \"var\"."))
        {
            CompleteExtents(variable);
            return null;
        }

        variable.Identifier = ParseIdentifier();
        variable.ExportInfo.Name = variable.Identifier!.Name;
        variable.IsStatic = isStatic;

        if (Match(TokenType.Colon))
        {
            if (Check(TokenType.Newline))
            {
                if (allowProperty)
                {
                    Advance();
                    return ParseProperty(variable, true);
                }
                PushError("Expected type after \":\"");
                CompleteExtents(variable);
                return null;
            }
            if (Check(TokenType.Equal))
            {
                // Infer type.
                variable.InferDatatype = true;
            }
            else
            {
                if (allowProperty)
                {
                    MakeCompletionContext(CompletionType.PropertyDeclarationOrType, variable);
                    if (Check(TokenType.Identifier))
                    {
                        // Check if get or set.
                        if (_current.GetIdentifier() is "get" or "set")
                        {
                            return ParseProperty(variable, false);
                        }
                    }
                }

                // Parse type.
                variable.DatatypeSpecifier = ParseType();
            }
        }

        if (Match(TokenType.Equal))
        {
            // Initializer.
            variable.Initializer = ParseExpression(false);
            if (variable.Initializer == null)
            {
                PushError("Expected expression for variable initial value after \"=\".");
            }
            variable.Assignments++;
        }

        if (allowProperty && Match(TokenType.Colon))
        {
            if (Match(TokenType.Newline))
            {
                return ParseProperty(variable, true);
            }
            return ParseProperty(variable, false);
        }

        CompleteExtents(variable);
        EndStatement("variable declaration");

        return variable;
    }

    private VariableNode? ParseProperty(VariableNode variable, bool needIndent)
    {
        if (needIndent)
        {
            if (!Consume(TokenType.Indent, "Expected indented block for property after \":\"."))
            {
                CompleteExtents(variable);
                return null;
            }
        }

        var property = variable;

        MakeCompletionContext(CompletionType.PropertyDeclaration, property);

        if (!Consume(TokenType.Identifier, "Expected \"get\" or \"set\" for property declaration."))
        {
            CompleteExtents(variable);
            return null;
        }

        var function = ParseIdentifier()!;

        if (Check(TokenType.Equal))
        {
            variable.Property = VariableNode.PropertyStyle.Setget;
        }
        else
        {
            variable.Property = VariableNode.PropertyStyle.Inline;
            if (!needIndent)
            {
                PushError("Property with inline code must go to an indented block.");
            }
        }

        var getterUsed = false;
        var setterUsed = false;

        // Run with a loop because order doesn't matter.
        for (var i = 0; i < 2; i++)
        {
            if (function.Name == "set")
            {
                if (setterUsed)
                {
                    PushError("Properties can only have one setter.");
                }
                else
                {
                    ParsePropertySetter(property);
                    setterUsed = true;
                }
            }
            else if (function.Name == "get")
            {
                if (getterUsed)
                {
                    PushError("Properties can only have one getter.");
                }
                else
                {
                    ParsePropertyGetter(property);
                    getterUsed = true;
                }
            }
            else
            {
                // TODO: Update message to only have the missing one if it's the case.
                PushError("Expected \"get\" or \"set\" for property declaration.");
            }

            if (i == 0 && variable.Property == VariableNode.PropertyStyle.Setget)
            {
                if (Match(TokenType.Comma))
                {
                    // Consume potential newline.
                    if (Match(TokenType.Newline))
                    {
                        if (!needIndent)
                        {
                            PushError("Inline setter/getter setting cannot span across multiple lines (use \"\\\\\"\" if needed).");
                        }
                    }
                }
                else
                {
                    break;
                }
            }

            if (!Match(TokenType.Identifier))
            {
                break;
            }
            function = ParseIdentifier()!;
        }
        CompleteExtents(variable);

        if (variable.Property == VariableNode.PropertyStyle.Setget)
        {
            EndStatement("property declaration");
        }

        if (needIndent)
        {
            Consume(TokenType.Dedent, "Expected end of indented block for property.");
        }
        return property;
    }

    private void ParsePropertySetter(VariableNode variable)
    {
        switch (variable.Property)
        {
            case VariableNode.PropertyStyle.Inline:
            {
                var function = AllocNode<FunctionNode>();
                var identifier = AllocNode<IdentifierNode>();
                SetSyntheticExtents(identifier);
                CompleteExtents(identifier);
                identifier.Name = "@" + variable.Identifier!.Name + "_setter";
                function.Identifier = identifier;
                function.IsStatic = variable.IsStatic;

                Consume(TokenType.ParenthesisOpen, "Expected \"(\" after \"set\".");

                var parameter = AllocNode<ParameterNode>();
                if (Consume(TokenType.Identifier, "Expected parameter name after \"(\"."))
                {
                    ResetExtents(parameter, _previous);
                    variable.SetterParameter = ParseIdentifier();
                    parameter.Identifier = variable.SetterParameter;
                    function.ParametersIndices[parameter.Identifier!.Name] = 0;
                    function.Parameters.Add(parameter);
                }
                CompleteExtents(parameter);

                Consume(TokenType.ParenthesisClose, "Expected \")\" after parameter name.");
                Consume(TokenType.Colon, "Expected \":\" after \")\".");

                SetHeaderEnd(function);

                var previousFunction = _currentFunction;
                _currentFunction = function;
                if (variable.SetterParameter != null)
                {
                    var body = AllocNode<SuiteNode>();
                    body.AddLocal(parameter, function);
                    function.Body = ParseSuite("setter declaration", body);
                    variable.Setter = function;
                }
                _currentFunction = previousFunction;
                CompleteExtents(function);
                break;
            }
            case VariableNode.PropertyStyle.Setget:
                Consume(TokenType.Equal, "Expected \"=\" after \"set\"");
                MakeCompletionContext(CompletionType.PropertyMethod, variable);
                if (Consume(TokenType.Identifier, "Expected setter function name after \"=\"."))
                {
                    variable.SetterPointer = ParseIdentifier();
                }
                break;
            case VariableNode.PropertyStyle.None:
                break; // Unreachable.
        }
    }

    private void ParsePropertyGetter(VariableNode variable)
    {
        switch (variable.Property)
        {
            case VariableNode.PropertyStyle.Inline:
            {
                var function = AllocNode<FunctionNode>();

                if (Match(TokenType.ParenthesisOpen))
                {
                    Consume(TokenType.ParenthesisClose, "Expected \")\" after \"get(\".");
                    Consume(TokenType.Colon, "Expected \":\" after \"get()\".");
                }
                else
                {
                    Consume(TokenType.Colon, "Expected \":\" or \"(\" after \"get\".");
                }

                SetHeaderEnd(function);

                var identifier = AllocNode<IdentifierNode>();
                SetSyntheticExtents(identifier);
                CompleteExtents(identifier);
                identifier.Name = "@" + variable.Identifier!.Name + "_getter";
                function.Identifier = identifier;
                function.IsStatic = variable.IsStatic;

                var previousFunction = _currentFunction;
                _currentFunction = function;

                var body = AllocNode<SuiteNode>();
                function.Body = ParseSuite("getter declaration", body);
                variable.Getter = function;

                _currentFunction = previousFunction;
                CompleteExtents(function);
                break;
            }
            case VariableNode.PropertyStyle.Setget:
                Consume(TokenType.Equal, "Expected \"=\" after \"get\"");
                MakeCompletionContext(CompletionType.PropertyMethod, variable);
                if (Consume(TokenType.Identifier, "Expected getter function name after \"=\"."))
                {
                    variable.GetterPointer = ParseIdentifier();
                }
                break;
            case VariableNode.PropertyStyle.None:
                break; // Unreachable.
        }
    }

    private ConstantNode? ParseConstant(bool isStatic)
    {
        var constant = AllocNode<ConstantNode>();

        MakeCompletionContext(CompletionType.Declaration, constant);

        if (!Consume(TokenType.Identifier, "Expected constant name after \"const\"."))
        {
            CompleteExtents(constant);
            return null;
        }

        constant.Identifier = ParseIdentifier();

        if (Match(TokenType.Colon))
        {
            if (Check(TokenType.Equal))
            {
                // Infer type.
                constant.InferDatatype = true;
            }
            else
            {
                // Parse type.
                constant.DatatypeSpecifier = ParseType();
            }
        }

        if (Consume(TokenType.Equal, "Expected initializer after constant name."))
        {
            // Initializer.
            constant.Initializer = ParseExpression(false);

            if (constant.Initializer == null)
            {
                PushError("Expected initializer expression for constant.");
                CompleteExtents(constant);
                return null;
            }
        }
        else
        {
            CompleteExtents(constant);
            return null;
        }

        CompleteExtents(constant);
        EndStatement("constant declaration");

        return constant;
    }

    private ParameterNode? ParseParameter()
    {
        if (!Consume(TokenType.Identifier, "Expected parameter name."))
        {
            return null;
        }

        var parameter = AllocNode<ParameterNode>();
        parameter.Identifier = ParseIdentifier();

        if (Match(TokenType.Colon))
        {
            if (Check(TokenType.Equal))
            {
                // Infer type.
                parameter.InferDatatype = true;
            }
            else
            {
                // Parse type.
                MakeCompletionContext(CompletionType.TypeName, parameter);
                parameter.DatatypeSpecifier = ParseType();
            }
        }

        if (Match(TokenType.Equal))
        {
            // Default value.
            parameter.Initializer = ParseExpression(false);
        }

        CompleteExtents(parameter);
        return parameter;
    }

    private SignalNode? ParseSignal(bool isStatic)
    {
        var signal = AllocNode<SignalNode>();

        MakeCompletionContext(CompletionType.Declaration, signal);

        if (!Consume(TokenType.Identifier, "Expected signal name after \"signal\"."))
        {
            CompleteExtents(signal);
            return null;
        }

        signal.Identifier = ParseIdentifier();

        if (Check(TokenType.ParenthesisOpen))
        {
            PushMultiline(true);
            Advance();
            do
            {
                if (Check(TokenType.ParenthesisClose))
                {
                    // Allow for trailing comma.
                    break;
                }

                var parameter = ParseParameter();
                if (parameter == null)
                {
                    PushError("Expected signal parameter name.");
                    break;
                }
                if (parameter.Initializer != null)
                {
                    PushError("Signal parameters cannot have a default value.");
                }
                if (signal.ParametersIndices.ContainsKey(parameter.Identifier!.Name))
                {
                    PushError($"Parameter with name \"{parameter.Identifier.Name}\" was already declared for this signal.");
                }
                else
                {
                    signal.ParametersIndices[parameter.Identifier.Name] = signal.Parameters.Count;
                    signal.Parameters.Add(parameter);
                }
            }
            while (Match(TokenType.Comma) && !IsAtEnd());

            PopMultiline();
            Consume(TokenType.ParenthesisClose, "Expected closing \")\" after signal parameters.");
        }

        CompleteExtents(signal);
        EndStatement("signal declaration");

        return signal;
    }

    private EnumNode? ParseEnum(bool isStatic)
    {
        var enumNode = AllocNode<EnumNode>();
        var named = false;

        MakeCompletionContext(CompletionType.Declaration, enumNode);

        if (Match(TokenType.Identifier))
        {
            enumNode.Identifier = ParseIdentifier();
            named = true;
        }

        PushMultiline(true);
        Consume(TokenType.BraceOpen, $"Expected \"{{\" after {(named ? "enum name" : "\"enum\"")}.");
        var minEnumValueDocLine = _previous.EndLine + 1;

        var elements = new Dictionary<string, int>(StringComparer.Ordinal);

        do
        {
            if (Check(TokenType.BraceClose))
            {
                break; // Allow trailing comma.
            }
            if (Consume(TokenType.Identifier, "Expected identifier for enum key."))
            {
                var identifier = ParseIdentifier()!;

                var item = new EnumNode.Value
                {
                    Identifier = identifier,
                    ParentEnum = enumNode,
                    Line = _previous.StartLine,
                    StartColumn = _previous.StartColumn,
                    EndColumn = _previous.EndColumn,
                };

                if (elements.TryGetValue(identifier.Name, out var elementLine))
                {
                    PushError($"Name \"{identifier.Name}\" was already in this enum (at line {elementLine}).", identifier);
                }
                else if (!named)
                {
                    if (_currentClass!.MembersIndices.ContainsKey(identifier.Name))
                    {
                        PushError($"Name \"{identifier.Name}\" is already used as a class {_currentClass.GetMember(identifier.Name).GetTypeName()}.");
                    }
                }

                elements[identifier.Name] = item.Line;

                if (Match(TokenType.Equal))
                {
                    var value = ParseExpression(false);
                    if (value == null)
                    {
                        PushError("Expected expression value after \"=\".");
                    }
                    item.CustomValue = value;
                }

                item.Index = enumNode.Values.Count;
                enumNode.Values.Add(item);
                if (!named)
                {
                    // Add as member of current class.
                    _currentClass!.AddMember(item);
                }
            }
        }
        while (Match(TokenType.Comma));

        // Enum values documentation.
        for (var i = 0; i < enumNode.Values.Count; i++)
        {
            var enumValueLine = enumNode.Values[i].Line;
            var docCommentLine = enumValueLine - 1;

            var docData = new MemberDocData();
            if (HasComment(enumValueLine, true))
            {
                // Inline doc comment.
                if (i == enumNode.Values.Count - 1 || enumNode.Values[i + 1].Line > enumValueLine)
                {
                    docData = ParseDocComment(enumValueLine, true);
                }
            }
            else if (docCommentLine >= minEnumValueDocLine && HasComment(docCommentLine, true) && _tokenizer!.Comments[docCommentLine].NewLine)
            {
                // Normal doc comment.
                docData = ParseDocComment(docCommentLine);
            }

            if (named)
            {
                enumNode.Values[i].DocData = docData;
            }
            else
            {
                _currentClass!.SetEnumValueDocData(enumNode.Values[i].Identifier!.Name, docData);
            }

            minEnumValueDocLine = enumValueLine + 1; // Prevent multiple enum values from using the same doc comment.
        }

        PopMultiline();
        Consume(TokenType.BraceClose, "Expected closing \"}\" for enum.");
        CompleteExtents(enumNode);
        EndStatement("enum");

        return enumNode;
    }

    private bool ParseFunctionSignature(FunctionNode function, SuiteNode body, string type, int signatureStart)
    {
        if (!Check(TokenType.ParenthesisClose) && !IsAtEnd())
        {
            var defaultUsed = false;
            do
            {
                if (Check(TokenType.ParenthesisClose))
                {
                    // Allow for trailing comma.
                    break;
                }

                var isRest = false;
                if (Match(TokenType.PeriodPeriodPeriod))
                {
                    isRest = true;
                }

                var parameter = ParseParameter();
                if (parameter == null)
                {
                    break;
                }

                if (function.IsVararg())
                {
                    PushError("Cannot have parameters after the rest parameter.");
                    continue;
                }

                if (parameter.Initializer != null)
                {
                    if (isRest)
                    {
                        PushError("The rest parameter cannot have a default value.");
                        continue;
                    }
                    defaultUsed = true;
                }
                else
                {
                    if (defaultUsed && !isRest)
                    {
                        PushError("Cannot have mandatory parameters after optional parameters.");
                        continue;
                    }
                }

                if (function.ParametersIndices.ContainsKey(parameter.Identifier!.Name))
                {
                    PushError($"Parameter with name \"{parameter.Identifier.Name}\" was already declared for this {type}.");
                }
                else if (isRest)
                {
                    function.RestParameter = parameter;
                    body.AddLocal(parameter, _currentFunction);
                }
                else
                {
                    function.ParametersIndices[parameter.Identifier.Name] = function.Parameters.Count;
                    function.Parameters.Add(parameter);
                    body.AddLocal(parameter, _currentFunction);
                }
            }
            while (Match(TokenType.Comma));
        }

        PopMultiline();
        Consume(TokenType.ParenthesisClose, $"Expected closing \")\" after {type} parameters.");

        if (Match(TokenType.ForwardArrow))
        {
            MakeCompletionContext(CompletionType.TypeNameOrVoid, function);
            function.ReturnType = ParseType(true);
            if (function.ReturnType == null)
            {
                PushError("Expected return type or \"void\" after \"->\".");
            }
        }

        if (function.SourceLambda == null && function.Identifier != null && function.Identifier.Name == StaticInitName)
        {
            if (!function.IsStatic)
            {
                PushError("Static constructor must be declared static.");
            }
            if (function.Parameters.Count > 0 || function.IsVararg())
            {
                PushError("Static constructor cannot have parameters.");
            }
            _currentClass!.HasStaticData = true;
        }

        if (type == "function" && signatureStart != -1)
        {
            var signatureEndPos = _tokenizer!.CurrentPosition - 1;
            function.Signature = GodotString.StripEdges(SubstringOfSource(signatureStart, signatureEndPos - signatureStart), false, true);
        }

        function.HeaderEndLine = _previous.EndLine;
        function.HeaderEndColumn = _previous.EndColumn;
        function.HeaderEndOffset = _previous.EndOffset;

        // TODO: Improve token consumption so it synchronizes to a statement boundary. This way we can get into the function body with unrecognized tokens.
        if (type == "lambda")
        {
            return Consume(TokenType.Colon, "Expected \":\" after lambda declaration.");
        }
        // The colon may not be present in the case of abstract functions.
        return Match(TokenType.Colon);
    }

    // The source between two code point positions (Godot's String::substr on its UTF-32 source).
    private string SubstringOfSource(int start, int length)
    {
        var source = _tokenizer!.SourceCode;
        var builder = new StringBuilder();
        var index = 0;
        foreach (var rune in source.EnumerateRunes())
        {
            if (index >= start + length)
            {
                break;
            }
            if (index >= start)
            {
                builder.Append(rune);
            }
            index++;
        }
        return builder.ToString();
    }

    private FunctionNode? ParseFunction(bool isStatic)
    {
        var function = AllocNode<FunctionNode>();
        function.IsStatic = isStatic;

        MakeCompletionContext(CompletionType.OverrideMethod, function);

        // The signature is something like `(a: int, b: int = 0) -> void`.
        // We start one token earlier, since the parser looks one token ahead.
        var signatureStartPos = _tokenizer!.CurrentPosition;

        if (!Consume(TokenType.Identifier, "Expected function name after \"func\"."))
        {
            CompleteExtents(function);
            return null;
        }

        var previousFunction = _currentFunction;
        _currentFunction = function;

        function.Identifier = ParseIdentifier();

        var body = AllocNode<SuiteNode>();

        var previousSuite = _currentSuite;
        _currentSuite = body;

        PushMultiline(true);
        Consume(TokenType.ParenthesisOpen, "Expected opening \"(\" after function name.");

        var hasBody = ParseFunctionSignature(function, body, "function", signatureStartPos);

        _currentSuite = previousSuite;

        function.MinLocalDocLine = _previous.EndLine + 1;

        if (!hasBody)
        {
            // Abstract functions do not have a body.
            EndStatement("bodyless function declaration");
            ResetExtents(body, _current);
            CompleteExtents(body);
            function.Body = body;
        }
        else
        {
            function.Body = ParseSuite("function declaration", body);
        }

        _currentFunction = previousFunction;
        CompleteExtents(function);
        return function;
    }

    private AnnotationNode? ParseAnnotation(AnnotationInfo.TargetKind validTargets)
    {
        var annotation = AllocNode<AnnotationNode>();

        annotation.Name = _previous.Literal.ToString();

        MakeCompletionContext(CompletionType.Annotation, annotation);

        var valid = true;

        if (!ValidAnnotations.ContainsKey(annotation.Name))
        {
            switch (annotation.Name)
            {
                case "@deprecated":
                    PushError("\"@deprecated\" annotation does not exist. Use \"## @deprecated: Reason here.\" instead.");
                    break;
                case "@experimental":
                    PushError("\"@experimental\" annotation does not exist. Use \"## @experimental: Reason here.\" instead.");
                    break;
                case "@tutorial":
                    PushError("\"@tutorial\" annotation does not exist. Use \"## @tutorial(Title): https://example.com\" instead.");
                    break;
                default:
                    PushError($"Unrecognized annotation: \"{annotation.Name}\".");
                    break;
            }
            valid = false;
        }

        if (valid)
        {
            annotation.Info = ValidAnnotations[annotation.Name];

            if (!annotation.AppliesTo(validTargets))
            {
                if (annotation.AppliesTo(AnnotationInfo.TargetKind.Script))
                {
                    PushError($"Annotation \"{annotation.Name}\" must be at the top of the script, before \"extends\" and \"class_name\".");
                }
                else
                {
                    PushError($"Annotation \"{annotation.Name}\" is not allowed in this level.");
                }
                valid = false;
            }
        }

        if (Check(TokenType.ParenthesisOpen))
        {
            PushMultiline(true);
            Advance();
            // Arguments.
            PushCompletionCall(annotation);
            var argumentIndex = 0;
            do
            {
                MakeCompletionContext(CompletionType.AnnotationArguments, annotation, argumentIndex);
                SetLastCompletionCallArg(argumentIndex);
                if (Check(TokenType.ParenthesisClose))
                {
                    // Allow for trailing comma.
                    break;
                }

                var argument = ParseExpression(false);

                if (argument == null)
                {
                    PushError("Expected expression as the annotation argument.");
                    valid = false;
                }
                else
                {
                    annotation.Arguments.Add(argument);

                    if (argument.Type == NodeType.Literal)
                    {
                        OverrideCompletionContext(argument, CompletionType.AnnotationArguments, annotation, argumentIndex);
                    }
                }

                argumentIndex++;
            }
            while (Match(TokenType.Comma));

            PopMultiline();
            Consume(TokenType.ParenthesisClose, "Expected \")\" after annotation arguments.");
            PopCompletionCall();
        }
        CompleteExtents(annotation);

        Match(TokenType.Newline); // Newline after annotation is optional.

        if (valid)
        {
            valid = ValidateAnnotationArguments(annotation);
        }

        return valid ? annotation : null;
    }

    private void ClearUnusedAnnotations()
    {
        foreach (var annotation in _annotationStack)
        {
            PushError($"Annotation \"{annotation.Name}\" does not precede a valid target, so it will have no effect.", annotation);
        }

        _annotationStack.Clear();
    }

    private SuiteNode ParseSuite(string context, SuiteNode? suiteNode = null, bool forLambda = false)
    {
        var suite = suiteNode ?? AllocNode<SuiteNode>();
        suite.ParentBlock = _currentSuite;
        suite.ParentFunction = _currentFunction;
        _currentSuite = suite;

        if (!forLambda && suite.ParentBlock != null && suite.ParentBlock.IsInLoop)
        {
            // Do not reset to false if true is set before calling parse_suite().
            suite.IsInLoop = true;
        }

        var multiline = false;

        if (Match(TokenType.Newline))
        {
            multiline = true;
        }

        if (multiline)
        {
            if (!Consume(TokenType.Indent, $"Expected indented block after {context}."))
            {
                _currentSuite = suite.ParentBlock;
                CompleteExtents(suite);
                return suite;
            }
        }
        ResetExtents(suite, _current);

        var errorCount = 0;

        do
        {
            if (IsAtEnd() || (!multiline && _previous.Type == TokenType.Semicolon && Check(TokenType.Newline)))
            {
                break;
            }
            var statement = ParseStatement();
            if (statement == null)
            {
                if (errorCount++ > 100)
                {
                    PushError("Too many statement errors.", suite);
                    break;
                }
                continue;
            }
            suite.Statements.Add(statement);

            // Register locals.
            switch (statement.Type)
            {
                case NodeType.Variable:
                {
                    var variable = (VariableNode)statement;
                    var local = _currentSuite.GetLocal(variable.Identifier!.Name);
                    if (local.Type != SuiteNode.Local.LocalType.Undefined)
                    {
                        PushError($"There is already a {local.GetName()} named \"{variable.Identifier.Name}\" declared in this scope.", variable.Identifier);
                    }
                    _currentSuite.AddLocal(variable, _currentFunction);
                    break;
                }
                case NodeType.Constant:
                {
                    var constant = (ConstantNode)statement;
                    var local = _currentSuite.GetLocal(constant.Identifier!.Name);
                    if (local.Type != SuiteNode.Local.LocalType.Undefined)
                    {
                        var name = local.Type == SuiteNode.Local.LocalType.Constant ? "constant" : "variable";
                        PushError($"There is already a {name} named \"{constant.Identifier.Name}\" declared in this scope.", constant.Identifier);
                    }
                    _currentSuite.AddLocal(constant, _currentFunction);
                    break;
                }
                default:
                    break;
            }
        }
        while ((multiline || _previous.Type == TokenType.Semicolon) && !Check(TokenType.Dedent) && !_lambdaEnded && !IsAtEnd());

        CompleteExtents(suite);

        if (multiline)
        {
            if (!_lambdaEnded)
            {
                Consume(TokenType.Dedent, $"Missing unindent at the end of {context}.");
            }
            else
            {
                Match(TokenType.Dedent);
            }
        }
        else if (_previous.Type == TokenType.Semicolon)
        {
            Consume(TokenType.Newline, $"Expected newline after \";\" at the end of {context}.");
        }

        if (forLambda)
        {
            _lambdaEnded = true;
        }
        _currentSuite = suite.ParentBlock;
        return suite;
    }

    private Node? ParseStatement()
    {
        Node? result = null;
        var unreachable = _currentSuite!.HasReturn && !_currentSuite.HasUnreachableCode;

        var annotations = new List<AnnotationNode>();
        if (_current.Type != TokenType.Annotation)
        {
            while (_annotationStack.Count > 0)
            {
                var lastAnnotation = _annotationStack[^1];
                if (lastAnnotation.AppliesTo(AnnotationInfo.TargetKind.Statement))
                {
                    annotations.Insert(0, lastAnnotation);
                    _annotationStack.RemoveAt(_annotationStack.Count - 1);
                }
                else
                {
                    PushError($"Annotation \"{lastAnnotation.Name}\" cannot be applied to a statement.");
                    ClearUnusedAnnotations();
                }
            }
        }

        switch (_current.Type)
        {
            case TokenType.Pass:
                Advance();
                result = AllocNode<PassNode>();
                CompleteExtents(result);
                EndStatement("\"pass\"");
                break;
            case TokenType.Var:
                Advance();
                result = ParseVariable(false, false);
                break;
            case TokenType.Const:
                Advance();
                result = ParseConstant(false);
                break;
            case TokenType.If:
                Advance();
                result = ParseIf();
                break;
            case TokenType.For:
                Advance();
                result = ParseFor();
                break;
            case TokenType.While:
                Advance();
                result = ParseWhile();
                break;
            case TokenType.Match:
                Advance();
                result = ParseMatch();
                break;
            case TokenType.Break:
                Advance();
                result = ParseBreak();
                break;
            case TokenType.Continue:
                Advance();
                result = ParseContinue();
                break;
            case TokenType.Return:
            {
                Advance();
                var nReturn = AllocNode<ReturnNode>();
                if (!IsStatementEnd())
                {
                    if (_currentFunction != null && (_currentFunction.Identifier!.Name == InitName || _currentFunction.Identifier.Name == StaticInitName))
                    {
                        PushError("Constructor cannot return a value.");
                    }
                    nReturn.ReturnValue = ParseExpression(false);
                }
                else if (_inLambda && !IsStatementEndToken())
                {
                    // Try to parse it anyway as this might not be the statement end in a lambda.
                    // If this fails the expression will be nullptr, but that's the same as no return, so it's fine.
                    nReturn.ReturnValue = ParseExpression(false);
                }
                CompleteExtents(nReturn);
                result = nReturn;

                _currentSuite.HasReturn = true;

                EndStatement("return statement");
                break;
            }
            case TokenType.Breakpoint:
                Advance();
                result = AllocNode<BreakpointNode>();
                CompleteExtents(result);
                EndStatement("\"breakpoint\"");
                break;
            case TokenType.Assert:
                Advance();
                result = ParseAssert();
                break;
            case TokenType.Annotation:
            {
                Advance();
                var annotation = ParseAnnotation(AnnotationInfo.TargetKind.Statement | AnnotationInfo.TargetKind.Standalone);
                if (annotation != null)
                {
                    if (annotation.AppliesTo(AnnotationInfo.TargetKind.Standalone))
                    {
                        if (_previous.Type != TokenType.Newline)
                        {
                            PushError("Expected newline after a standalone annotation.");
                        }
                        if (annotation.Name is "@warning_ignore_start" or "@warning_ignore_restore")
                        {
                            // Some annotations need to be resolved and applied in the parser.
                            annotation.Apply(this, null, null);
                        }
                        else
                        {
                            PushError("Unexpected standalone annotation.");
                        }
                    }
                    else
                    {
                        _annotationStack.Add(annotation);
                    }
                }
                break;
            }
            default:
            {
                // Expression statement.
                var expression = ParseExpression(true); // Allow assignment here.
                var hasEndedLambda = false;
                if (expression == null)
                {
                    if (_inLambda)
                    {
                        // If it's not a valid expression beginning, it might be the continuation of the outer expression where this lambda is.
                        _lambdaEnded = true;
                        hasEndedLambda = true;
                    }
                    else
                    {
                        Advance();
                        PushError($"Expected statement, found \"{_previous.GetName()}\" instead.");
                    }
                }
                else
                {
                    EndStatement("expression");
                }
                _lambdaEnded = _lambdaEnded || hasEndedLambda;
                result = expression;

                if (expression != null)
                {
                    switch (expression.Type)
                    {
                        case NodeType.Assignment:
                        case NodeType.Await:
                        case NodeType.Call:
                            // Fine.
                            break;
                        case NodeType.Preload:
                            // `preload` is a function-like keyword.
                            PushWarning(expression, GDScriptWarning.Code.ReturnValueDiscarded, "preload");
                            break;
                        case NodeType.Lambda:
                            // Standalone lambdas can't be used, so make this an error.
                            PushError("Standalone lambdas cannot be accessed. Consider assigning it to a variable.", expression);
                            break;
                        case NodeType.TernaryOperator:
                            PushWarning(expression, GDScriptWarning.Code.StandaloneTernary);
                            break;
                        default:
                            PushWarning(expression, GDScriptWarning.Code.StandaloneExpression);
                            break;
                    }
                }
                break;
            }
        }

        var docCommentLine = 0;
        if (result != null)
        {
            docCommentLine = result.StartLine - 1;
        }

        if (result != null && annotations.Count > 0)
        {
            foreach (var annotation in annotations)
            {
                result.Annotations.Add(annotation);
                if (annotation.StartLine <= docCommentLine)
                {
                    docCommentLine = annotation.StartLine - 1;
                }
            }
        }

        // Godot reads `current_function->min_local_doc_line` here, which a statement outside a function (a property's
        // getter or setter body has its own function) always has.
        if (result != null && _currentFunction != null)
        {
            var docData = new MemberDocData();
            if (HasComment(result.StartLine, true))
            {
                // Inline doc comment.
                docData = ParseDocComment(result.StartLine, true);
            }
            else if (docCommentLine >= _currentFunction.MinLocalDocLine && HasComment(docCommentLine, true) && _tokenizer!.Comments[docCommentLine].NewLine)
            {
                // Normal doc comment.
                docData = ParseDocComment(docCommentLine);
            }

            if (result.Type == NodeType.Constant)
            {
                ((ConstantNode)result).DocData = docData;
            }
            else if (result.Type == NodeType.Variable)
            {
                ((VariableNode)result).DocData = docData;
            }

            _currentFunction.MinLocalDocLine = result.EndLine + 1; // Prevent multiple locals from using the same doc comment.
        }

        if (unreachable && result != null)
        {
            _currentSuite.HasUnreachableCode = true;
            if (_currentFunction != null)
            {
                PushWarning(result, GDScriptWarning.Code.UnreachableCode, _currentFunction.Identifier != null ? _currentFunction.Identifier.Name : "<anonymous lambda>");
            }
            else
            {
                // TODO: Properties setters and getters with unreachable code are not being warned
            }
        }

        if (_panicMode)
        {
            Synchronize();
        }

        return result;
    }

    private AssertNode? ParseAssert()
    {
        // TODO: Add assert message.
        var assert = AllocNode<AssertNode>();

        PushMultiline(true);
        Consume(TokenType.ParenthesisOpen, "Expected \"(\" after \"assert\".");

        assert.Condition = ParseExpression(false);
        if (assert.Condition == null)
        {
            PushError("Expected expression to assert.");
            PopMultiline();
            CompleteExtents(assert);
            return null;
        }

        if (Match(TokenType.Comma) && !Check(TokenType.ParenthesisClose))
        {
            assert.Message = ParseExpression(false);
            if (assert.Message == null)
            {
                PushError("Expected error message for assert after \",\".");
                PopMultiline();
                CompleteExtents(assert);
                return null;
            }
            Match(TokenType.Comma);
        }

        PopMultiline();
        Consume(TokenType.ParenthesisClose, "Expected \")\" after assert expression.");

        CompleteExtents(assert);
        EndStatement("\"assert\"");

        return assert;
    }

    private BreakNode ParseBreak()
    {
        if (!_canBreak)
        {
            PushError("Cannot use \"break\" outside of a loop.");
        }
        var breakNode = AllocNode<BreakNode>();
        CompleteExtents(breakNode);
        EndStatement("\"break\"");
        return breakNode;
    }

    private ContinueNode ParseContinue()
    {
        if (!_canContinue)
        {
            PushError("Cannot use \"continue\" outside of a loop.");
        }
        _currentSuite!.HasContinue = true;
        var cont = AllocNode<ContinueNode>();
        CompleteExtents(cont);
        EndStatement("\"continue\"");
        return cont;
    }

    private ForNode ParseFor()
    {
        var nFor = AllocNode<ForNode>();

        // Will be overridden with the loop body suite at a later point.
        MakeCompletionContext(CompletionType.Declaration, nFor);

        if (Consume(TokenType.Identifier, "Expected loop variable name after \"for\"."))
        {
            nFor.Variable = ParseIdentifier();
        }

        if (Match(TokenType.Colon))
        {
            nFor.DatatypeSpecifier = ParseType();
            if (nFor.DatatypeSpecifier == null)
            {
                PushError("Expected type specifier after \":\".");
            }
        }

        if (nFor.DatatypeSpecifier == null)
        {
            Consume(TokenType.In, "Expected \"in\" or \":\" after \"for\" variable name.");
        }
        else
        {
            Consume(TokenType.In, "Expected \"in\" after \"for\" variable type specifier.");
        }

        nFor.List = ParseExpression(false);

        if (nFor.List == null)
        {
            PushError("Expected iterable after \"in\".");
        }

        if (!Match(TokenType.Colon))
        {
            PushError($"Expected \":\" after \"for\" condition, found \"{_current.GetName()}\" instead.", _current);
        }

        // Save break/continue state.
        var couldBreak = _canBreak;
        var couldContinue = _canContinue;

        // Allow break/continue.
        _canBreak = true;
        _canContinue = true;

        var suite = AllocNode<SuiteNode>();
        if (nFor.Variable != null)
        {
            var local = _currentSuite!.GetLocal(nFor.Variable.Name);
            if (local.Type != SuiteNode.Local.LocalType.Undefined)
            {
                PushError($"There is already a {local.GetName()} named \"{nFor.Variable.Name}\" declared in this scope.", nFor.Variable);
            }
            suite.AddLocal(new SuiteNode.Local(nFor.Variable, _currentFunction));
        }
        suite.IsInLoop = true;

        // Temporarily change the `current_suite` context and recreate the completion context, so that lookup on the loop variable uses the loop body suite.
        var previousSuite = _currentSuite;
        _currentSuite = suite;
        OverrideCompletionContext(nFor, CompletionType.Declaration, nFor);
        _currentSuite = previousSuite;

        nFor.Loop = ParseSuite("\"for\" block", suite);
        CompleteExtents(nFor);

        // Reset break/continue state.
        _canBreak = couldBreak;
        _canContinue = couldContinue;

        return nFor;
    }

    private IfNode ParseIf(string token = "if")
    {
        var nIf = AllocNode<IfNode>();

        nIf.Condition = ParseExpression(false);
        if (nIf.Condition == null)
        {
            PushError($"Expected conditional expression after \"{token}\".");
        }

        if (!Match(TokenType.Colon))
        {
            PushError($"Expected \":\" after \"{token}\" condition, found \"{_current.GetName()}\" instead.", _current);
        }

        nIf.TrueBlock = ParseSuite($"\"{token}\" block");
        nIf.TrueBlock.ParentIf = nIf;

        if (nIf.TrueBlock.HasContinue)
        {
            _currentSuite!.HasContinue = true;
        }

        if (Match(TokenType.Elif))
        {
            var elseBlock = AllocNode<SuiteNode>();
            elseBlock.ParentFunction = _currentFunction;
            elseBlock.ParentBlock = _currentSuite;

            var previousSuite = _currentSuite;
            _currentSuite = elseBlock;

            var elif = ParseIf("elif");
            elseBlock.Statements.Add(elif);
            CompleteExtents(elseBlock);
            nIf.FalseBlock = elseBlock;

            _currentSuite = previousSuite;
        }
        else if (Match(TokenType.Else))
        {
            Consume(TokenType.Colon, "Expected \":\" after \"else\".");
            nIf.FalseBlock = ParseSuite("\"else\" block");
        }
        CompleteExtents(nIf);

        if (nIf.FalseBlock != null && nIf.FalseBlock.HasReturn && nIf.TrueBlock.HasReturn)
        {
            _currentSuite!.HasReturn = true;
        }
        if (nIf.FalseBlock != null && nIf.FalseBlock.HasContinue)
        {
            _currentSuite!.HasContinue = true;
        }

        return nIf;
    }

    private MatchNode ParseMatch()
    {
        var matchNode = AllocNode<MatchNode>();

        matchNode.Test = ParseExpression(false);
        if (matchNode.Test == null)
        {
            PushError("Expected expression to test after \"match\".");
        }

        Consume(TokenType.Colon, "Expected \":\" after \"match\" expression.");
        Consume(TokenType.Newline, "Expected a newline after \"match\" statement.");

        if (!Consume(TokenType.Indent, "Expected an indented block after \"match\" statement."))
        {
            CompleteExtents(matchNode);
            return matchNode;
        }

        var allHaveReturn = true;
        var haveWildcard = false;

        var matchBranchAnnotationStack = new List<AnnotationNode>();

        while (!Check(TokenType.Dedent) && !IsAtEnd())
        {
            if (Match(TokenType.Pass))
            {
                Consume(TokenType.Newline, "Expected newline after \"pass\".");
                continue;
            }

            if (Match(TokenType.Annotation))
            {
                var annotation = ParseAnnotation(AnnotationInfo.TargetKind.Statement);
                if (annotation == null)
                {
                    continue;
                }
                if (annotation.Name != "@warning_ignore")
                {
                    PushError($"Annotation \"{annotation.Name}\" is not allowed in this level.", annotation);
                    continue;
                }
                matchBranchAnnotationStack.Add(annotation);
                continue;
            }

            var branch = ParseMatchBranch();
            if (branch == null)
            {
                Advance();
                continue;
            }

            foreach (var annotation in matchBranchAnnotationStack)
            {
                branch.Annotations.Add(annotation);
            }
            matchBranchAnnotationStack.Clear();

            if (haveWildcard && branch.Patterns.Count > 0)
            {
                PushWarning(branch.Patterns[0], GDScriptWarning.Code.UnreachablePattern);
            }

            haveWildcard = haveWildcard || branch.HasWildcard;
            allHaveReturn = allHaveReturn && branch.Block!.HasReturn;
            matchNode.Branches.Add(branch);
        }
        CompleteExtents(matchNode);

        Consume(TokenType.Dedent, "Expected an indented block after \"match\" statement.");

        if (allHaveReturn && haveWildcard)
        {
            _currentSuite!.HasReturn = true;
        }

        foreach (var annotation in matchBranchAnnotationStack)
        {
            PushError($"Annotation \"{annotation.Name}\" does not precede a valid target, so it will have no effect.", annotation);
        }
        matchBranchAnnotationStack.Clear();

        return matchNode;
    }

    private MatchBranchNode? ParseMatchBranch()
    {
        var branch = AllocNode<MatchBranchNode>();
        ResetExtents(branch, _current);

        var hasBind = false;

        do
        {
            var pattern = ParseMatchPattern();
            if (pattern == null)
            {
                continue;
            }
            if (pattern.Binds.Count > 0)
            {
                hasBind = true;
            }
            if (branch.Patterns.Count > 0 && hasBind)
            {
                PushError("Cannot use a variable bind with multiple patterns.");
            }
            if (pattern.Pattern == PatternNode.PatternType.Rest)
            {
                PushError("Rest pattern can only be used inside array and dictionary patterns.");
            }
            else if (pattern.Pattern == PatternNode.PatternType.Bind || pattern.Pattern == PatternNode.PatternType.Wildcard)
            {
                branch.HasWildcard = true;
            }
            branch.Patterns.Add(pattern);
        }
        while (Match(TokenType.Comma));

        if (branch.Patterns.Count == 0)
        {
            PushError("No pattern found for \"match\" branch.");
        }

        var hasGuard = false;
        if (Match(TokenType.When))
        {
            // Pattern guard.
            // Create block for guard because it also needs to access the bound variables from patterns, and we don't want to add them to the outer scope.
            branch.GuardBody = AllocNode<SuiteNode>();
            if (branch.Patterns.Count > 0)
            {
                foreach (var e in branch.Patterns[0].Binds)
                {
                    var local = new SuiteNode.Local(e.Value, _currentFunction) { Type = SuiteNode.Local.LocalType.PatternBind };
                    branch.GuardBody.AddLocal(local);
                }
            }

            var parentBlock = _currentSuite;
            branch.GuardBody.ParentBlock = parentBlock;
            _currentSuite = branch.GuardBody;

            var guard = ParseExpression(false);
            if (guard == null)
            {
                PushError("Expected expression for pattern guard after \"when\".");
            }
            else
            {
                branch.GuardBody.Statements.Add(guard);
            }
            _currentSuite = parentBlock;
            CompleteExtents(branch.GuardBody);

            hasGuard = true;
            branch.HasWildcard = false; // If it has a guard, the wildcard might still not match.
        }

        if (!Consume(TokenType.Colon, $"Expected \":\"{(hasGuard ? "" : " or \"when\"")} after \"match\" {(hasGuard ? "pattern guard" : "patterns")}."))
        {
            branch.Block = AllocRecoverySuite();
            CompleteExtents(branch);
            // Consume the whole line and treat the next one as new match branch.
            while (_current.Type != TokenType.Newline && !IsAtEnd())
            {
                Advance();
            }
            if (!IsAtEnd())
            {
                Advance();
            }
            return branch;
        }

        var suite = AllocNode<SuiteNode>();
        if (branch.Patterns.Count > 0)
        {
            foreach (var e in branch.Patterns[0].Binds)
            {
                var local = new SuiteNode.Local(e.Value, _currentFunction) { Type = SuiteNode.Local.LocalType.PatternBind };
                suite.AddLocal(local);
            }
        }

        branch.Block = ParseSuite("match pattern block", suite);
        CompleteExtents(branch);

        return branch;
    }

    private PatternNode? ParseMatchPattern(PatternNode? rootPattern = null)
    {
        var pattern = AllocNode<PatternNode>();
        ResetExtents(pattern, _current);

        switch (_current.Type)
        {
            case TokenType.Var:
            {
                // Bind.
                Advance();
                if (!Consume(TokenType.Identifier, "Expected bind name after \"var\"."))
                {
                    CompleteExtents(pattern);
                    return null;
                }
                pattern.Pattern = PatternNode.PatternType.Bind;
                pattern.Bind = ParseIdentifier();

                var root = rootPattern ?? pattern;

                if (rootPattern != null)
                {
                    if (rootPattern.HasBind(pattern.Bind!.Name))
                    {
                        PushError($"Bind variable name \"{pattern.Bind.Name}\" was already used in this pattern.");
                        CompleteExtents(pattern);
                        return null;
                    }
                }

                if (_currentSuite!.HasLocal(pattern.Bind!.Name))
                {
                    PushError($"There's already a {_currentSuite.GetLocal(pattern.Bind.Name).GetName()} named \"{pattern.Bind.Name}\" in this scope.");
                    CompleteExtents(pattern);
                    return null;
                }

                root.Binds[pattern.Bind.Name] = pattern.Bind;
                break;
            }
            case TokenType.Underscore:
                // Wildcard.
                Advance();
                pattern.Pattern = PatternNode.PatternType.Wildcard;
                break;
            case TokenType.PeriodPeriod:
                // Rest.
                Advance();
                pattern.Pattern = PatternNode.PatternType.Rest;
                break;
            case TokenType.BracketOpen:
            {
                // Array.
                PushMultiline(true);
                Advance();
                pattern.Pattern = PatternNode.PatternType.Array;
                do
                {
                    if (IsAtEnd() || Check(TokenType.BracketClose))
                    {
                        break;
                    }
                    var subPattern = ParseMatchPattern(rootPattern ?? pattern);
                    if (subPattern == null)
                    {
                        continue;
                    }
                    if (pattern.RestUsed)
                    {
                        PushError("The \"..\" pattern must be the last element in the pattern array.");
                    }
                    else if (subPattern.Pattern == PatternNode.PatternType.Rest)
                    {
                        pattern.RestUsed = true;
                    }
                    pattern.Array.Add(subPattern);
                }
                while (Match(TokenType.Comma));
                Consume(TokenType.BracketClose, "Expected \"]\" to close the array pattern.");
                PopMultiline();
                break;
            }
            case TokenType.BraceOpen:
            {
                // Dictionary.
                PushMultiline(true);
                Advance();
                pattern.Pattern = PatternNode.PatternType.Dictionary;
                do
                {
                    if (Check(TokenType.BraceClose) || IsAtEnd())
                    {
                        break;
                    }
                    if (Match(TokenType.PeriodPeriod))
                    {
                        // Rest.
                        if (pattern.RestUsed)
                        {
                            PushError("The \"..\" pattern must be the last element in the pattern dictionary.");
                        }
                        else
                        {
                            var subPattern = AllocNode<PatternNode>();
                            CompleteExtents(subPattern);
                            subPattern.Pattern = PatternNode.PatternType.Rest;
                            pattern.Dictionary.Add(new PatternNode.Pair(null, subPattern));
                            pattern.RestUsed = true;
                        }
                    }
                    else
                    {
                        var key = ParseExpression(false);
                        if (key == null)
                        {
                            PushError("Expected expression as key for dictionary pattern.");
                        }
                        if (Match(TokenType.Colon))
                        {
                            // Value pattern.
                            var subPattern = ParseMatchPattern(rootPattern ?? pattern);
                            if (subPattern == null)
                            {
                                continue;
                            }
                            if (pattern.RestUsed)
                            {
                                PushError("The \"..\" pattern must be the last element in the pattern dictionary.");
                            }
                            else if (subPattern.Pattern == PatternNode.PatternType.Rest)
                            {
                                PushError("The \"..\" pattern cannot be used as a value.");
                            }
                            else
                            {
                                pattern.Dictionary.Add(new PatternNode.Pair(key, subPattern));
                            }
                        }
                        else
                        {
                            // Key match only.
                            pattern.Dictionary.Add(new PatternNode.Pair(key, null));
                        }
                    }
                }
                while (Match(TokenType.Comma));
                Consume(TokenType.BraceClose, "Expected \"}\" to close the dictionary pattern.");
                PopMultiline();
                break;
            }
            default:
            {
                // Expression.
                var expression = ParseExpression(false);
                if (expression == null)
                {
                    PushError("Expected expression for match pattern.");
                    CompleteExtents(pattern);
                    return null;
                }
                pattern.Pattern = expression.Type == NodeType.Literal ? PatternNode.PatternType.Literal : PatternNode.PatternType.Expression;
                pattern.Expression = expression;
                break;
            }
        }
        CompleteExtents(pattern);

        return pattern;
    }

    private WhileNode ParseWhile()
    {
        var nWhile = AllocNode<WhileNode>();

        nWhile.Condition = ParseExpression(false);
        if (nWhile.Condition == null)
        {
            PushError("Expected conditional expression after \"while\".");
        }

        if (!Match(TokenType.Colon))
        {
            PushError($"Expected \":\" after \"while\" condition, found \"{_current.GetName()}\" instead.", _current);
        }

        // Save break/continue state.
        var couldBreak = _canBreak;
        var couldContinue = _canContinue;

        // Allow break/continue.
        _canBreak = true;
        _canContinue = true;

        var suite = AllocNode<SuiteNode>();
        suite.IsInLoop = true;
        nWhile.Loop = ParseSuite("\"while\" block", suite);
        CompleteExtents(nWhile);

        // Reset break/continue state.
        _canBreak = couldBreak;
        _canContinue = couldContinue;

        return nWhile;
    }

    private ExpressionNode? ParsePrecedence(Precedence precedence, bool canAssign, bool stopOnAssign = false)
    {
        // Switch multiline mode on for grouping tokens.
        // Do this early to avoid the tokenizer generating whitespace tokens.
        switch (_current.Type)
        {
            case TokenType.ParenthesisOpen:
            case TokenType.BraceOpen:
            case TokenType.BracketOpen:
                PushMultiline(true);
                break;
            default:
                break; // Nothing to do.
        }

        // Completion can appear whenever an expression is expected.
        MakeCompletionContext(CompletionType.Identifier, null, -1, false);

        var token = _current;
        var tokenType = token.Type;
        if (token.IsIdentifier())
        {
            // Allow keywords that can be treated as identifiers.
            tokenType = TokenType.Identifier;
        }
        var prefixRule = GetRule(tokenType).Prefix;

        if (prefixRule == null)
        {
            // Expected expression. Let the caller give the proper error message.
            return null;
        }

        Advance(); // Only consume the token if there's a valid rule.

        // After a token was consumed, update the completion context regardless of a previously set context.

        var previousOperand = prefixRule(this, null, canAssign);

        // HACK: We can't create a context in parse_identifier since it is used in places were we don't want completion.
        if (previousOperand != null && previousOperand.Type == NodeType.Identifier && tokenType == TokenType.Identifier)
        {
            MakeCompletionContext(CompletionType.Identifier, previousOperand);
        }

        while (precedence <= GetRule(_current.Type).Precedence)
        {
            if (previousOperand == null || (stopOnAssign && _current.Type == TokenType.Equal) || _lambdaEnded)
            {
                return previousOperand;
            }
            // Also switch multiline mode on here for infix operators.
            switch (_current.Type)
            {
                // case TokenType.BraceOpen: // Not an infix operator.
                case TokenType.ParenthesisOpen:
                case TokenType.BracketOpen:
                    PushMultiline(true);
                    break;
                default:
                    break; // Nothing to do.
            }
            token = Advance();
            var infixRule = GetRule(token.Type).Infix!;
            previousOperand = infixRule(this, previousOperand, canAssign);
        }

        return previousOperand;
    }

    private ExpressionNode? ParseExpression(bool canAssign, bool stopOnAssign = false) =>
        ParsePrecedence(Precedence.Assignment, canAssign, stopOnAssign);

    private IdentifierNode? ParseIdentifier()
    {
        return (IdentifierNode?)ParseIdentifier(null, false);
    }

    private ExpressionNode? ParseIdentifier(ExpressionNode? previousOperand, bool canAssign)
    {
        if (!_previous.IsIdentifier())
        {
            InternalErrors.Add("Parser bug: parsing identifier node without identifier token.");
            return null;
        }
        var identifier = AllocNode<IdentifierNode>();
        CompleteExtents(identifier);
        identifier.Name = _previous.GetIdentifier();
        if (identifier.Name.Length == 0)
        {
            InternalErrors.Add("Empty identifier found.");
        }
        identifier.Suite = _currentSuite;

        if (_currentSuite != null && _currentSuite.HasLocal(identifier.Name))
        {
            var declaration = _currentSuite.GetLocal(identifier.Name);

            identifier.SourceFunction = declaration.SourceFunction;
            switch (declaration.Type)
            {
                case SuiteNode.Local.LocalType.Constant:
                    identifier.Source = IdentifierNode.IdentifierSource.LocalConstant;
                    identifier.ConstantSource = declaration.Constant;
                    break;
                case SuiteNode.Local.LocalType.Variable:
                    identifier.Source = IdentifierNode.IdentifierSource.LocalVariable;
                    identifier.VariableSource = declaration.Variable;
                    break;
                case SuiteNode.Local.LocalType.Parameter:
                    identifier.Source = IdentifierNode.IdentifierSource.FunctionParameter;
                    identifier.ParameterSource = declaration.Parameter;
                    break;
                case SuiteNode.Local.LocalType.ForVariable:
                    identifier.Source = IdentifierNode.IdentifierSource.LocalIterator;
                    identifier.BindSource = declaration.Bind;
                    break;
                case SuiteNode.Local.LocalType.PatternBind:
                    identifier.Source = IdentifierNode.IdentifierSource.LocalBind;
                    identifier.BindSource = declaration.Bind;
                    break;
                case SuiteNode.Local.LocalType.Undefined:
                    InternalErrors.Add("Undefined local found.");
                    return null;
            }
        }

        return identifier;
    }

    private ExpressionNode? ParseLiteral(ExpressionNode? previousOperand, bool canAssign)
    {
        if (_previous.Type != TokenType.Literal)
        {
            PushError("Parser bug: parsing literal node without literal token.");
            InternalErrors.Add("Parser bug: parsing literal node without literal token.");
            return null;
        }

        var literal = AllocNode<LiteralNode>();
        literal.Value = _previous.Literal;
        ResetExtents(literal, previousOperand);
        UpdateExtents(literal);
        MakeCompletionContext(CompletionType.None, literal, -1);
        CompleteExtents(literal);
        return literal;
    }

    private ExpressionNode ParseSelf(ExpressionNode? previousOperand, bool canAssign)
    {
        if (_currentFunction != null && _currentFunction.IsStatic)
        {
            PushError("Cannot use \"self\" inside a static function.");
        }
        var self = AllocNode<SelfNode>();
        CompleteExtents(self);
        self.CurrentClass = _currentClass;
        return self;
    }

    private ExpressionNode? ParseBuiltinConstant(ExpressionNode? previousOperand, bool canAssign)
    {
        var opType = _previous.Type;
        var constant = AllocNode<LiteralNode>();
        CompleteExtents(constant);

        switch (opType)
        {
            case TokenType.ConstPi:
                constant.Value = Math.PI;
                break;
            case TokenType.ConstTau:
                constant.Value = Math.Tau;
                break;
            case TokenType.ConstInf:
                constant.Value = double.PositiveInfinity;
                break;
            case TokenType.ConstNan:
                constant.Value = double.NaN;
                break;
            default:
                return null; // Unreachable.
        }

        return constant;
    }

    private ExpressionNode? ParseUnaryOperator(ExpressionNode? previousOperand, bool canAssign)
    {
        var opType = _previous.Type;
        var operation = AllocNode<UnaryOpNode>();

        switch (opType)
        {
            case TokenType.Minus:
                operation.Operation = UnaryOpNode.OpType.Negative;
                operation.VariantOp = VariantOperator.Negate;
                operation.Operand = ParsePrecedence(Precedence.Sign, false);
                if (operation.Operand == null)
                {
                    PushError("Expected expression after \"-\" operator.");
                }
                break;
            case TokenType.Plus:
                operation.Operation = UnaryOpNode.OpType.Positive;
                operation.VariantOp = VariantOperator.Positive;
                operation.Operand = ParsePrecedence(Precedence.Sign, false);
                if (operation.Operand == null)
                {
                    PushError("Expected expression after \"+\" operator.");
                }
                break;
            case TokenType.Tilde:
                operation.Operation = UnaryOpNode.OpType.Complement;
                operation.VariantOp = VariantOperator.BitNegate;
                operation.Operand = ParsePrecedence(Precedence.BitNot, false);
                if (operation.Operand == null)
                {
                    PushError("Expected expression after \"~\" operator.");
                }
                break;
            case TokenType.Not:
            case TokenType.Bang:
                operation.Operation = UnaryOpNode.OpType.LogicNot;
                operation.VariantOp = VariantOperator.Not;
                operation.Operand = ParsePrecedence(Precedence.LogicNot, false);
                if (operation.Operand == null)
                {
                    PushError($"Expected expression after \"{(opType == TokenType.Not ? "not" : "!")}\" operator.");
                }
                break;
            default:
                CompleteExtents(operation);
                return null; // Unreachable.
        }
        CompleteExtents(operation);

        return operation;
    }

    private ExpressionNode ParseBinaryNotInOperator(ExpressionNode? previousOperand, bool canAssign)
    {
        // check that NOT is followed by IN by consuming it before calling parse_binary_operator which will only receive a plain IN
        var operation = AllocNode<UnaryOpNode>();
        ResetExtents(operation, previousOperand);
        UpdateExtents(operation);
        Consume(TokenType.In, "Expected \"in\" after \"not\" in content-test operator.");
        var inOperation = ParseBinaryOperator(previousOperand, canAssign);
        operation.Operation = UnaryOpNode.OpType.LogicNot;
        operation.VariantOp = VariantOperator.Not;
        operation.Operand = inOperation;
        CompleteExtents(operation);
        return operation;
    }

    private ExpressionNode? ParseBinaryOperator(ExpressionNode? previousOperand, bool canAssign)
    {
        var op = _previous;
        var operation = AllocNode<BinaryOpNode>();
        ResetExtents(operation, previousOperand);
        UpdateExtents(operation);

        var precedence = GetRule(op.Type).Precedence + 1;
        operation.LeftOperand = previousOperand;
        operation.RightOperand = ParsePrecedence(precedence, false);
        CompleteExtents(operation);

        if (operation.RightOperand == null)
        {
            PushError($"Expected expression after \"{op.GetName()}\" operator.");
        }

        // TODO: Also for unary, ternary, and assignment.
        switch (op.Type)
        {
            case TokenType.Plus:
                operation.Operation = BinaryOpNode.OpType.Addition;
                operation.VariantOp = VariantOperator.Add;
                break;
            case TokenType.Minus:
                operation.Operation = BinaryOpNode.OpType.Subtraction;
                operation.VariantOp = VariantOperator.Subtract;
                break;
            case TokenType.Star:
                operation.Operation = BinaryOpNode.OpType.Multiplication;
                operation.VariantOp = VariantOperator.Multiply;
                break;
            case TokenType.Slash:
                operation.Operation = BinaryOpNode.OpType.Division;
                operation.VariantOp = VariantOperator.Divide;
                break;
            case TokenType.Percent:
                operation.Operation = BinaryOpNode.OpType.Modulo;
                operation.VariantOp = VariantOperator.Module;
                break;
            case TokenType.StarStar:
                operation.Operation = BinaryOpNode.OpType.Power;
                operation.VariantOp = VariantOperator.Power;
                break;
            case TokenType.LessLess:
                operation.Operation = BinaryOpNode.OpType.BitLeftShift;
                operation.VariantOp = VariantOperator.ShiftLeft;
                break;
            case TokenType.GreaterGreater:
                operation.Operation = BinaryOpNode.OpType.BitRightShift;
                operation.VariantOp = VariantOperator.ShiftRight;
                break;
            case TokenType.Ampersand:
                operation.Operation = BinaryOpNode.OpType.BitAnd;
                operation.VariantOp = VariantOperator.BitAnd;
                break;
            case TokenType.Pipe:
                operation.Operation = BinaryOpNode.OpType.BitOr;
                operation.VariantOp = VariantOperator.BitOr;
                break;
            case TokenType.Caret:
                operation.Operation = BinaryOpNode.OpType.BitXor;
                operation.VariantOp = VariantOperator.BitXor;
                break;
            case TokenType.And:
            case TokenType.AmpersandAmpersand:
                operation.Operation = BinaryOpNode.OpType.LogicAnd;
                operation.VariantOp = VariantOperator.And;
                break;
            case TokenType.Or:
            case TokenType.PipePipe:
                operation.Operation = BinaryOpNode.OpType.LogicOr;
                operation.VariantOp = VariantOperator.Or;
                break;
            case TokenType.In:
                operation.Operation = BinaryOpNode.OpType.ContentTest;
                operation.VariantOp = VariantOperator.In;
                break;
            case TokenType.EqualEqual:
                operation.Operation = BinaryOpNode.OpType.CompEqual;
                operation.VariantOp = VariantOperator.Equal;
                break;
            case TokenType.BangEqual:
                operation.Operation = BinaryOpNode.OpType.CompNotEqual;
                operation.VariantOp = VariantOperator.NotEqual;
                break;
            case TokenType.Less:
                operation.Operation = BinaryOpNode.OpType.CompLess;
                operation.VariantOp = VariantOperator.Less;
                break;
            case TokenType.LessEqual:
                operation.Operation = BinaryOpNode.OpType.CompLessEqual;
                operation.VariantOp = VariantOperator.LessEqual;
                break;
            case TokenType.Greater:
                operation.Operation = BinaryOpNode.OpType.CompGreater;
                operation.VariantOp = VariantOperator.Greater;
                break;
            case TokenType.GreaterEqual:
                operation.Operation = BinaryOpNode.OpType.CompGreaterEqual;
                operation.VariantOp = VariantOperator.GreaterEqual;
                break;
            default:
                return null; // Unreachable.
        }

        return operation;
    }

    private ExpressionNode ParseTernaryOperator(ExpressionNode? previousOperand, bool canAssign)
    {
        // Only one ternary operation exists, so no abstraction here.
        var operation = AllocNode<TernaryOpNode>();
        ResetExtents(operation, previousOperand);
        UpdateExtents(operation);

        operation.TrueExpr = previousOperand;
        operation.Condition = ParsePrecedence(Precedence.Ternary, false);

        if (operation.Condition == null)
        {
            PushError("Expected expression as ternary condition after \"if\".");
        }

        Consume(TokenType.Else, "Expected \"else\" after ternary operator condition.");

        operation.FalseExpr = ParsePrecedence(Precedence.Ternary, false);

        if (operation.FalseExpr == null)
        {
            PushError("Expected expression after \"else\".");
        }

        CompleteExtents(operation);
        return operation;
    }

    private ExpressionNode? ParseAssignment(ExpressionNode? previousOperand, bool canAssign)
    {
        if (!canAssign)
        {
            PushError("Assignment is not allowed inside an expression.");
            return ParseExpression(false); // Return the following expression.
        }
        if (previousOperand == null)
        {
            return ParseExpression(false); // Return the following expression.
        }

        if (previousOperand.Type != NodeType.Subscript && previousOperand.Type != NodeType.Identifier)
        {
            PushError("Only identifier, attribute access, and subscription access can be used as assignment target.");
            return ParseExpression(false); // Return the following expression.
        }

        var assignment = AllocNode<AssignmentNode>();
        ResetExtents(assignment, previousOperand);
        UpdateExtents(assignment);

        MakeCompletionContext(CompletionType.Assign, assignment);
        switch (_previous.Type)
        {
            case TokenType.Equal:
                assignment.AssignmentOperation = AssignmentNode.Operation.None;
                assignment.VariantOp = VariantOperator.Max;
                break;
            case TokenType.PlusEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Addition;
                assignment.VariantOp = VariantOperator.Add;
                break;
            case TokenType.MinusEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Subtraction;
                assignment.VariantOp = VariantOperator.Subtract;
                break;
            case TokenType.StarEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Multiplication;
                assignment.VariantOp = VariantOperator.Multiply;
                break;
            case TokenType.StarStarEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Power;
                assignment.VariantOp = VariantOperator.Power;
                break;
            case TokenType.SlashEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Division;
                assignment.VariantOp = VariantOperator.Divide;
                break;
            case TokenType.PercentEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.Modulo;
                assignment.VariantOp = VariantOperator.Module;
                break;
            case TokenType.LessLessEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.BitShiftLeft;
                assignment.VariantOp = VariantOperator.ShiftLeft;
                break;
            case TokenType.GreaterGreaterEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.BitShiftRight;
                assignment.VariantOp = VariantOperator.ShiftRight;
                break;
            case TokenType.AmpersandEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.BitAnd;
                assignment.VariantOp = VariantOperator.BitAnd;
                break;
            case TokenType.PipeEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.BitOr;
                assignment.VariantOp = VariantOperator.BitOr;
                break;
            case TokenType.CaretEqual:
                assignment.AssignmentOperation = AssignmentNode.Operation.BitXor;
                assignment.VariantOp = VariantOperator.BitXor;
                break;
            default:
                break; // Unreachable.
        }
        assignment.Assignee = previousOperand;
        assignment.AssignedValue = ParseExpression(false);
        if (assignment.AssignedValue != null && assignment.AssignedValue.Type == NodeType.Identifier)
        {
            OverrideCompletionContext(assignment.AssignedValue, CompletionType.Assign, assignment);
        }
        if (assignment.AssignedValue == null)
        {
            PushError("Expected an expression after \"=\".");
        }
        CompleteExtents(assignment);

        return assignment;
    }

    private ExpressionNode ParseAwait(ExpressionNode? previousOperand, bool canAssign)
    {
        var await = AllocNode<AwaitNode>();
        var element = ParsePrecedence(Precedence.Await, false);
        if (element == null)
        {
            PushError("Expected signal or coroutine after \"await\".");
        }
        await.ToAwait = element;
        CompleteExtents(await);

        if (_currentFunction != null)
        {
            // Might be null in a getter or setter.
            _currentFunction.IsCoroutine = true;
        }

        return await;
    }

    private ExpressionNode ParseArray(ExpressionNode? previousOperand, bool canAssign)
    {
        var array = AllocNode<ArrayNode>();

        if (!Check(TokenType.BracketClose))
        {
            do
            {
                if (Check(TokenType.BracketClose))
                {
                    // Allow for trailing comma.
                    break;
                }

                var element = ParseExpression(false);
                if (element == null)
                {
                    PushError("Expected expression as array element.");
                }
                else
                {
                    array.Elements.Add(element);
                }
            }
            while (Match(TokenType.Comma) && !IsAtEnd());
        }
        PopMultiline();
        Consume(TokenType.BracketClose, "Expected closing \"]\" after array elements.");
        CompleteExtents(array);

        return array;
    }

    private ExpressionNode ParseDictionary(ExpressionNode? previousOperand, bool canAssign)
    {
        var dictionary = AllocNode<DictionaryNode>();

        var decidedStyle = false;
        if (!Check(TokenType.BraceClose))
        {
            do
            {
                if (Check(TokenType.BraceClose))
                {
                    // Allow for trailing comma.
                    break;
                }

                // Key.
                var key = ParseExpression(false, true); // Stop on "=" so we can check for Lua table style.

                if (key == null)
                {
                    PushError("Expected expression as dictionary key.");
                }

                if (!decidedStyle)
                {
                    switch (_current.Type)
                    {
                        case TokenType.Colon:
                            dictionary.DictionaryStyle = DictionaryNode.Style.PythonDict;
                            break;
                        case TokenType.Equal:
                            dictionary.DictionaryStyle = DictionaryNode.Style.LuaTable;
                            break;
                        default:
                            PushError("Expected \":\" or \"=\" after dictionary key.");
                            break;
                    }
                    decidedStyle = true;
                }

                switch (dictionary.DictionaryStyle)
                {
                    case DictionaryNode.Style.LuaTable:
                        if (key != null && key.Type != NodeType.Identifier && key.Type != NodeType.Literal)
                        {
                            PushError("Expected identifier or string as Lua-style dictionary key (e.g \"{ key = value }\").");
                        }
                        if (key != null && key.Type == NodeType.Literal && ((LiteralNode)key).Value.Type != VariantType.String)
                        {
                            PushError("Expected identifier or string as Lua-style dictionary key (e.g \"{ key = value }\").");
                        }
                        if (!Match(TokenType.Equal))
                        {
                            if (Match(TokenType.Colon))
                            {
                                PushError("Expected \"=\" after dictionary key. Mixing dictionary styles is not allowed.");
                                Advance(); // Consume wrong separator anyway.
                            }
                            else
                            {
                                PushError("Expected \"=\" after dictionary key.");
                            }
                        }
                        if (key != null)
                        {
                            key.IsConstant = true;
                            if (key.Type == NodeType.Identifier)
                            {
                                key.ReducedValue = Variant.FromStringName(((IdentifierNode)key).Name);
                            }
                            else if (key.Type == NodeType.Literal)
                            {
                                key.ReducedValue = Variant.FromStringName(((LiteralNode)key).Value.ToString());
                            }
                        }
                        break;
                    case DictionaryNode.Style.PythonDict:
                        if (!Match(TokenType.Colon))
                        {
                            if (Match(TokenType.Equal))
                            {
                                PushError("Expected \":\" after dictionary key. Mixing dictionary styles is not allowed.");
                                Advance(); // Consume wrong separator anyway.
                            }
                            else
                            {
                                PushError("Expected \":\" after dictionary key.");
                            }
                        }
                        break;
                }

                // Value.
                var value = ParseExpression(false);
                if (value == null)
                {
                    PushError("Expected expression as dictionary value.");
                }

                if (key != null && value != null)
                {
                    dictionary.Elements.Add(new DictionaryNode.Pair(key, value));
                }

                // Do phrase level recovery by inserting an imaginary expression for missing keys or values.
                // This ensures the successfully parsed expression is part of the AST and can be analyzed.
                if (key != null && value == null)
                {
                    var dummy = AllocRecoveryNode<LiteralNode>();
                    dummy.Value = Variant.Nil;

                    dictionary.Elements.Add(new DictionaryNode.Pair(key, dummy));
                }
                else if (key == null && value != null)
                {
                    var dummy = AllocRecoveryNode<LiteralNode>();
                    dummy.Value = Variant.Nil;

                    dictionary.Elements.Add(new DictionaryNode.Pair(dummy, value));
                }
            }
            while (Match(TokenType.Comma) && !IsAtEnd());
        }
        PopMultiline();
        Consume(TokenType.BraceClose, "Expected closing \"}\" after dictionary elements.");
        CompleteExtents(dictionary);

        return dictionary;
    }

    private ExpressionNode? ParseGrouping(ExpressionNode? previousOperand, bool canAssign)
    {
        var grouped = ParseExpression(false);
        PopMultiline();
        if (grouped == null)
        {
            PushError("Expected grouping expression.");
        }
        else
        {
            Consume(TokenType.ParenthesisClose, "Expected closing \")\" after grouping expression.");
        }
        return grouped;
    }

    private ExpressionNode ParseAttribute(ExpressionNode? previousOperand, bool canAssign)
    {
        var attribute = AllocNode<SubscriptNode>();
        ResetExtents(attribute, previousOperand);
        UpdateExtents(attribute);

        if (_forCompletion)
        {
            var isBuiltin = false;
            if (previousOperand != null && previousOperand.Type == NodeType.Identifier)
            {
                var id = (IdentifierNode)previousOperand;
                var builtinType = GetBuiltinType(id.Name);
                if (builtinType < VariantType.VariantMax)
                {
                    MakeCompletionContext(CompletionType.BuiltInTypeConstantOrStaticMethod, builtinType);
                    isBuiltin = true;
                }
            }
            if (!isBuiltin)
            {
                MakeCompletionContext(CompletionType.Attribute, attribute, -1);
            }
        }

        attribute.Base = previousOperand;

        if (_current.IsNodeName())
        {
            _current.Type = TokenType.Identifier;
        }
        if (!Consume(TokenType.Identifier, "Expected identifier after \".\" for attribute access."))
        {
            CompleteExtents(attribute);
            return attribute;
        }

        attribute.IsAttribute = true;
        attribute.Attribute = ParseIdentifier();

        CompleteExtents(attribute);
        return attribute;
    }

    private ExpressionNode ParseSubscript(ExpressionNode? previousOperand, bool canAssign)
    {
        var subscript = AllocNode<SubscriptNode>();
        ResetExtents(subscript, previousOperand);
        UpdateExtents(subscript);

        MakeCompletionContext(CompletionType.Subscript, subscript);

        subscript.Base = previousOperand;
        subscript.Index = ParseExpression(false);

        if (subscript.Index != null && subscript.Index.Type == NodeType.Literal)
        {
            OverrideCompletionContext(subscript.Index, CompletionType.Subscript, subscript);
        }

        if (subscript.Index == null)
        {
            PushError("Expected expression after \"[\".");
        }

        PopMultiline();
        Consume(TokenType.BracketClose, "Expected \"]\" after subscription index.");
        CompleteExtents(subscript);

        return subscript;
    }

    private ExpressionNode? ParseCast(ExpressionNode? previousOperand, bool canAssign)
    {
        var cast = AllocNode<CastNode>();
        ResetExtents(cast, previousOperand);
        UpdateExtents(cast);

        cast.Operand = previousOperand;
        cast.CastType = ParseType();
        CompleteExtents(cast);

        if (cast.CastType == null)
        {
            PushError("Expected type specifier after \"as\".");
            return previousOperand;
        }

        return cast;
    }

    private ExpressionNode? ParseCall(ExpressionNode? previousOperand, bool canAssign)
    {
        var call = AllocNode<CallNode>();
        ResetExtents(call, previousOperand);

        if (_previous.Type == TokenType.Super)
        {
            // Super call.
            call.IsSuper = true;
            if (!Check(TokenType.Period))
            {
                MakeCompletionContext(CompletionType.Super, call);
            }
            if (Check(TokenType.ParenthesisOpen))
            {
                PushMultiline(true);
                Advance();
                // Implicit call to the parent method of the same name.
                if (_currentFunction == null)
                {
                    PushError("Cannot use implicit \"super\" call outside of a function.");
                    PopMultiline();
                    CompleteExtents(call);
                    return null;
                }
                call.FunctionName = _currentFunction.Identifier != null ? _currentFunction.Identifier.Name : "<anonymous>";
            }
            else
            {
                Consume(TokenType.Period, "Expected \".\" or \"(\" after \"super\".");
                MakeCompletionContext(CompletionType.SuperMethod, call);
                if (!Consume(TokenType.Identifier, "Expected function name after \".\"."))
                {
                    CompleteExtents(call);
                    return null;
                }
                var identifier = ParseIdentifier()!;
                call.Callee = identifier;
                call.FunctionName = identifier.Name;

                if (Check(TokenType.ParenthesisOpen))
                {
                    PushMultiline(true);
                    Advance();
                }
                else
                {
                    PushError("Expected \"(\" after function name.");
                    CompleteExtents(call);
                    return null;
                }
            }
        }
        else
        {
            call.Callee = previousOperand;

            if (call.Callee == null)
            {
                PushError("Cannot call on an expression. Use \".call()\" if it's a Callable.");
            }
            else if (call.Callee.Type == NodeType.Identifier)
            {
                call.FunctionName = ((IdentifierNode)call.Callee).Name;
                MakeCompletionContext(CompletionType.Method, call.Callee);
            }
            else if (call.Callee.Type == NodeType.Subscript)
            {
                var attribute = (SubscriptNode)call.Callee;
                if (attribute.IsAttribute)
                {
                    if (attribute.Attribute != null)
                    {
                        call.FunctionName = attribute.Attribute.Name;
                    }
                    MakeCompletionContext(CompletionType.AttributeMethod, call.Callee);
                }
                else
                {
                    // TODO: The analyzer can see if this is actually a Callable and give better error message.
                    PushError("Cannot call on an expression. Use \".call()\" if it's a Callable.");
                }
            }
            else
            {
                PushError("Cannot call on an expression. Use \".call()\" if it's a Callable.");
            }
        }

        // Arguments.
        var ct = CompletionType.CallArguments;
        if (call.FunctionName == "load")
        {
            ct = CompletionType.ResourcePath;
        }
        PushCompletionCall(call);
        var argumentIndex = 0;
        do
        {
            MakeCompletionContext(ct, call, argumentIndex);
            SetLastCompletionCallArg(argumentIndex);
            if (Check(TokenType.ParenthesisClose))
            {
                // Allow for trailing comma.
                break;
            }
            var argument = ParseExpression(false);
            if (argument == null)
            {
                PushError("Expected expression as the function argument.");
            }
            else
            {
                call.Arguments.Add(argument);

                if (argument.Type == NodeType.Literal)
                {
                    OverrideCompletionContext(argument, ct, call, argumentIndex);
                }
            }

            ct = CompletionType.CallArguments;
            argumentIndex++;
        }
        while (Match(TokenType.Comma));
        PopCompletionCall();

        PopMultiline();
        Consume(TokenType.ParenthesisClose, "Expected closing \")\" after call arguments.");
        CompleteExtents(call);

        return call;
    }

    private enum PathState
    {
        Start,
        Slash,
        Percent,
        NodeName,
    }

    private ExpressionNode? ParseGetNode(ExpressionNode? previousOperand, bool canAssign)
    {
        // We want code completion after a DOLLAR even if the current code is invalid.
        MakeCompletionContext(CompletionType.GetNode, null, -1);

        if (!_current.IsNodeName() && !Check(TokenType.Literal) && !Check(TokenType.Slash) && !Check(TokenType.Percent))
        {
            PushError($"Expected node path as string or identifier after \"{_previous.GetName()}\".");
            return null;
        }

        if (Check(TokenType.Literal))
        {
            if (_current.Literal.Type != VariantType.String)
            {
                PushError($"Expected node path as string or identifier after \"{_previous.GetName()}\".");
                return null;
            }
        }

        var getNode = AllocNode<GetNodeNode>();

        // Store the last item in the path so the parser knows what to expect.
        // Allow allows more specific error messages.
        var pathState = PathState.Start;

        if (_previous.Type == TokenType.Dollar)
        {
            // Detect initial slash, which will be handled in the loop if it matches.
            Match(TokenType.Slash);
        }
        else
        {
            getNode.UseDollar = false;
        }

        var contextArgument = 0;

        do
        {
            if (_previous.Type == TokenType.Percent)
            {
                if (pathState != PathState.Start && pathState != PathState.Slash)
                {
                    PushError("\"%\" is only valid in the beginning of a node name (either after \"$\" or after \"/\")");
                    CompleteExtents(getNode);
                    return null;
                }

                getNode.FullPath += "%";

                pathState = PathState.Percent;
            }
            else if (_previous.Type == TokenType.Slash)
            {
                if (pathState != PathState.Start && pathState != PathState.NodeName)
                {
                    PushError("\"/\" is only valid at the beginning of the path or after a node name.");
                    CompleteExtents(getNode);
                    return null;
                }

                getNode.FullPath += "/";

                pathState = PathState.Slash;
            }

            MakeCompletionContext(CompletionType.GetNode, getNode, contextArgument++);

            if (Match(TokenType.Literal))
            {
                if (_previous.Literal.Type != VariantType.String)
                {
                    var previousToken = pathState switch
                    {
                        PathState.Start => "$",
                        PathState.Percent => "%",
                        PathState.Slash => "/",
                        _ => "",
                    };
                    PushError($"Expected node path as string or identifier after \"{previousToken}\".");
                    CompleteExtents(getNode);
                    return null;
                }

                getNode.FullPath += _previous.Literal.ToString();

                pathState = PathState.NodeName;
            }
            else if (_current.IsNodeName())
            {
                Advance();

                var identifier = _previous.GetIdentifier();
                // Check spoofing.
                if (UnicodeSecurity.SpoofCheck(identifier))
                {
                    PushWarning(getNode, GDScriptWarning.Code.ConfusableIdentifier, identifier);
                }
                getNode.FullPath += identifier;

                pathState = PathState.NodeName;
            }
            else if (!Check(TokenType.Slash) && !Check(TokenType.Percent))
            {
                PushError($"Unexpected \"{_current.GetName()}\" in node path.");
                CompleteExtents(getNode);
                return null;
            }
        }
        while (Match(TokenType.Slash) || Match(TokenType.Percent));

        CompleteExtents(getNode);
        return getNode;
    }

    private ExpressionNode ParsePreload(ExpressionNode? previousOperand, bool canAssign)
    {
        var preload = AllocNode<PreloadNode>();
        preload.ResolvedPath = "<missing path>";

        PushMultiline(true);
        Consume(TokenType.ParenthesisOpen, "Expected \"(\" after \"preload\".");

        MakeCompletionContext(CompletionType.ResourcePath, preload);
        PushCompletionCall(preload);

        preload.Path = ParseExpression(false);

        if (preload.Path == null)
        {
            PushError("Expected resource path after \"(\".");
        }
        else if (preload.Path.Type == NodeType.Literal)
        {
            OverrideCompletionContext(preload.Path, CompletionType.ResourcePath, preload);
        }

        PopCompletionCall();

        // Allow trailing comma.
        Match(TokenType.Comma);

        PopMultiline();
        Consume(TokenType.ParenthesisClose, "Expected \")\" after preload path.");
        CompleteExtents(preload);

        return preload;
    }

    private ExpressionNode ParseLambda(ExpressionNode? previousOperand, bool canAssign)
    {
        var lambda = AllocNode<LambdaNode>();
        lambda.ParentFunction = _currentFunction;
        lambda.ParentLambda = _currentLambda;

        var function = AllocNode<FunctionNode>();
        function.SourceLambda = lambda;

        function.IsStatic = _currentFunction != null && _currentFunction.IsStatic;

        if (Match(TokenType.Identifier))
        {
            function.Identifier = ParseIdentifier();
        }

        var multilineContext = _multilineStack[^1];

        PushCompletionCall(null);

        // Reset the multiline stack since we don't want the multiline mode one in the lambda body.
        PushMultiline(false);
        if (multilineContext)
        {
            _tokenizer!.PushExpressionIndentedBlock();
        }

        PushMultiline(true); // For the parameters.
        if (function.Identifier != null)
        {
            Consume(TokenType.ParenthesisOpen, "Expected opening \"(\" after lambda name.");
        }
        else
        {
            Consume(TokenType.ParenthesisOpen, "Expected opening \"(\" after \"func\".");
        }

        var previousFunction = _currentFunction;
        _currentFunction = function;

        var previousLambda = _currentLambda;
        _currentLambda = lambda;

        var body = AllocNode<SuiteNode>();
        body.ParentFunction = _currentFunction;
        body.ParentBlock = _currentSuite;

        var previousSuite = _currentSuite;
        _currentSuite = body;

        ParseFunctionSignature(function, body, "lambda", -1);

        _currentSuite = previousSuite;

        var previousInLambda = _inLambda;
        _inLambda = true;

        // Save break/continue state.
        var couldBreak = _canBreak;
        var couldContinue = _canContinue;

        // Disallow break/continue.
        _canBreak = false;
        _canContinue = false;

        function.Body = ParseSuite("lambda declaration", body, true);
        CompleteExtents(function);
        CompleteExtents(lambda);

        PopMultiline();

        PopCompletionCall();

        if (multilineContext)
        {
            // If we're in multiline mode, we want to skip the spurious DEDENT and NEWLINE tokens.
            while (Check(TokenType.Dedent) || Check(TokenType.Indent) || Check(TokenType.Newline))
            {
                _current = _tokenizer!.Scan(); // Not advance() since we don't want to change the previous token.
            }
            _tokenizer!.PopExpressionIndentedBlock();
        }

        _currentFunction = previousFunction;
        _currentLambda = previousLambda;
        _inLambda = previousInLambda;
        lambda.Function = function;

        // Reset break/continue state.
        _canBreak = couldBreak;
        _canContinue = couldContinue;

        return lambda;
    }

    private ExpressionNode ParseTypeTest(ExpressionNode? previousOperand, bool canAssign)
    {
        // x is not int
        // ^        ^^^ ExpressionNode, TypeNode
        // ^^^^^^^^^^^^ TypeTestNode
        // ^^^^^^^^^^^^ UnaryOpNode
        UnaryOpNode? notNode = null;
        if (Match(TokenType.Not))
        {
            notNode = AllocNode<UnaryOpNode>();
            notNode.Operation = UnaryOpNode.OpType.LogicNot;
            notNode.VariantOp = VariantOperator.Not;
            ResetExtents(notNode, previousOperand);
            UpdateExtents(notNode);
        }

        var typeTest = AllocNode<TypeTestNode>();
        ResetExtents(typeTest, previousOperand);
        UpdateExtents(typeTest);

        typeTest.Operand = previousOperand;
        typeTest.TestType = ParseType();
        CompleteExtents(typeTest);

        if (notNode != null)
        {
            notNode.Operand = typeTest;
            CompleteExtents(notNode);
        }

        if (typeTest.TestType == null)
        {
            PushError(notNode == null ? "Expected type specifier after \"is\"." : "Expected type specifier after \"is not\".");
        }

        if (notNode != null)
        {
            return notNode;
        }

        return typeTest;
    }

    private ExpressionNode? ParseYield(ExpressionNode? previousOperand, bool canAssign)
    {
        PushError("\"yield\" was removed in Godot 4. Use \"await\" instead.");
        return null;
    }

    private ExpressionNode? ParseInvalidToken(ExpressionNode? previousOperand, bool canAssign)
    {
        // Just for better error messages.
        var invalid = _previous.Type;

        switch (invalid)
        {
            case TokenType.QuestionMark:
                PushError("Unexpected \"?\" in source. If you want a ternary operator, use \"truthy_value if true_condition else falsy_value\".");
                break;
            default:
                return null; // Unreachable.
        }

        // Return the previous expression.
        return previousOperand;
    }

    private TypeNode? ParseType(bool allowVoid = false)
    {
        TypeNode? type = AllocNode<TypeNode>();
        ResetExtents(type, _current);
        MakeCompletionContext(allowVoid ? CompletionType.TypeNameOrVoid : CompletionType.TypeName, type);
        if (!Match(TokenType.Identifier))
        {
            if (Match(TokenType.Void))
            {
                if (allowVoid)
                {
                    CompleteExtents(type);
                    var voidType = type;
                    return voidType;
                }
                PushError("\"void\" is only allowed for a function return type.");
            }
            // Leave error message to the caller who knows the context.
            CompleteExtents(type);
            return null;
        }

        var typeElement = ParseIdentifier()!;

        type.TypeChain.Add(typeElement);

        if (Match(TokenType.BracketOpen))
        {
            // Typed collection (like Array[int], Dictionary[String, int]).
            var firstPass = true;
            do
            {
                var containerType = ParseType(false); // Don't allow void for element type.
                if (containerType == null)
                {
                    PushError($"Expected type for collection after \"{(firstPass ? "[" : ",")}\".");
                    CompleteExtents(type!);
                    type = null;
                    break;
                }
                if (containerType.ContainerTypes.Count > 0)
                {
                    PushError("Nested typed collections are not supported.");
                }
                else
                {
                    type!.ContainerTypes.Add(containerType);
                }
                firstPass = false;
            }
            while (Match(TokenType.Comma));
            Consume(TokenType.BracketClose, "Expected closing \"]\" after collection type.");
            if (type != null)
            {
                CompleteExtents(type);
            }
            return type;
        }

        var chainIndex = 1;
        while (Match(TokenType.Period))
        {
            MakeCompletionContext(CompletionType.TypeAttribute, type, chainIndex++);
            if (Consume(TokenType.Identifier, "Expected inner type name after \".\"."))
            {
                typeElement = ParseIdentifier()!;
                type.TypeChain.Add(typeElement);
            }
        }

        CompleteExtents(type);
        return type;
    }

    // TODO: Remove in 5.x.
    private bool ParseStandaloneString()
    {
        if (Check(TokenType.Literal) && _current.Literal.Type == VariantType.String)
        {
            // For compatibility we allow standalone strings without erroring.
            Advance();
            PushWarning(SourceRange.Of(_previous), GDScriptWarning.Code.StandaloneExpression);
            if (!Match(TokenType.Newline))
            {
                PushError("Expected newline after comment string.");
            }
            return true;
        }
        return false;
    }

    // Function table for expression parsing.
    private static readonly ParseRule[] s_rules = CreateRules();

    private static ParseRule[] CreateRules()
    {
        ParseRuleFunction identifier = static (p, prev, can) => p.ParseIdentifier(prev, can);
        ParseRuleFunction literal = static (p, prev, can) => p.ParseLiteral(prev, can);
        ParseRuleFunction binary = static (p, prev, can) => p.ParseBinaryOperator(prev, can);
        ParseRuleFunction unary = static (p, prev, can) => p.ParseUnaryOperator(prev, can);
        ParseRuleFunction notIn = static (p, prev, can) => p.ParseBinaryNotInOperator(prev, can);
        ParseRuleFunction getNode = static (p, prev, can) => p.ParseGetNode(prev, can);
        ParseRuleFunction assignment = static (p, prev, can) => p.ParseAssignment(prev, can);
        ParseRuleFunction ternary = static (p, prev, can) => p.ParseTernaryOperator(prev, can);
        ParseRuleFunction cast = static (p, prev, can) => p.ParseCast(prev, can);
        ParseRuleFunction await = static (p, prev, can) => p.ParseAwait(prev, can);
        ParseRuleFunction lambda = static (p, prev, can) => p.ParseLambda(prev, can);
        ParseRuleFunction typeTest = static (p, prev, can) => p.ParseTypeTest(prev, can);
        ParseRuleFunction preload = static (p, prev, can) => p.ParsePreload(prev, can);
        ParseRuleFunction self = static (p, prev, can) => p.ParseSelf(prev, can);
        ParseRuleFunction call = static (p, prev, can) => p.ParseCall(prev, can);
        ParseRuleFunction yield = static (p, prev, can) => p.ParseYield(prev, can);
        ParseRuleFunction array = static (p, prev, can) => p.ParseArray(prev, can);
        ParseRuleFunction subscript = static (p, prev, can) => p.ParseSubscript(prev, can);
        ParseRuleFunction dictionary = static (p, prev, can) => p.ParseDictionary(prev, can);
        ParseRuleFunction grouping = static (p, prev, can) => p.ParseGrouping(prev, can);
        ParseRuleFunction attribute = static (p, prev, can) => p.ParseAttribute(prev, can);
        ParseRuleFunction builtinConstant = static (p, prev, can) => p.ParseBuiltinConstant(prev, can);
        ParseRuleFunction invalidToken = static (p, prev, can) => p.ParseInvalidToken(prev, can);

        var rules = new ParseRule[(int)TokenType.Max];
        void Rule(TokenType type, ParseRuleFunction? prefix, ParseRuleFunction? infix, Precedence precedence) =>
            rules[(int)type] = new ParseRule(prefix, infix, precedence);

        // PREFIX, INFIX, PRECEDENCE (for infix)
        Rule(TokenType.Empty, null, null, Precedence.None);
        // Basic
        Rule(TokenType.Annotation, null, null, Precedence.None);
        Rule(TokenType.Identifier, identifier, null, Precedence.None);
        Rule(TokenType.Literal, literal, null, Precedence.None);
        // Comparison
        Rule(TokenType.Less, null, binary, Precedence.Comparison);
        Rule(TokenType.LessEqual, null, binary, Precedence.Comparison);
        Rule(TokenType.Greater, null, binary, Precedence.Comparison);
        Rule(TokenType.GreaterEqual, null, binary, Precedence.Comparison);
        Rule(TokenType.EqualEqual, null, binary, Precedence.Comparison);
        Rule(TokenType.BangEqual, null, binary, Precedence.Comparison);
        // Logical
        Rule(TokenType.And, null, binary, Precedence.LogicAnd);
        Rule(TokenType.Or, null, binary, Precedence.LogicOr);
        Rule(TokenType.Not, unary, notIn, Precedence.ContentTest);
        Rule(TokenType.AmpersandAmpersand, null, binary, Precedence.LogicAnd);
        Rule(TokenType.PipePipe, null, binary, Precedence.LogicOr);
        Rule(TokenType.Bang, unary, null, Precedence.None);
        // Bitwise
        Rule(TokenType.Ampersand, null, binary, Precedence.BitAnd);
        Rule(TokenType.Pipe, null, binary, Precedence.BitOr);
        Rule(TokenType.Tilde, unary, null, Precedence.None);
        Rule(TokenType.Caret, null, binary, Precedence.BitXor);
        Rule(TokenType.LessLess, null, binary, Precedence.BitShift);
        Rule(TokenType.GreaterGreater, null, binary, Precedence.BitShift);
        // Math
        Rule(TokenType.Plus, unary, binary, Precedence.AdditionSubtraction);
        Rule(TokenType.Minus, unary, binary, Precedence.AdditionSubtraction);
        Rule(TokenType.Star, null, binary, Precedence.Factor);
        Rule(TokenType.StarStar, null, binary, Precedence.Power);
        Rule(TokenType.Slash, null, binary, Precedence.Factor);
        Rule(TokenType.Percent, getNode, binary, Precedence.Factor);
        // Assignment
        Rule(TokenType.Equal, null, assignment, Precedence.Assignment);
        Rule(TokenType.PlusEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.MinusEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.StarEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.StarStarEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.SlashEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.PercentEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.LessLessEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.GreaterGreaterEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.AmpersandEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.PipeEqual, null, assignment, Precedence.Assignment);
        Rule(TokenType.CaretEqual, null, assignment, Precedence.Assignment);
        // Control flow
        Rule(TokenType.If, null, ternary, Precedence.Ternary);
        Rule(TokenType.Elif, null, null, Precedence.None);
        Rule(TokenType.Else, null, null, Precedence.None);
        Rule(TokenType.For, null, null, Precedence.None);
        Rule(TokenType.While, null, null, Precedence.None);
        Rule(TokenType.Break, null, null, Precedence.None);
        Rule(TokenType.Continue, null, null, Precedence.None);
        Rule(TokenType.Pass, null, null, Precedence.None);
        Rule(TokenType.Return, null, null, Precedence.None);
        Rule(TokenType.Match, null, null, Precedence.None);
        Rule(TokenType.When, null, null, Precedence.None);
        // Keywords
        Rule(TokenType.As, null, cast, Precedence.Cast);
        Rule(TokenType.Assert, null, null, Precedence.None);
        Rule(TokenType.Await, await, null, Precedence.None);
        Rule(TokenType.Breakpoint, null, null, Precedence.None);
        Rule(TokenType.Class, null, null, Precedence.None);
        Rule(TokenType.ClassName, null, null, Precedence.None);
        Rule(TokenType.Const, null, null, Precedence.None);
        Rule(TokenType.Enum, null, null, Precedence.None);
        Rule(TokenType.Extends, null, null, Precedence.None);
        Rule(TokenType.Func, lambda, null, Precedence.None);
        Rule(TokenType.In, null, binary, Precedence.ContentTest);
        Rule(TokenType.Is, null, typeTest, Precedence.TypeTest);
        Rule(TokenType.Namespace, null, null, Precedence.None);
        Rule(TokenType.Preload, preload, null, Precedence.None);
        Rule(TokenType.Self, self, null, Precedence.None);
        Rule(TokenType.Signal, null, null, Precedence.None);
        Rule(TokenType.Static, null, null, Precedence.None);
        Rule(TokenType.Super, call, null, Precedence.None);
        Rule(TokenType.Trait, null, null, Precedence.None);
        Rule(TokenType.Var, null, null, Precedence.None);
        Rule(TokenType.Void, null, null, Precedence.None);
        Rule(TokenType.Yield, yield, null, Precedence.None);
        // Punctuation
        Rule(TokenType.BracketOpen, array, subscript, Precedence.Subscript);
        Rule(TokenType.BracketClose, null, null, Precedence.None);
        Rule(TokenType.BraceOpen, dictionary, null, Precedence.None);
        Rule(TokenType.BraceClose, null, null, Precedence.None);
        Rule(TokenType.ParenthesisOpen, grouping, call, Precedence.Call);
        Rule(TokenType.ParenthesisClose, null, null, Precedence.None);
        Rule(TokenType.Comma, null, null, Precedence.None);
        Rule(TokenType.Semicolon, null, null, Precedence.None);
        Rule(TokenType.Period, null, attribute, Precedence.Attribute);
        Rule(TokenType.PeriodPeriod, null, null, Precedence.None);
        Rule(TokenType.PeriodPeriodPeriod, null, null, Precedence.None);
        Rule(TokenType.Colon, null, null, Precedence.None);
        Rule(TokenType.Dollar, getNode, null, Precedence.None);
        Rule(TokenType.ForwardArrow, null, null, Precedence.None);
        Rule(TokenType.Underscore, null, null, Precedence.None);
        // Whitespace
        Rule(TokenType.Newline, null, null, Precedence.None);
        Rule(TokenType.Indent, null, null, Precedence.None);
        Rule(TokenType.Dedent, null, null, Precedence.None);
        // Constants
        Rule(TokenType.ConstPi, builtinConstant, null, Precedence.None);
        Rule(TokenType.ConstTau, builtinConstant, null, Precedence.None);
        Rule(TokenType.ConstInf, builtinConstant, null, Precedence.None);
        Rule(TokenType.ConstNan, builtinConstant, null, Precedence.None);
        // Error message improvement
        Rule(TokenType.VcsConflictMarker, null, null, Precedence.None);
        Rule(TokenType.Backtick, null, null, Precedence.None);
        Rule(TokenType.QuestionMark, null, invalidToken, Precedence.Cast);
        // Special
        Rule(TokenType.Error, null, null, Precedence.None);
        Rule(TokenType.Eof, null, null, Precedence.None);
        return rules;
    }

    // Let's assume this is never invalid, since nothing generates a TK_MAX.
    private static ParseRule GetRule(TokenType tokenType) => s_rules[(int)tokenType];

    private T AllocNode<T>()
        where T : Node, new()
    {
        var node = new T { Next = _list };
        _list = node;

        ResetExtents(node, _previous);
        _nodesInProgress.Add(node);

        return node;
    }

    // Allocates a node for patching up the parse tree when an error occurred.
    // Such nodes don't track their extents as they don't relate to actual tokens.
    private T AllocRecoveryNode<T>()
        where T : Node, new()
    {
        var node = new T { Next = _list };
        _list = node;

        return node;
    }

    private SuiteNode AllocRecoverySuite()
    {
        var suite = AllocRecoveryNode<SuiteNode>();
        suite.ParentBlock = _currentSuite;
        suite.ParentFunction = _currentFunction;
        suite.IsInLoop = _currentSuite!.IsInLoop;
        return suite;
    }

    private void CompleteExtents(Node node)
    {
        while (_nodesInProgress.Count > 0 && _nodesInProgress[^1] != node)
        {
            InternalErrors.Add("Parser bug: Mismatch in extents tracking stack.");
            _nodesInProgress.RemoveAt(_nodesInProgress.Count - 1);
        }
        if (_nodesInProgress.Count == 0)
        {
            InternalErrors.Add("Parser bug: Extents tracking stack is empty.");
        }
        else
        {
            _nodesInProgress.RemoveAt(_nodesInProgress.Count - 1);
        }
    }

    private void UpdateExtents(Node node)
    {
        node.EndLine = _previous.EndLine;
        node.EndColumn = _previous.EndColumn;
        node.EndOffset = _previous.EndOffset;
    }

    private static void ResetExtents(Node node, Token token)
    {
        node.StartLine = token.StartLine;
        node.EndLine = token.EndLine;
        node.StartColumn = token.StartColumn;
        node.EndColumn = token.EndColumn;
        node.StartOffset = token.StartOffset;
        node.EndOffset = token.EndOffset;
    }

    private static void SetSyntheticExtents(Node node)
    {
        node.StartLine = node.EndLine = node.StartColumn = node.EndColumn = -1;
        node.StartOffset = node.EndOffset = -1;
    }

    // A property's inline setter or getter: its header ends where its ":" starts.
    private void SetHeaderEnd(FunctionNode function)
    {
        function.HeaderEndLine = _previous.StartLine;
        function.HeaderEndColumn = _previous.StartColumn;
        function.HeaderEndOffset = _previous.StartOffset;
    }

    private static void ResetExtents(Node node, Node? from)
    {
        if (from == null)
        {
            return;
        }
        node.StartLine = from.StartLine;
        node.EndLine = from.EndLine;
        node.StartColumn = from.StartColumn;
        node.EndColumn = from.EndColumn;
        node.StartOffset = from.StartOffset;
        node.EndOffset = from.EndOffset;
    }

    private static string Itos(long value) => value.ToString(CultureInfo.InvariantCulture);
}
