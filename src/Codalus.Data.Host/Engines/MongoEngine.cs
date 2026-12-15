using System.Data.Common;
using System.Globalization;
using Codalus.Data.Protocol;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// MongoDB through its own driver (ADR 0131), on <see cref="MongoConnection"/>: a command's text is a shell statement
/// (<see cref="MongoShell"/>). Collections are the explorer's tables, with the fields of a sample of their documents as
/// columns and their indexes; a page is <c>find(filter).sort(…).skip(…).limit(…)</c> with the filter the user typed
/// as the shell's JSON, and its columns are its documents' fields. Edits are shell statements found by <c>_id</c>
/// (<c>updateOne</c> with <c>$set</c>, <c>replaceOne</c> for a document edited as JSON, <c>insertOne</c>,
/// <c>deleteOne</c>), in a transaction on a replica set or a sharded cluster and one by one on a single server (D62).
/// </summary>
internal sealed class MongoEngine : DbEngine
{
    /// <summary>Documents read for a collection's fields in the explorer.</summary>
    private const int Sample = 50;

    public override string Id => DataEngines.MongoDb;

    public override DbConnection Create(string connectionString, string? database) => new MongoConnection(connectionString, database);

    public override string Quote(string identifier) => identifier;

    public override bool Transactional => false;

    public override bool IsTransactional(DbConnection connection) => connection is MongoConnection { SupportsTransactions: true };

    public override bool ColumnsFromPage => true;

    public override Task ReleaseAsync(string connectionString) => MongoConnection.Release(connectionString);

    public override IReadOnlyList<string> Batches(string text) => MongoShell.Split(text);

    private static string Collection(DbTableRef table) => "db.getCollection(" + MongoShell.Write(table.Name) + ")";

    /// <summary>The user's filter is the shell's JSON (<c>{ status: "open" }</c>); empty is every document.</summary>
    private static string Filter(string? filter) => filter is { Length: > 0 } ? MongoShell.Write(MongoShell.Document(filter)) : "{}";

    public override string Page(DbTableRef table, string? filter, IReadOnlyList<string> order, bool descending, int offset, int count)
    {
        var sort = new BsonDocument(order.Select(o => new BsonElement(o, descending ? -1 : 1)));
        return Collection(table) + ".find(" + Filter(filter) + ")"
            + (sort.ElementCount > 0 ? ".sort(" + MongoShell.Write(sort) + ")" : string.Empty)
            + ".skip(" + offset.ToString(CultureInfo.InvariantCulture) + ").limit(" + count.ToString(CultureInfo.InvariantCulture) + ")";
    }

    public override string SelectAll(DbTableRef table) => Collection(table) + ".find({})";

    /// <summary>An object of a JSON file as a document: MongoDB's Extended JSON (<c>{"$oid": "…"}</c>) keeps its types.</summary>
    public override string? InsertDocument(DbTableRef table, string json) => Collection(table) + ".insertOne(" + MongoShell.Write(MongoShell.Document(json)) + ")";

    public override string Count(DbTableRef table, string? filter) => Collection(table) + ".countDocuments(" + Filter(filter) + ")";

    public override async Task<bool> IsViewAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        (await InfoAsync((MongoConnection)connection, table.Name, cancellationToken).ConfigureAwait(false))?.GetValue("type", "collection") == "view";

