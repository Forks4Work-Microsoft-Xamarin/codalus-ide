using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Codalus.Data.Protocol;
using Codalus.Shell.ViewModels;
using Codalus.Shell.Views;
using Codalus.Tests;
using Codalus.Workbench.Data;

namespace Codalus.Shell.Tests;

/// <summary>
/// M70b in the shell (D62): MongoDB's collections as a grid with the selected document whole in a JSON pane, and Redis's
/// databases as Keys pages (a pattern, the keys, the selected key's value by its type, commits shown first). Against
/// servers in throwaway containers, skipped where no container runtime can run them (failing in Linux CI).
/// </summary>
public sealed class DocumentDataShellTests
{
    private const string Password = "Codalus-Test-1";

    private static async Task<DbNodeViewModel> ChildAsync(DbNodeViewModel node, Func<DbNodeViewModel, bool> match)
    {
        node.IsExpanded = true;
        await ShellFixture.PumpUntil(() => node.Children.Any(match), seconds: 60);
        return node.Children.First(match);
    }

    private static void Answer(ShellFixture f, string button) => f.Shell.Dialogs.Buttons.Single(b => b.Label == button).Command.Execute(null);

    [AvaloniaFact]
    public async Task A_redis_databases_keys_open_in_a_keys_page_and_commits_show_their_commands()
    {
        await using var f = ShellFixture.Create();
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/redis:7.4-alpine", 6379, [], ["redis-server", "--requirepass", Password]);
        var connectionString = $"Host=127.0.0.1;Port={server.Port};User=default;Password={Password}";
        await server.WaitAsync(f.Shell.Data, DataEngines.Redis, connectionString);
        await f.Shell.Data.SaveAsync(new DataConnection("redis", "cache", DataEngines.Redis, connectionString), null, TestContext.Current.CancellationToken);
        var created = await f.Shell.Data.ExecuteAsync(new ExecuteParams("redis", """
            HSET user:1 name Ada lang en
            RPUSH queue a b c
            ZADD scores 1 ann 2 bob
            SET profile "{\"name\":\"Ada\",\"langs\":[\"en\"]}"
            XADD events * kind login
            """), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");

        // The explorer: db0…db15, each with its key count; db0 opens as a Keys page.
        f.Shell.ShowDatabaseExplorer();
        await ShellFixture.PumpUntil(() => f.Shell.DbExplorer.Roots.Any(r => r.ConnectionId == "redis"));
        var connection = f.Shell.DbExplorer.Roots.First(r => r.ConnectionId == "redis");
        var db0 = await ChildAsync(connection, n => n.Label == "db0");
        Assert.Equal(DbNodeKinds.Keys, db0.Kind);
        Assert.Contains("5 keys", db0.Description, StringComparison.Ordinal);
        Assert.Equal(16, connection.Children.Count);
        f.Shell.DbExplorer.Selected = db0;
        Assert.Equal("keys", f.Shell.Workbench.Context.GetValue("dataNodeKind"));
        f.Shell.ActivateDataNode(db0);
        await ShellFixture.PumpUntil(() => f.Shell.Layout.ActiveDocument is RedisKeysDocument);
        var document = (RedisKeysDocument)f.Shell.Layout.ActiveDocument!;
        Assert.Equal("db0 (Keys)", document.Title);
        var keys = document.ViewModel;
        await ShellFixture.PumpUntil(() => keys.Keys.Count == 5, seconds: 60);
        await ShellFixture.PumpUntil(() => f.Window.GetVisualDescendants().OfType<RedisKeysView>().Any());
        var view = f.Window.GetVisualDescendants().OfType<RedisKeysView>().Single();

        // The pattern narrows the keys.
        keys.Pattern = "user:*";
        await keys.FindAsync();
        Assert.Equal("user:1", Assert.Single(keys.Keys).Key);
        keys.Pattern = "*";
        await keys.FindAsync();

        // A hash: its fields in a grid; a field changed and one added, then the commands shown and sent.
        Assert.True(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "user:1")));
        Assert.Equal(KeyTypes.Hash, keys.Type);
        await ShellFixture.PumpUntil(() => view.Entries.Model == keys.Entries);
        Assert.Equal(["lang", "name"], keys.Entries!.Rows.Select(r => r.Values[0]));
        keys.Entries.Rows[1].Set(1, "Ada Lovelace");
        keys.AddEntry();
        keys.Entries.Rows[^1].Set(0, "born");
        keys.Entries.Rows[^1].Set(1, "1815");
        keys.Ttl = "600";
        Assert.True(keys.HasPendingChanges);
        Assert.True(document.IsModified);
        NavigationDepthTests.Screenshot(f, "data-redis-keys");

