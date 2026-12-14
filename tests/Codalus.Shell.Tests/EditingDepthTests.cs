using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Codalus.Shell.Editor;
using Codalus.Workbench.Snippets;

namespace Codalus.Shell.Tests;

/// <summary>M12b in the editor: snippets.</summary>
public class EditingDepthTests
{
    private static async Task<CodeEditorController> OpenAsync(ShellFixture f, string path)
    {
        var document = await f.Shell.OpenFileAsync(path);
        Assert.NotNull(document);
        await ShellFixture.PumpUntil(() => document.Controller is not null);
        return document.Controller!;
    }

    private static string Snippet(ShellFixture f, string name) => f.Shell.Workbench.Snippets.For("csharp").Single(s => s.Name == name).Body;

    [AvaloniaFact]
    public async Task Editing_commands_history_autorecover_and_format_on_save()
    {
        await using var f = ShellFixture.Create();
        var folder = await f.OpenLanguageFeaturesAsync();
        var shapesPath = Path.Combine(folder, "src", "Lib", "Shapes.cs");
        var editor = await OpenAsync(f, shapesPath);
        var text = editor.Model.Text;
        int LineOf(string marker) => text.GetLineByOffset(text.Text.IndexOf(marker, StringComparison.Ordinal)).LineNumber;

        // Duplicate a line, then move it up and down.
        editor.Editor.CaretOffset = text.Text.IndexOf("public double Radius", StringComparison.Ordinal);
        editor.Editor.TextArea.Focus();
        await f.RunAsync("editor.action.duplicateSelection");
        Assert.Equal(2, text.Text.Split("public double Radius").Length - 1);
        Assert.Equal(LineOf("public double Radius") + 1, editor.Caret.Line);
        var before = editor.Caret.Line;
        await f.RunAsync("editor.action.moveLinesUpAction");
        Assert.Equal(before - 1, editor.Caret.Line);
        await f.RunAsync("editor.action.moveLinesDownAction");
        Assert.Equal(before, editor.Caret.Line);
        editor.Editor.Undo();
        editor.Editor.Undo();
        editor.Editor.Undo();
        Assert.Equal(1, text.Text.Split("public double Radius").Length - 1);

        // Expand Selection goes outwards through the syntax; Shrink goes back.
        editor.Editor.CaretOffset = text.Text.IndexOf("Radius * Radius", StringComparison.Ordinal) + 2;
        await editor.ExpandSelectionAsync();
        Assert.Equal("Radius", editor.Editor.SelectedText);
        await editor.ExpandSelectionAsync();
        Assert.Equal("System.Math.PI * Radius", editor.Editor.SelectedText);
        await editor.ExpandSelectionAsync();
        Assert.Equal("System.Math.PI * Radius * Radius", editor.Editor.SelectedText);
        editor.ShrinkSelection();
        Assert.Equal("System.Math.PI * Radius", editor.Editor.SelectedText);
        editor.Editor.TextArea.ClearSelection();

        // Typing /// above a method writes its documentation comment.
        var describe = text.GetLineByNumber(LineOf("public override string Describe(int precision) => \"Circle"));
        text.Insert(describe.Offset, "    //\n");
        editor.Editor.CaretOffset = describe.Offset + "    //".Length;
        editor.Editor.TextArea.PerformTextInput("/");
        await ShellFixture.PumpUntil(() => text.Text.Contains("/// <param name=\"precision\"></param>", StringComparison.Ordinal), seconds: 30);
        Assert.Contains("/// <returns></returns>", text.Text, StringComparison.Ordinal);
        Assert.Equal(LineOf("/// <param name=\"precision\"></param>") - 2, editor.Caret.Line); // on the summary's empty line

        // Bookmarks: toggled on the caret's line, moved by an edit above, visited with Next.
        var circleLine = LineOf("public sealed class Circle");
        editor.Editor.CaretOffset = text.GetLineByNumber(circleLine).Offset;
        await f.RunAsync("bookmarks.toggle");
        await ShellFixture.PumpUntil(() => editor.BookmarkMargin.Lines.SequenceEqual([circleLine]));
        text.Insert(0, "// moved\n");
        await ShellFixture.PumpUntil(() => f.Shell.Bookmarks.For(shapesPath).Single().Line == circleLine + 1);
        editor.Editor.CaretOffset = 0;
        await f.Shell.NextBookmarkAsync(1);
        Assert.Equal(circleLine + 1, editor.Caret.Line);
        Assert.Single(f.Shell.BookmarkList.Rows);
        text.Remove(0, "// moved\n".Length);

        // The Task List collects TODO and HACK comments, unsaved text included.
        text.Insert(0, "// TODO: tidy the shapes\n/* HACK keep for now */\n");
        await f.Shell.TaskList.RefreshAsync();
        Assert.Contains(f.Shell.TaskList.Rows, r => r is { Token: "TODO", Text: "tidy the shapes", Line: 1 } && r.Path == shapesPath);
        Assert.Contains(f.Shell.TaskList.Rows, r => r is { Token: "HACK", Text: "keep for now", Line: 2 });
        f.Shell.TaskList.Filter = "tidy";
        Assert.Single(f.Shell.TaskList.Rows);
        text.Remove(0, "// TODO: tidy the shapes\n/* HACK keep for now */\n".Length);

        // The clipboard ring keeps copies.
        editor.Editor.Select(text.Text.IndexOf("IShape", StringComparison.Ordinal), "IShape".Length);
        f.Press(Key.C, RawInputModifiers.Control);
        Assert.Equal("IShape", f.Shell.ClipboardRing[0]);

        // Format on save; each save is kept in the local history.
        await f.Shell.Workbench.Settings.SetAsync(ShellHost.FormatOnSaveSetting, true, Workbench.Settings.SettingScope.User, TestContext.Current.CancellationToken);
        text.Insert(text.TextLength, "\ninternal static class Spacing{public static int  Value=1 ;}\n");
        await f.Shell.SaveActiveDocumentAsync();
        Assert.Contains("public static int Value = 1;", await File.ReadAllTextAsync(shapesPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        text.Insert(text.TextLength, "// second\n");
        await f.Shell.SaveActiveDocumentAsync();
        await ShellFixture.PumpUntil(() => f.Shell.History.Entries(shapesPath).Count == 2);
        var first = f.Shell.History.Entries(shapesPath)[1];
        ShellHost.RestoreFromHistory(editor.Model, first.Read());
        Assert.DoesNotContain("// second", text.Text, StringComparison.Ordinal);
        Assert.True(editor.Model.IsModified);

        // AutoRecover: modified documents are backed up, and a clean exit removes the backups.
        f.Shell.BackUpModifiedDocuments();
        var backups = Path.Combine(f.UserData, "state", "backups");
        await ShellFixture.PumpUntil(() => Directory.Exists(backups) && Directory.EnumerateFiles(backups).Any());
        f.Shell.DeleteAllBackups();
        Assert.False(Directory.Exists(backups));
    }

    [AvaloniaFact]
    public async Task The_dialog_checklist_reorders_and_returns_the_checked_items()
    {
        var dialogs = new ViewModels.DialogViewModel();
        var showing = dialogs.ShowAsync(new ViewModels.DialogRequest("Change Signature", "Reorder", ["OK", "Cancel"])
        {
            Choices = [new("a", "int a", true), new("b", "int b", true), new("c", "int c", true)],
            Reorderable = true,
        });
        Assert.True(dialogs.HasChoices);
        dialogs.SelectedChoice = dialogs.Choices[2];
        dialogs.MoveChoice(-1); // c before b
        dialogs.Choices.Single(c => c.Id == "a").IsChecked = false;
        dialogs.Accept();
        var result = await showing;
        Assert.Equal(["c", "b"], result.Checked);
    }

    [Fact]
    public void Xml_becomes_classes_for_the_xml_serializer()
    {
        var code = Infrastructure.XmlClassGenerator.Generate("""
            <catalog xmlns="urn:books" version="2">
              <book id="b1" available="true">
                <title>Dune</title>
                <price>9.99</price>
                <published>1965-08-01</published>
                <author>Frank Herbert</author>
              </book>
              <book id="b2" available="false">
                <title>Emma</title>
                <price>5</price>
                <published>1815-12-23</published>
                <author>Jane Austen</author>
                <note lang="en">A classic.</note>
              </book>
            </catalog>
            """);

        Assert.StartsWith("[System.Xml.Serialization.XmlRoot(\"catalog\", Namespace = \"urn:books\")]\npublic class Catalog", code, StringComparison.Ordinal);
        Assert.Contains("[System.Xml.Serialization.XmlAttribute(\"version\")]\n    public int Version { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("[System.Xml.Serialization.XmlElement(\"book\")]\n    public List<Book> Books { get; set; } = [];", code, StringComparison.Ordinal); // repeated: a list
        Assert.Contains("public class Book", code, StringComparison.Ordinal);
        Assert.Contains("public bool Available { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public string Title { get; set; } = string.Empty;", code, StringComparison.Ordinal);
        Assert.Contains("public decimal Price { get; set; }", code, StringComparison.Ordinal); // 9.99 and 5
        Assert.Contains("public DateTime Published { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public Note Note { get; set; }", code, StringComparison.Ordinal); // attributes and text: a class
        Assert.Contains("[System.Xml.Serialization.XmlText]\n    public string Value { get; set; }", code, StringComparison.Ordinal);
        Assert.Throws<System.Xml.XmlException>(() => Infrastructure.XmlClassGenerator.Generate("<unclosed>"));
    }

    [Fact]
    public void Json_becomes_classes()
    {
        var code = Infrastructure.JsonClassGenerator.Generate("""
            { "id": 1, "name": "Ada", "big": 9999999999, "score": 1.5, "tags": ["a"], "created_at": "2026-10-10T12:00:00Z",
              "orders": [ { "id": 1, "total": 2 }, { "id": 2, "total": 2.5, "note": null } ] }
            """, "Root");

        Assert.Contains("public class Root", code, StringComparison.Ordinal);
        Assert.Contains("public int Id { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public long Big { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public double Score { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public List<string> Tags { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("[System.Text.Json.Serialization.JsonPropertyName(\"created_at\")]", code, StringComparison.Ordinal);
        Assert.Contains("public DateTimeOffset CreatedAt { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public List<Order> Orders { get; set; }", code, StringComparison.Ordinal);
        Assert.Contains("public class Order", code, StringComparison.Ordinal);
        Assert.Contains("public double Total { get; set; }", code, StringComparison.Ordinal); // the widest of 2 and 2.5
    }

    [AvaloniaFact]
    public async Task The_snippets_manager_lists_each_languages_snippets_and_copies_and_removes_yours()
    {
        await using var f = ShellFixture.Create();
        var manager = f.Shell.OpenSnippetsManager();
        await manager.LoadAsync();
        Assert.Contains("csharp", manager.Languages);
        Assert.Contains("vb", manager.Languages);
        Assert.Equal("csharp", manager.Language);
        var prop = Assert.Single(manager.Snippets, s => s.Name == "prop");
        Assert.Equal("Built in", prop.Source);

        // Search filters by name, prefix and description; another language lists its own.
        manager.Search = "propfull";
        Assert.Equal(["propfull"], manager.Snippets.Select(s => s.Name));
        manager.Search = string.Empty;
        manager.Language = "vb";
        Assert.Contains(manager.Snippets, s => s.Name == "foreach");
        manager.Language = "csharp";

        // Copy a built-in snippet to yours: yours replaces it; remove yours: the built-in one is back.
        manager.Selected = manager.Snippets.Single(s => s.Name == "prop");
        manager.CopyToUser();
        ShellFixture.Pump();
        var yours = Assert.Single(manager.Snippets, s => s.Name == "prop");
        Assert.True(yours.IsUser);
        Assert.Equal("Yours", yours.Source);
        manager.Selected = yours;
        var removing = manager.RemoveAsync();
        ShellFixture.Pump();
        f.Shell.Dialogs.Accept();
        await removing;
        ShellFixture.Pump();
        Assert.False(Assert.Single(manager.Snippets, s => s.Name == "prop").IsUser);
    }

    [AvaloniaFact]
    public async Task Snippets_turned_off_in_the_manager_are_offered_nowhere_until_turned_on_again()
    {
        await using var f = ShellFixture.Create();
        var settingsFile = f.Shell.Workbench.Paths.SettingsFile;
        string? Settings() => ShellFixture.ReadJson(settingsFile); // null while the shell writes it
        var manager = f.Shell.OpenSnippetsManager();
        await manager.LoadAsync();
        Assert.True(manager.SnippetSuggestions);

        // Clearing a row's check box turns the snippet off: still listed (dimmed), gone from what's offered, in the settings.
        var exception = Assert.Single(manager.Snippets, s => s.Name == "exception");
        Assert.True(exception.IsEnabled);
        exception.IsEnabled = false;
        Assert.DoesNotContain(f.Shell.Workbench.Snippets.For("csharp"), s => s.Name == "exception");
        Assert.Contains(f.Shell.Workbench.Snippets.For("csharp", includeDisabled: true), s => s.Name == "exception");
        await ShellFixture.PumpUntil(() => Settings()?.Contains("\"csharp/exception\"", StringComparison.Ordinal) == true, describe: () => Settings() ?? "(being written)");
        Assert.Equal(["csharp/exception"], f.Shell.Workbench.Settings.GetStrings(ShellHost.DisabledSnippetsSetting));
        ShellFixture.Pump();
        exception = Assert.Single(manager.Snippets, s => s.Name == "exception");
        Assert.False(exception.IsEnabled);
        Assert.Contains("off", exception.AccessibleName, StringComparison.Ordinal);
        Assert.Contains("1 turned off", manager.Status, StringComparison.Ordinal);

        // Space on its row turns it on again; the setting goes.
        manager.Selected = exception;
        manager.ToggleSelected();
        Assert.True(exception.IsEnabled);
        Assert.Contains(f.Shell.Workbench.Snippets.For("csharp"), s => s.Name == "exception");
        await ShellFixture.PumpUntil(() => Settings()?.Contains(ShellHost.DisabledSnippetsSetting, StringComparison.Ordinal) == false, describe: () => Settings() ?? "(being written)");

        // The setting written elsewhere (by hand, Settings Sync) turns them off too, the row with it; yours of the same name as well.
        manager.Selected = manager.Snippets.Single(s => s.Name == "prop");
        manager.CopyToUser();
        ShellFixture.Pump();
        await f.Shell.Workbench.Settings.SetAsync(ShellHost.DisabledSnippetsSetting, System.Text.Json.JsonElement.Parse("[\"csharp/prop\"]"), Workbench.Settings.SettingScope.User, CancellationToken.None);
        await ShellFixture.PumpUntil(() => !Assert.Single(manager.Snippets, s => s.Name == "prop").IsEnabled);
        Assert.True(Assert.Single(manager.Snippets, s => s.Name == "prop").IsUser);
        Assert.DoesNotContain(f.Shell.Workbench.Snippets.For("csharp"), s => s.Name == "prop");

        // The check box above the list turns the completion list's snippets off (editor.snippetSuggestions: none) and on.
        manager.SnippetSuggestions = false;
        await ShellFixture.PumpUntil(() => !f.Shell.SnippetSuggestions && !manager.SnippetSuggestions);
        await ShellFixture.PumpUntil(() => Settings()?.Contains("\"editor.snippetSuggestions\": \"none\"", StringComparison.Ordinal) == true, describe: () => Settings() ?? "(being written)");
        await ShellFixture.PumpUntil(() => !f.Shell.EditorOptions.For("csharp").SnippetSuggestions);
        manager.SnippetSuggestions = true;
        await ShellFixture.PumpUntil(() => f.Shell.SnippetSuggestions && f.Shell.EditorOptions.For("csharp").SnippetSuggestions);
        await ShellFixture.PumpUntil(() => Settings()?.Contains("editor.snippetSuggestions", StringComparison.Ordinal) == false, describe: () => Settings() ?? "(being written)");
    }

    [AvaloniaFact]
    public async Task A_snippet_turned_off_and_on_again_quickly_is_offered_as_its_setting_says()
    {
        // The setting's handler read editor.snippets.disabled and then set the registry: two reloads' handlers, on two
        // threads, could read the off and on values in one order and set them in the other, so the registry kept a
        // snippet off that the setting had on (macOS smoke, the nightly's run 48291954956).
        await using var f = ShellFixture.Create();
        var manager = f.Shell.OpenSnippetsManager();
        await manager.LoadAsync();
        var exception = Assert.Single(manager.Snippets, s => s.Name == "exception");
        for (var i = 0; i < 40; i++)
        {
            exception.IsEnabled = false;
            await Task.Delay(i % 4);
            exception.IsEnabled = true;
            await Task.Delay(i % 3);
        }

        await ShellFixture.PumpUntil(() => f.Shell.Workbench.Settings.GetStrings(ShellHost.DisabledSnippetsSetting).Count == 0);
        await Task.Delay(500);
        ShellFixture.Pump();
        Assert.Empty(f.Shell.Workbench.Settings.GetStrings(ShellHost.DisabledSnippetsSetting));
        Assert.Empty(f.Shell.Workbench.Snippets.Disabled);
        Assert.Contains(f.Shell.Workbench.Snippets.For("csharp"), s => s.Name == "exception");
    }

    [Theory]
    [InlineData(true, "source.js", "comment.line.double-slash.js")]
    [InlineData(true, "source.js", "comment.block.documentation.js", "punctuation.definition.comment.begin.js")]
    [InlineData(true, "source.ts", "string.quoted.double.ts")]
    [InlineData(true, "text.html.basic", "meta.tag.html", "string.quoted.double.html")]
    [InlineData(true, "source.ts", "string.template.ts", "punctuation.definition.string.template.begin.ts")]
    [InlineData(false, "source.ts", "string.template.ts", "meta.template.expression.ts", "punctuation.definition.template-expression.begin.ts")]
    [InlineData(false, "source.ts", "string.template.ts", "meta.embedded.line.ts")]
    [InlineData(false, "source.cs", "string.quoted.double.cs", "meta.interpolation.cs", "variable.other.cs")]
    [InlineData(false, "source.js", "string.quoted.double.js", "punctuation.definition.string.end.js")]
    [InlineData(false, "text.html.basic", "string.quoted.double.html", "source.js")]
    [InlineData(false, "source.js", "meta.function.js", "entity.name.function.js")]
    [InlineData(false, "source.js")]
    public void A_grammars_innermost_comment_or_string_scope_decides_where_snippets_are_left_out(bool expected, params string[] scopes) =>
        Assert.Equal(expected, CodeEditorController.InCommentOrString(scopes));

    [AvaloniaFact]
    public async Task Completion_offers_no_snippets_in_documentation_comments_nor_when_they_are_turned_off()
    {
        await using var f = ShellFixture.Create();
        var folder = await f.OpenLanguageFeaturesAsync();
        var editor = await OpenAsync(f, Path.Combine(folder, "src", "Lib", "Shapes.cs"));
        var text = editor.Model.Text;
        bool OurSnippet(CompletionData d) => d.Item is { Kind: LanguageServices.Protocol.CompletionItemKind.Snippet, Data: null };
        string Describe() => $"window {(editor.CompletionWindow is { } window ? string.Join(", ", window.CompletionList.CompletionData.OfType<CompletionData>().Take(20).Select(d => $"{d.Text} ({d.Item.Kind})")) : "none")}; log:\n"
            + f.Shell.Workbench.Output.GetOrCreate("codalus.languages", "Language Services").GetText();

        async Task<IReadOnlyList<CompletionData>> CompleteAsync(string line, string expected)
        {
            editor.CompletionWindow?.Close();
            var at = text.GetLineByOffset(text.Text.IndexOf("public static double Scale(IShape", StringComparison.Ordinal)).Offset;
            text.Insert(at, line + "\n");
            editor.Editor.CaretOffset = at + line.Length;
            editor.Editor.TextArea.Focus();
            editor.ShowCompletion();
            await ShellFixture.PumpUntil(() => editor.CompletionWindow?.CompletionList.CompletionData.Any(d => d.Text.StartsWith(expected, StringComparison.Ordinal)) == true, seconds: 90, describe: Describe);
            var items = editor.CompletionWindow!.CompletionList.CompletionData.OfType<CompletionData>().ToList();
            editor.CompletionWindow.Close();
            text.Remove(at, line.Length + 1);
            return items;
        }

        // In code the snippet comes after the C# service's items (Exception, the class); in a documentation comment, the
        // service's <exception> tag only (#692).
        Assert.Contains(await CompleteAsync("    exc", "Exception"), d => OurSnippet(d) && d.Text == "exception");
        Assert.DoesNotContain(await CompleteAsync("    /// <exc", "exception"), OurSnippet);

        // In a comment the service has nothing, and the snippets that would have come alone don't either.
        var log = f.Shell.Workbench.Output.GetOrCreate("codalus.languages", "Language Services");
        int NotShown() => log.GetText().Split('\n').Count(l => l.Contains("completion not shown (0 items, 0 snippets (in a comment or string)", StringComparison.Ordinal));
        var before = NotShown();
        var comment = "    // a comment about exc";
        var at = text.GetLineByOffset(text.Text.IndexOf("public static double Scale(IShape", StringComparison.Ordinal)).Offset;
        text.Insert(at, comment + "\n");
        editor.Editor.CaretOffset = at + comment.Length;
        editor.ShowCompletion();
        await ShellFixture.PumpUntil(() => NotShown() > before, seconds: 90, describe: Describe);
        Assert.Null(editor.CompletionWindow);
        text.Remove(at, comment.Length + 1);

        // editor.snippetSuggestions: none leaves them out in code too.
        await f.Shell.Workbench.Settings.SetAsync(EditorOptions.SnippetSuggestionsKey, EditorOptions.SnippetSuggestionsNone, Workbench.Settings.SettingScope.User, CancellationToken.None);
        await ShellFixture.PumpUntil(() => !f.Shell.EditorOptions.For("csharp").SnippetSuggestions);
        Assert.DoesNotContain(await CompleteAsync("    exc", "Exception"), d => d.Item.Kind == LanguageServices.Protocol.CompletionItemKind.Snippet);
    }

    [AvaloniaFact]
    public async Task Snippet_fields_follow_their_numbers_and_offer_their_choices()
    {
        await using var f = ShellFixture.Create();
        var path = Path.Combine(Path.GetTempPath(), "codalus-snippet-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, string.Empty, TestContext.Current.CancellationToken);
        try
        {
            var editor = await OpenAsync(f, path);
            editor.Editor.TextArea.Focus();

            // $2 comes first in the text, but Tab follows the numbers: $1 (a choice), then $2, then $0.
            editor.InsertSnippet("${2:second} ${1|alpha,beta,gamma|} $0!", surround: false);
            ShellFixture.Pump();
            var session = Editor.SnippetEngine.SessionOf(editor.Editor.TextArea);
            Assert.NotNull(session);
            Assert.Equal([1, 2], session!.Order);
            Assert.Equal(1, session.Current);
            Assert.Equal(["alpha", "beta", "gamma"], session.Choices);

            // Picking beta from the list replaces the field.
            f.Press(Key.Down);
            f.Press(Key.Enter);
            Assert.Equal("second beta !", editor.Model.Text.Text);
            Assert.True(session.IsActive);

            f.Press(Key.Tab);
            Assert.Equal(2, session.Current);
            f.Type("two");
            f.Press(Key.Tab); // past the last field: done, at $0
            Assert.False(session.IsActive);
            Assert.Equal("two beta !", editor.Model.Text.Text);
            Assert.Equal("two beta ".Length, editor.Editor.CaretOffset);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Snippets_insert_with_fields_surround_selections_and_come_from_completion_and_imports()
    {
        await using var f = ShellFixture.Create();
        var folder = await f.OpenLanguageFeaturesAsync();
        var editor = await OpenAsync(f, Path.Combine(folder, "src", "Lib", "Shapes.cs"));
        var text = editor.Model.Text;

        // prop: the type field is selected; typing replaces it, Tab goes to the name, Enter ends at $0.
        var anchor = text.Text.IndexOf("public static double Scale(IShape", StringComparison.Ordinal);
        editor.Editor.CaretOffset = anchor;
        editor.Editor.TextArea.Focus();
        editor.InsertSnippet(Snippet(f, "prop"), surround: false);
        ShellFixture.Pump();
        f.Type("string");
        f.Press(Key.Tab);
        f.Type("Name");
        f.Press(Key.Enter);
        Assert.Contains("public string Name { get; set; }", text.Text, StringComparison.Ordinal);

        // propfull mirrors the type and the field name.
        editor.Editor.CaretOffset = text.Text.IndexOf("public static double Scale(IShape", StringComparison.Ordinal);
        editor.InsertSnippet(Snippet(f, "propfull"), surround: false);
        ShellFixture.Pump();
        f.Type("long");
        f.Press(Key.Enter);
        Assert.Contains("private long myVar;", text.Text, StringComparison.Ordinal);
        Assert.Contains("public long MyProperty", text.Text, StringComparison.Ordinal);

        // Surround With: the selected statement inside an if.
        var target = "shape.Area() * factor";
        var start = text.Text.IndexOf(target, StringComparison.Ordinal);
        editor.Editor.Select(start, target.Length);
        editor.InsertSnippet(Snippet(f, "region"), surround: true);
        ShellFixture.Pump();
        f.Press(Key.Enter);
        Assert.Matches(@"#region MyRegion\s+shape\.Area\(\) \* factor\s+#endregion", text.Text);
        editor.Editor.Undo();

        // Completion offers snippets after the language service's items; committing one inserts it with its fields.
        var line = text.GetLineByOffset(text.Text.IndexOf("public static double Scale(IShape", StringComparison.Ordinal));
        editor.Editor.CaretOffset = line.Offset;
        f.Type("cw");
        editor.ShowCompletion();
        // What the completion was when "cw" never showed: it timed out after 90 s on macOS CI (run 44030324314) with
        // nothing to say whether a window was open (and with what), the request was dropped, or the C# service answered.
        await ShellFixture.PumpUntil(() => editor.CompletionWindow?.CompletionList.CompletionData.Any(d => d.Text == "cw") == true, seconds: 90, describe: () =>
            $"window {(editor.CompletionWindow is { } window ? $"open with {window.CompletionList.CompletionData.Count} item(s) from {window.StartOffset} ({string.Join(", ", window.CompletionList.CompletionData.Take(8).Select(d => d.Text))})" : "none")}; "
            + $"caret {editor.Editor.CaretOffset}, text before it '{text.GetText(Math.Max(0, editor.Editor.CaretOffset - 30), Math.Min(30, editor.Editor.CaretOffset))}'; "
            + $"the C# service {f.Shell.Languages.Status(ShellHost.CSharpLanguageId)}, client {f.Shell.Languages.RunningClient("csharp") is not null}; snippets {f.Shell.Workbench.Snippets.For("csharp").Count}. Log:\n"
            + f.Shell.Workbench.Output.GetOrCreate("codalus.languages", "Language Services").GetText());
        editor.CompletionWindow!.CompletionList.SelectItem("cw");
        await ShellFixture.PumpUntil(() => (editor.CompletionWindow?.CompletionList.SelectedItem as CompletionData)?.Item.Kind == LanguageServices.Protocol.CompletionItemKind.Snippet);
        f.Press(Key.Enter);
        await ShellFixture.PumpUntil(() => text.Text.Contains("Console.WriteLine();", StringComparison.Ordinal));

        // The classic IDE's snippets import into the user's snippets.
        f.Shell.ImportSnippets(SnippetRegistry.ParseVisualStudio("""
            <CodeSnippets xmlns="http://schemas.microsoft.com/VisualStudio/2005/CodeSnippet">
              <CodeSnippet Format="1.0.0">
                <Header><Title>Guard</Title><Shortcut>guard</Shortcut></Header>
                <Snippet>
                  <Declarations><Literal><ID>arg</ID><Default>value</Default></Literal></Declarations>
                  <Code Language="csharp"><![CDATA[ArgumentNullException.ThrowIfNull($arg$);$end$]]></Code>
                </Snippet>
              </CodeSnippet>
            </CodeSnippets>
            """, "user"));
        var guard = f.Shell.Workbench.Snippets.For("csharp").Single(s => s.Name == "Guard");
        Assert.Equal(["guard"], guard.Prefixes);
        Assert.True(File.Exists(Path.Combine(f.UserData, "config", "snippets", "csharp.json")));
    }

    [AvaloniaFact]
    public async Task Enter_between_braces_opens_a_line_between_them_and_csharp_moves_the_brace_as_its_editorconfig_says()
    {
        await using var f = ShellFixture.Create();
        var folder = await f.OpenLanguageFeaturesAsync();
        var editor = await OpenAsync(f, Path.Combine(folder, "src", "Lib", "Shapes.cs"));
        var text = editor.Model.Text;
        await ShellFixture.PumpUntil(() => f.Shell.Languages.RunningClient("csharp")?.Capabilities?.DocumentOnTypeFormattingProvider is not null, seconds: 60);
        var at = text.Text.IndexOf("public double Radius", StringComparison.Ordinal);
        text.Insert(at, "\n    ");
        editor.Editor.CaretOffset = at;
        editor.Editor.TextArea.Focus();

        // "{" closes itself, and Enter between the two puts each on a line of its own (the sample's .editorconfig is
        // the default: an opening brace on a new line) with the caret indented on the line between.
        f.Type("public static string Serialize(object value) ");
        f.Type("{");
        Assert.EndsWith("Serialize(object value) {}", text.GetText(text.GetLineByOffset(editor.Editor.CaretOffset)), StringComparison.Ordinal);
        f.Press(Key.Enter);
        const string Expected = "    public static string Serialize(object value)\n    {\n        \n    }\n";
        await ShellFixture.PumpUntil(() => text.Text.Contains(Expected, StringComparison.Ordinal), seconds: 30, describe: () => text.GetText(at, 80));
        Assert.Equal(text.Text.IndexOf(Expected, StringComparison.Ordinal) + Expected.IndexOf("\n        ", StringComparison.Ordinal) + "\n        ".Length, editor.Editor.CaretOffset);

        // Typing goes on the line between; Enter elsewhere is a plain new line.
        f.Type("return");
        Assert.Contains("    {\n        return\n    }\n", text.Text, StringComparison.Ordinal);
        f.Press(Key.Enter);
        Assert.Contains("    {\n        return\n        \n    }\n", text.Text, StringComparison.Ordinal);
    }
}