    private static async Task<BsonDocument?> InfoAsync(MongoConnection connection, string name, CancellationToken cancellationToken)
    {
        var options = new ListCollectionsOptions { Filter = new BsonDocument("name", name) };
        return await (await connection.Db.ListCollectionsAsync(options, cancellationToken).ConfigureAwait(false)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page's own columns are its documents' fields; the key is <c>_id</c>.</summary>
    public override Task<(ResultColumn[] Columns, string[] Keys, Dictionary<string, Type> Types)> ShapeAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        Task.FromResult<(ResultColumn[], string[], Dictionary<string, Type>)>(([new ResultColumn("_id", "objectId", false)], ["_id"], new Dictionary<string, Type>(StringComparer.Ordinal)));

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var mongo = (MongoConnection)connection;
        try
        {
            var names = await (await mongo.Client!.ListDatabaseNamesAsync(cancellationToken).ConfigureAwait(false)).ToListAsync(cancellationToken).ConfigureAwait(false);
            return new DatabasesResult([.. names.Where(n => n is not ("admin" or "config" or "local")).Order(StringComparer.Ordinal)], mongo.Database);
        }
        catch (MongoCommandException ex) when (ex.Code == 13)
        {
            // A user allowed only into its own database can't list the others.
            return new DatabasesResult([mongo.Database], mongo.Database);
        }
    }

    /// <summary>
    /// The collections and views, each with the fields of its first documents (their types, <c>mixed</c> when they
    /// differ), <c>_id</c> as its primary key and its indexes.
    /// </summary>
    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var mongo = (MongoConnection)connection;
        var db = mongo.Db;
        var infos = await (await db.ListCollectionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var objects = new List<DbObjectInfo>();
        foreach (var info in infos.Where(i => !i["name"].AsString.StartsWith("system.", StringComparison.Ordinal)).OrderBy(i => i["name"].AsString, StringComparer.Ordinal))
        {
            var name = info["name"].AsString;
            var view = info.GetValue("type", "collection") == "view";
            var collection = db.GetCollection<BsonDocument>(name);
            var sample = await collection.Find(FilterDefinition<BsonDocument>.Empty).Limit(Sample).ToListAsync(cancellationToken).ConfigureAwait(false);
            var fields = new List<string>();
            if (sample.Any(d => d.Contains("_id")))
            {
                fields.Add("_id");
            }

            fields.AddRange(sample.SelectMany(d => d.Names).Distinct(StringComparer.Ordinal).Where(f => f != "_id"));
            var columns = fields.Select(f => new DbColumnInfo(f,
                MongoReader.TypeName([.. sample.Select(d => d.GetValue(f, BsonNull.Value)).Where(v => !v.IsBsonNull).Select(v => v.BsonType).Distinct()]),
                f != "_id", f == "_id", false, null)).ToArray();
            var indexes = new List<DbIndexInfo>();
            if (!view)
            {
                foreach (var index in await (await collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false)).ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    var indexName = index.GetValue("name", string.Empty).ToString() ?? string.Empty;
                    if (indexName != "_id_")
                    {
                        indexes.Add(new DbIndexInfo(indexName, [.. index["key"].AsBsonDocument.Names], index.GetValue("unique", false).ToBoolean()));
                    }
                }
            }

            objects.Add(new DbObjectInfo(null, name, view ? DbObjectKinds.View : DbObjectKinds.Table, columns,
                view ? [] : [new DbKeyInfo("_id_", "primary", ["_id"])], [.. indexes]));
        }

        return new SchemaResult(mongo.Database, null, [.. objects]);
    }