        // Another key while edits are pending: refused, the edits kept.
        Assert.False(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "queue")));
        Assert.Contains("Commit or revert", keys.Message, StringComparison.Ordinal);

        var commit = keys.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Assert.Contains("MULTI/EXEC", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Assert.Contains("HSET user:1 name \"Ada Lovelace\"", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Assert.Contains("HSET user:1 born 1815", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Assert.Contains("EXPIRE user:1 600", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Answer(f, "Save");
        Assert.True(await commit);
        Assert.False(keys.HasPendingChanges);
        Assert.Equal(["born", "lang", "name"], keys.Entries!.Rows.Select(r => r.Values[0]));
        Assert.Equal("Ada Lovelace", keys.Entries.Rows[2].Values[1]);
        Assert.InRange(long.Parse(keys.Ttl, System.Globalization.CultureInfo.InvariantCulture), 590, 600);

        // A list: an element changed and one removed, by index (the index column isn't edited).
        Assert.True(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "queue")));
        Assert.False(keys.Entries!.IsEditable(0));
        keys.Entries.Rows[0].Set(1, "first");
        keys.SelectedEntry = keys.Entries.Rows[1];
        keys.DeleteEntry();
        Assert.Equal([KeyEditKinds.SetIndex, KeyEditKinds.RemoveIndex], keys.Edits().Select(e => e.Kind));
        commit = keys.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Answer(f, "Save");
        Assert.True(await commit);
        Assert.Equal(["first", "c"], keys.Entries!.Rows.Select(r => r.Values[1]));

        // A sorted set: a score that isn't a number is refused before anything is sent.
        Assert.True(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "scores")));
        keys.Entries!.Rows[0].Set(1, "lots");
        Assert.False(await keys.CommitAsync());
        Assert.Contains("isn't one", keys.Message, StringComparison.Ordinal);
        keys.Revert();
        Assert.False(keys.HasPendingChanges);

        // A string that's JSON shows indented, and is written back compact.
        Assert.True(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "profile")));
        Assert.True(keys.IsString);
        Assert.Contains("\n", keys.Text, StringComparison.Ordinal);
        Assert.False(keys.HasPendingChanges);
        keys.Text = keys.Text.Replace("Ada", "Grace", StringComparison.Ordinal);
        Assert.Equal("{\"name\":\"Grace\",\"langs\":[\"en\"]}", Assert.Single(keys.Edits()).Value);

        // Cancelled: nothing sent, the edit kept.
        commit = keys.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Answer(f, "Cancel");
        Assert.False(await commit);
        Assert.True(keys.HasPendingChanges);
        keys.Revert();

        // A stream shows read-only.
        Assert.True(await keys.SelectAsync(keys.Keys.Single(k => k.Key == "events")));
        Assert.True(keys.IsValueReadOnly);
        Assert.Contains("read-only", keys.ValueStatus, StringComparison.Ordinal);

        // A new key, then a rename, then the key deleted.
        keys.NewKey();
        Assert.True(keys.IsNew);
        keys.NewType = KeyTypes.Set;
        keys.KeyName = "colors";
        keys.AddEntry();
        keys.Entries!.Rows[0].Set(0, "red");
        keys.AddEntry();
        keys.Entries.Rows[1].Set(0, "blue");
        Assert.Equal([KeyEditKinds.Create, KeyEditKinds.AddMember], keys.Edits().Select(e => e.Kind));
        commit = keys.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Answer(f, "Save");
        Assert.True(await commit);
        Assert.Equal("colors", keys.SelectedKey?.Key);
        Assert.Equal(["blue", "red"], keys.Entries!.Rows.Select(r => r.Values[0]));

        keys.KeyName = "palette";
        Assert.Equal(KeyEditKinds.Rename, Assert.Single(keys.Edits()).Kind);
        commit = keys.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Assert.Contains("RENAMENX colors palette", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Answer(f, "Save");
        Assert.True(await commit);
        Assert.Contains(keys.Keys, k => k.Key == "palette");
        Assert.DoesNotContain(keys.Keys, k => k.Key == "colors");

        var deleting = keys.DeleteKeyAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen, describe: () => $"value {keys.HasValue}, new {keys.IsNew}, type {keys.Type}, message {keys.Message}, deleting {deleting.Status}");
        Assert.Contains("DEL palette", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Answer(f, "Save");
        Assert.True(await deleting);
        Assert.DoesNotContain(keys.Keys, k => k.Key == "palette");
        Assert.False(keys.HasValue);
    }

    [AvaloniaFact]
    public async Task A_mongodb_collections_documents_show_whole_beside_the_grid_and_edit_there()
    {
        await using var f = ShellFixture.Create();
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/mongo:8.0", 27017, []);
        var connectionString = $"mongodb://127.0.0.1:{server.Port}/shop";
        await server.WaitAsync(f.Shell.Data, DataEngines.MongoDb, connectionString);
        await f.Shell.Data.SaveAsync(new DataConnection("mongo", "shop", DataEngines.MongoDb, connectionString), null, TestContext.Current.CancellationToken);
        var created = await f.Shell.Data.ExecuteAsync(new ExecuteParams("mongo", """
            db.products.insertMany([{ _id: 1, name: "Chai", price: 18, tags: ["tea"] }, { _id: 2, name: "Chang", price: 19, tags: [] }])
            """), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");

        f.Shell.ShowDatabaseExplorer();
        await ShellFixture.PumpUntil(() => f.Shell.DbExplorer.Roots.Any(r => r.ConnectionId == "mongo"));
        var connection = f.Shell.DbExplorer.Roots.First(r => r.ConnectionId == "mongo");
        var shop = await ChildAsync(connection, n => n.Label == "shop");
        var folder = await ChildAsync(shop, n => n.Kind == DbNodeKinds.Folder);
        var products = await ChildAsync(folder, n => n.Label == "products");

        var document = await f.Shell.ViewTableDataAsync(products);
        Assert.NotNull(document);
        var table = document.ViewModel;
        await ShellFixture.PumpUntil(() => table.Grid is { Rows.Count: 2 }, seconds: 60);
        Assert.True(table.IsDocuments);
        await ShellFixture.PumpUntil(() => f.Window.GetVisualDescendants().OfType<TableDataView>().Any(v => v.Grid.Model == table.Grid));
        var view = f.Window.GetVisualDescendants().OfType<TableDataView>().Single(v => v.Grid.Model == table.Grid);
        Assert.True(view.DocumentPane.IsVisible);
        Assert.False(table.HasSelectedDocument);

        // The selected document, whole, in the pane; edited there, it replaces the stored one.
        table.SelectedRow = table.Grid!.Rows[0];
        Assert.Contains("\"Chai\"", table.SelectedDocument, StringComparison.Ordinal);
        await ShellFixture.PumpUntil(() => view.DocumentPane.Text?.Contains("Chai", StringComparison.Ordinal) == true);
        NavigationDepthTests.Screenshot(f, "data-mongodb-documents");
        view.DocumentPane.Text = """{ "_id": 1, "name": "Chai", "price": 20, "tags": ["tea", "spiced"], "origin": { "country": "IN" } }""";
        await ShellFixture.PumpUntil(() => table.HasPendingChanges);
        var change = Assert.Single(table.Changes());
        Assert.Equal(RowChangeKinds.Update, change.Kind);
        Assert.Contains("spiced", change.Document, StringComparison.Ordinal);

        // A cell edited too: which one is meant isn't guessed.
        var price = Array.FindIndex(table.Grid.Columns, c => c.Name == "price");
        table.Grid.Rows[0].Set(price, "21");
        Assert.False(await table.CommitAsync());
        Assert.Contains("both in its cells and in the JSON pane", table.Message, StringComparison.Ordinal);
        table.Grid.Rows[0].Set(price, table.Grid.Rows[0].Original[price]);

        // No transactions on a standalone server: the commands are shown first.
        var commit = table.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Assert.Contains("replaceOne", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Answer(f, "Save");
        Assert.True(await commit);
        await ShellFixture.PumpUntil(() => table.Grid is { Rows.Count: 2 } && table.Grid.Columns.Any(c => c.Name == "origin"), seconds: 60);
        table.SelectedRow = table.Grid!.Rows.Single(r => r.Values[0] == "1");
        Assert.Contains("spiced", table.SelectedDocument, StringComparison.Ordinal);

        // A new document typed in the pane.
        table.AddRow();
        table.SelectedRow = table.Grid.Rows[^1];
        Assert.Equal("{}", table.SelectedDocument);
        table.SelectedDocument = """{ "_id": 3, "name": "Aniseed Syrup", "price": 10 }""";
        Assert.Equal(RowChangeKinds.Insert, Assert.Single(table.Changes()).Kind);
        commit = table.CommitAsync();
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        Assert.Contains("insertOne", f.Shell.Dialogs.Message, StringComparison.Ordinal);
        Answer(f, "Save");
        Assert.True(await commit);
        await ShellFixture.PumpUntil(() => table.Grid is { Rows.Count: 3 }, seconds: 60);

        // The filter is a query document; a new query is a find.
        Assert.Contains("query document", view.FilterPlaceholder, StringComparison.Ordinal);
        table.Filter = "{ price: { $gt: 19 } }";
        await table.GoAsync(0);
        Assert.Single(table.Grid!.Rows);
        var editor = await f.Shell.OpenQueryAsync(products);
        Assert.NotNull(editor);
        Assert.Equal("db.getCollection(\"products\").find({}).limit(100)\n", editor.Model.Text.Text);
    }

    [Fact]
    public void Mongodb_and_redis_show_their_own_fields()
    {
        var form = new ConnectionFormViewModel(null, _ => Task.FromResult(string.Empty), _ => Task.CompletedTask) { Engine = DataEngines.MongoDb };
        form.Host = "mongo.internal";
        form.Port = "27017";
        form.Database = "shop";
        Assert.Null(form.Validate()); // no user needed
        Assert.Equal("mongodb://mongo.internal:27017/shop", form.BuildConnectionString());
        form.User = "app user";
        form.Options = "authSource=admin";
        Assert.Equal("mongodb://app%20user@mongo.internal:27017/shop?authSource=admin", form.BuildConnectionString());

        form.Engine = DataEngines.Redis;
        Assert.Equal("Database (0–15)", form.DatabaseLabel);
        form.User = string.Empty;
        form.Port = "6380";
        form.Database = "2";
        form.Options = "Ssl=true";
        Assert.Null(form.Validate());
        Assert.Equal("Host=mongo.internal;Port=6380;Database=2;Ssl=true", form.BuildConnectionString());
        Assert.True(form.SupportsTunnel);
    }
}
