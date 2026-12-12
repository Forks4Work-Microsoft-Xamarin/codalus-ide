// Ported from Godot Engine's modules/gdscript/gdscript_parser.cpp (the TOOLS_ENABLED documentation comment parsing:
// _process_doc_line, has_comment, parse_doc_comment, parse_class_doc_comment), tag 4.8-stable. Godot Engine is
// MIT-licensed: Copyright (c) 2014-present Godot Engine contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

public sealed partial class GDScriptParser
{
    private enum DocLineState
    {
        Normal,
        InCode,
        InCodeblock,
        InKbd,
    }

    private static void ProcessDocLine(string docLine, ref string text, string spacePrefix, ref DocLineState state)
    {
        var line = docLine;
        if (state == DocLineState.Normal)
        {
            line = line.TrimStart(' ', '\t');
        }
        else if (line.StartsWith(spacePrefix, StringComparison.Ordinal))
        {
            line = line[spacePrefix.Length..];
        }

        var lineJoin = "";
        if (text.Length > 0)
        {
            if (state == DocLineState.Normal)
            {
                if (text.EndsWith("[/codeblock]", StringComparison.Ordinal))
                {
                    lineJoin = "\n";
                }
                else if (text.EndsWith("[br]", StringComparison.Ordinal))
                {
                    // We want to replace `[br][br]` with `\n` (paragraph), so we move the trailing `[br]` here.
                    text = text[..^4]; // `-len("[br]")`.
                    line = "[br]" + line;
                }
                else if (!text.EndsWith('\n') && line.Length == 0)
                {
                    lineJoin = "\n";
                }
                else if (!text.EndsWith('\n'))
                {
                    lineJoin = " ";
                }
            }
            else
            {
                lineJoin = "\n";
            }
        }

        var result = "";
        var from = 0;
        var bufferStart = 0;
        var len = line.Length;
        var process = true;
        while (process)
        {
            switch (state)
            {
                case DocLineState.Normal:
                {
                    var lbPos = from < len ? line.IndexOf('[', from) : -1;
                    if (lbPos < 0)
                    {
                        process = false;
                        break;
                    }
                    var rbPos = lbPos + 1 < len ? line.IndexOf(']', lbPos + 1) : -1;
                    if (rbPos < 0)
                    {
                        process = false;
                        break;
                    }

                    from = rbPos + 1;

                    var tag = line.Substring(lbPos + 1, rbPos - lbPos - 1);
                    if (tag == "br")
                    {
                        if (Substr(line, from, 4) == "[br]")
                        {
                            // `len("[br]")`.
                            // Replace `[br][br]` with `\n` (paragraph).
                            result += line[bufferStart..lbPos] + '\n';
                            from += 4; // `len("[br]")`.
                            bufferStart = from;
                        }
                    }
                    else if (tag == "code" || tag.StartsWith("code ", StringComparison.Ordinal))
                    {
                        state = DocLineState.InCode;
                    }
                    else if (tag == "codeblock" || tag.StartsWith("codeblock ", StringComparison.Ordinal))
                    {
                        if (lbPos == 0)
                        {
                            lineJoin = "\n";
                        }
                        else
                        {
                            result += line[bufferStart..lbPos] + '\n';
                        }
                        result += "[" + tag + "]";
                        if (from < len)
                        {
                            result += '\n';
                        }

                        state = DocLineState.InCodeblock;
                        bufferStart = from;
                    }
                    else if (tag == "kbd")
                    {
                        state = DocLineState.InKbd;
                    }
                    break;
                }
                case DocLineState.InCode:
                {
                    var pos = from <= len ? line.IndexOf("[/code]", from, StringComparison.Ordinal) : -1;
                    if (pos < 0)
                    {
                        process = false;
                        break;
                    }

                    from = pos + 7; // `len("[/code]")`.

                    state = DocLineState.Normal;
                    break;
                }
                case DocLineState.InCodeblock:
                {
                    var pos = from <= len ? line.IndexOf("[/codeblock]", from, StringComparison.Ordinal) : -1;
                    if (pos < 0)
                    {
                        process = false;
                        break;
                    }

                    from = pos + 12; // `len("[/codeblock]")`.

                    if (pos == 0)
                    {
                        lineJoin = "\n";
                    }
                    else
                    {
                        result += Substr(line, bufferStart, pos - bufferStart) + '\n';
                    }
                    result += "[/codeblock]";
                    if (from < len)
                    {
                        result += '\n';
                    }

                    state = DocLineState.Normal;
                    bufferStart = from;
                    break;
                }
                case DocLineState.InKbd:
                {
                    var pos = from <= len ? line.IndexOf("[/kbd]", from, StringComparison.Ordinal) : -1;
                    if (pos < 0)
                    {
                        process = false;
                        break;
                    }

                    from = pos + 6; // `len("[/kbd]")`.

                    state = DocLineState.Normal;
                    break;
                }
            }
        }

        result += bufferStart < len ? line[bufferStart..] : "";
        if (state == DocLineState.Normal)
        {
            result = result.TrimEnd(' ', '\t');
        }

        text += lineJoin + result;
    }