    /// <summary>
    /// A commit's shell statements, each finding its document by <c>_id</c>. A grid cell's text keeps the field's type in
    /// the stored document (a string stays a string, <c>5</c> in a number field is a number); a new field, or a new
    /// document's field, is read as the shell's JSON when it is JSON and as text otherwise.
    /// </summary>
    public override async Task<List<DataServer.Statement>?> CommitStatementsAsync(DbConnection connection, CommitParams parameters, CancellationToken cancellationToken)
    {
        var mongo = (MongoConnection)connection;
        var collection = mongo.Db.GetCollection<BsonDocument>(parameters.Table.Name);
        var target = Collection(parameters.Table);
        var statements = new List<DataServer.Statement>();
        foreach (var change in parameters.Changes)
        {
            string text;
            switch (change.Kind)
            {
                case RowChangeKinds.Insert:
                    var inserted = change.Document is { Length: > 0 } json ? MongoShell.Document(json) : new BsonDocument((change.Values ?? []).Select(v => new BsonElement(v.Key, Loose(v.Value))));
                    text = target + ".insertOne(" + MongoShell.Write(inserted) + ")";
                    break;
                case RowChangeKinds.Update when change.Document is { Length: > 0 } edited:
                    var replacement = MongoShell.Document(edited);
                    var id = DocumentId(change);
                    if (replacement.TryGetValue("_id", out var replacementId) && replacementId != id)
                    {
                        throw new FormatException("A document's _id can't change: copy it as a new document instead.");
                    }

                    text = target + ".replaceOne(" + MongoShell.Write(new BsonDocument("_id", id)) + ", " + MongoShell.Write(replacement) + ")";
                    break;
                case RowChangeKinds.Update when change.Values is { Count: > 0 } values:
                    var key = DocumentId(change);
                    var filter = new BsonDocument("_id", key);
                    var stored = await (mongo.Session is { } session ? collection.Find(session, filter) : collection.Find(filter)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? [];
                    var set = new BsonDocument(values.Where(v => v.Key != "_id").Select(v => new BsonElement(v.Key, Typed(v.Value, stored.GetValue(v.Key, BsonNull.Value)))));
                    text = target + ".updateOne(" + MongoShell.Write(new BsonDocument("_id", key)) + ", " + MongoShell.Write(new BsonDocument("$set", set)) + ")";
                    break;
                case RowChangeKinds.Update:
                    continue;
                case RowChangeKinds.Delete:
                    text = target + ".deleteOne(" + MongoShell.Write(new BsonDocument("_id", DocumentId(change))) + ")";
                    break;
                default:
                    throw new ArgumentException($"Unknown change '{change.Kind}'.");
            }

            statements.Add(new DataServer.Statement(change.Kind, text, [], []));
        }

        return statements;
    }

    /// <summary>An imported row as a document: each value the shell's JSON when it is JSON, else text.</summary>
    public override string? InsertText(DbTableRef table, IReadOnlyList<KeyValuePair<string, string?>> values) =>
        Collection(table) + ".insertOne(" + MongoShell.Write(new BsonDocument(values.Select(v => new BsonElement(v.Key, Loose(v.Value))))) + ")";

    /// <summary>The <c>_id</c> as the grid shows it: the shell's JSON (<c>ObjectId("…")</c>, <c>"a1"</c>, <c>7</c>).</summary>
    private static BsonValue DocumentId(RowChange change) =>
        change.Key?.GetValueOrDefault("_id") is { } id ? MongoShell.Value(id) : throw new NotSupportedException("A document needs its _id to be changed.");

    private static BsonValue Typed(string? text, BsonValue stored) => text is null ? BsonNull.Value
        : stored.BsonType switch
        {
            BsonType.String => new BsonString(text),
            BsonType.Null => Loose(text),
            BsonType.Int32 or BsonType.Int64 or BsonType.Double or BsonType.Decimal128 => Number(text, stored.BsonType),
            BsonType.Boolean when bool.TryParse(text, out var b) => new BsonBoolean(b),
            BsonType.Boolean => throw new FormatException($"'{text}' isn't true or false: edit the document as JSON to change the field's type."),
            _ => MongoShell.Value(text),
        };

    /// <summary>
    /// A number field stays a number: a whole number keeps an int's or a long's type while it fits (an int grows into a
    /// long), a fraction makes it a double; a decimal stays a decimal.
    /// </summary>
    private static BsonValue Number(string text, BsonType stored)
    {
        if (stored == BsonType.Decimal128 && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact))
        {
            return new BsonDecimal128(exact);
        }

        if (stored != BsonType.Double && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return stored == BsonType.Int32 && whole is >= int.MinValue and <= int.MaxValue ? new BsonInt32((int)whole) : new BsonInt64(whole);
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? new BsonDouble(d)
            : throw new FormatException($"'{text}' isn't a number: edit the document as JSON to change the field's type.");
    }

    /// <summary>A new value: the shell's JSON when it is JSON (<c>42</c>, <c>true</c>, <c>{ … }</c>), else the text.</summary>
    private static BsonValue Loose(string? text)
    {
        if (text is null)
        {
            return BsonNull.Value;
        }

        try
        {
            return MongoShell.Value(text);
        }
        catch (FormatException)
        {
            return new BsonString(text);
        }
    }

    /// <summary>
    /// The server's plan of a <c>find</c>, <c>aggregate</c> or <c>countDocuments</c>: its winning plan's stages, and with
    /// <c>executionStats</c> (the query runs, its documents aren't returned) the documents each stage returned.
    /// </summary>
    public override async Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken)
    {
        var statements = MongoShell.Split(text);
        if (statements.Count != 1)
        {
            throw new NotSupportedException("A plan is of one statement: put the caret on the find or aggregate to explain.");
        }

        var statement = MongoShell.Parse(statements[0]);
        try
        {
            var explained = await MongoRunner.ExplainAsync((MongoConnection)connection, statement, actual ? "executionStats" : "queryPlanner", cancellationToken).ConfigureAwait(false);
            return (new PlanInfo("json", MongoShell.Pretty(explained), Plans.Mongo(explained), actual), null);
        }
        catch (MongoException ex)
        {
            throw new MongoDbException(ex);
        }
    }
}