    // Godot's String::substr: clamps to the string's end, and a negative length means to the end.
    private static string Substr(string s, int from, int length)
    {
        if (from < 0 || from >= s.Length)
        {
            return "";
        }
        if (length < 0 || from + length > s.Length)
        {
            length = s.Length - from;
        }
        return s.Substring(from, length);
    }

    private bool HasComment(int line, bool mustBeDoc = false)
    {
        var hasComment = _tokenizer!.Comments.TryGetValue(line, out var comment);
        // If there are no comments or if we don't care whether the comment
        // is a docstring, we have our result.
        if (!mustBeDoc || !hasComment)
        {
            return hasComment;
        }

        return comment.Comment.StartsWith("##", StringComparison.Ordinal);
    }

    private (int FirstLine, string SpacePrefix) FindDocCommentStart(int lastLine, bool singleLine)
    {
        var comments = _tokenizer!.Comments;
        var line = lastLine;

        if (!singleLine)
        {
            while (comments.TryGetValue(line - 1, out var previous) && previous.NewLine && previous.Comment.StartsWith("##", StringComparison.Ordinal))
            {
                line--;
            }
        }

        _maxScriptDocLine = Math.Min(_maxScriptDocLine, line - 1);

        var first = comments[line].Comment;
        var i = 2;
        for (; i < first.Length; i++)
        {
            if (first[i] != ' ')
            {
                break;
            }
        }
        return (line, new string(' ', i - 2));
    }

    private static string TrimDocPrefix(string comment) =>
        comment.StartsWith("##", StringComparison.Ordinal) ? comment[2..] : comment;

    private MemberDocData ParseDocComment(int lastLine, bool singleLine = false)
    {
        if (!HasComment(lastLine, true))
        {
            InternalErrors.Add("Condition \"!has_comment(p_line, true)\" is true.");
            return new MemberDocData();
        }

        var comments = _tokenizer!.Comments;
        var (line, spacePrefix) = FindDocCommentStart(lastLine, singleLine);

        var state = DocLineState.Normal;
        var result = new MemberDocData();

        while (line <= lastLine)
        {
            var docLine = TrimDocPrefix(comments[line].Comment);
            line++;

            if (state == DocLineState.Normal)
            {
                var strippedLine = GodotString.StripEdges(docLine);
                if (strippedLine == "@deprecated" || strippedLine.StartsWith("@deprecated:", StringComparison.Ordinal))
                {
                    result.IsDeprecated = true;
                    if (strippedLine.StartsWith("@deprecated:", StringComparison.Ordinal))
                    {
                        result.DeprecatedMessage = GodotString.StripEdges(strippedLine["@deprecated:".Length..]);
                    }
                    continue;
                }
                else if (strippedLine == "@experimental" || strippedLine.StartsWith("@experimental:", StringComparison.Ordinal))
                {
                    result.IsExperimental = true;
                    if (strippedLine.StartsWith("@experimental:", StringComparison.Ordinal))
                    {
                        result.ExperimentalMessage = GodotString.StripEdges(strippedLine["@experimental:".Length..]);
                    }
                    continue;
                }
            }

            ProcessDocLine(docLine, ref result.Description, spacePrefix, ref state);
        }

        return result;
    }

    private ClassDocData ParseClassDocComment(int lastLine, bool singleLine = false)
    {
        if (!HasComment(lastLine, true))
        {
            InternalErrors.Add("Condition \"!has_comment(p_line, true)\" is true.");
            return new ClassDocData();
        }

        var comments = _tokenizer!.Comments;
        var (line, spacePrefix) = FindDocCommentStart(lastLine, singleLine);

        var state = DocLineState.Normal;
        var isInBrief = true;
        var result = new ClassDocData();

        while (line <= lastLine)
        {
            var docLine = TrimDocPrefix(comments[line].Comment);
            line++;

            if (state == DocLineState.Normal)
            {
                var strippedLine = GodotString.StripEdges(docLine);

                // A blank line separates the description from the brief.
                if (isInBrief && result.Brief.Length > 0 && strippedLine.Length == 0)
                {
                    isInBrief = false;
                    continue;
                }

                if (strippedLine.StartsWith("@tutorial", StringComparison.Ordinal))
                {
                    string title;
                    string link;

                    var beginScan = "@tutorial".Length;
                    if (beginScan >= strippedLine.Length)
                    {
                        continue; // Invalid syntax.
                    }

                    if (strippedLine[beginScan] == ':')
                    {
                        // No title.
                        // Syntax: ## @tutorial: https://godotengine.org/ // The title argument is optional.
                        title = "";
                        link = GodotString.StripEdges(strippedLine["@tutorial:".Length..]);
                    }
                    else
                    {
                        /* Syntax:
                         *   @tutorial ( The Title Here )         :         https://the.url/
                         *             ^ open           ^ close   ^ colon   ^ url
                         */
                        var openBracketPos = beginScan;
                        while (openBracketPos < strippedLine.Length && (strippedLine[openBracketPos] == ' ' || strippedLine[openBracketPos] == '\t'))
                        {
                            openBracketPos++;
                        }
                        if (openBracketPos == strippedLine.Length || strippedLine[openBracketPos++] != '(')
                        {
                            continue; // Invalid syntax.
                        }
                        var closeBracketPos = openBracketPos;
                        while (closeBracketPos < strippedLine.Length && strippedLine[closeBracketPos] != ')')
                        {
                            closeBracketPos++;
                        }
                        if (closeBracketPos == strippedLine.Length)
                        {
                            continue; // Invalid syntax.
                        }

                        var colonPos = closeBracketPos + 1;
                        while (colonPos < strippedLine.Length && (strippedLine[colonPos] == ' ' || strippedLine[colonPos] == '\t'))
                        {
                            colonPos++;
                        }
                        if (colonPos == strippedLine.Length || strippedLine[colonPos++] != ':')
                        {
                            continue; // Invalid syntax.
                        }

                        title = GodotString.StripEdges(strippedLine[openBracketPos..closeBracketPos]);
                        link = GodotString.StripEdges(Substr(strippedLine, colonPos, -1));
                    }

                    result.Tutorials.Add((title, link));
                    continue;
                }
                else if (strippedLine == "@deprecated" || strippedLine.StartsWith("@deprecated:", StringComparison.Ordinal))
                {
                    result.IsDeprecated = true;
                    if (strippedLine.StartsWith("@deprecated:", StringComparison.Ordinal))
                    {
                        result.DeprecatedMessage = GodotString.StripEdges(strippedLine["@deprecated:".Length..]);
                    }
                    continue;
                }
                else if (strippedLine == "@experimental" || strippedLine.StartsWith("@experimental:", StringComparison.Ordinal))
                {
                    result.IsExperimental = true;
                    if (strippedLine.StartsWith("@experimental:", StringComparison.Ordinal))
                    {
                        result.ExperimentalMessage = GodotString.StripEdges(strippedLine["@experimental:".Length..]);
                    }
                    continue;
                }
            }

            if (isInBrief)
            {
                ProcessDocLine(docLine, ref result.Brief, spacePrefix, ref state);
            }
            else
            {
                ProcessDocLine(docLine, ref result.Description, spacePrefix, ref state);
            }
        }

        return result;
    }
}
