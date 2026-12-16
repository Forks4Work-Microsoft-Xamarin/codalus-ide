using MongoDB.Bson;
using MongoDB.Driver;

namespace Codalus.Data.Host.Engines;

/// <summary>Runs a parsed shell statement on a connection, in its transaction's session when it has one.</summary>
internal static class MongoRunner
{
    /// <summary>
    /// A statement's outcome: <see cref="Documents"/> for one that returns documents (a query's, or a command's answer),
    /// else <see cref="Affected"/>, the documents a write matched or inserted (-1 for a query).
    /// </summary>
    public sealed record Result(IAsyncEnumerator<BsonDocument>? Documents, long Affected);

    private static Result Rows(IEnumerable<BsonDocument> documents) => new(documents.ToAsyncEnumerable().GetAsyncEnumerator(), -1);

    private static Result Written(long count) => new(null, count);

    public static async Task<Result> RunAsync(MongoConnection connection, MongoShell.Statement statement, CancellationToken cancellationToken)
    {
        var db = connection.Db;
        var session = connection.Session;
        var args = statement.Arguments;
        BsonDocument Doc(int index, bool required = false) =>
            index < args.Count ? args[index] as BsonDocument ?? throw new FormatException($"{statement.Method}'s argument {index + 1} must be a document ({{ … }}).")
            : required ? throw new FormatException($"{statement.Method} needs its argument {index + 1}.") : [];

        if (statement.Collection is null)
        {
            switch (statement.Method)
            {
                case "show dbs":
                    var databases = await (session is null ? connection.Client!.ListDatabasesAsync(cancellationToken) : connection.Client!.ListDatabasesAsync(session, cancellationToken)).ConfigureAwait(false);
                    return Rows(await databases.ToListAsync(cancellationToken).ConfigureAwait(false));
                case "show collections":
                case "getCollectionNames":
                    var names = await (await db.ListCollectionNamesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).ToListAsync(cancellationToken).ConfigureAwait(false);
                    return Rows(names.Order(StringComparer.Ordinal).Select(n => new BsonDocument("name", n)));
                case "runCommand":
                case "adminCommand":
                    var command = Doc(0, required: true);
                    var target = statement.Method == "adminCommand" ? connection.Client!.GetDatabase("admin") : db;
                    return Rows([await (session is null ? target.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken) : target.RunCommandAsync<BsonDocument>(session, command, cancellationToken: cancellationToken)).ConfigureAwait(false)]);
                case "createCollection":
                    var created = new BsonDocument("create", Name(args, statement.Method)).AddRange(Doc(1));
                    return Rows([await db.RunCommandAsync<BsonDocument>(created, cancellationToken: cancellationToken).ConfigureAwait(false)]);
                case "stats":
                    return Rows([await db.RunCommandAsync<BsonDocument>(new BsonDocument("dbStats", 1), cancellationToken: cancellationToken).ConfigureAwait(false)]);
                default:
                    throw new FormatException($"db.{statement.Method}() isn't supported here. The query editor runs show dbs, show collections, db.runCommand, db.adminCommand, db.createCollection, db.getCollectionNames, db.stats and the collections' methods.");
            }
        }

        var collection = db.GetCollection<BsonDocument>(statement.Collection);
        if (statement.Find("explain") is { } explain)
        {
            return Rows([await ExplainAsync(connection, statement, explain.Arguments.Count > 0 && explain.Arguments[0].IsString ? explain.Arguments[0].AsString : "queryPlanner", cancellationToken).ConfigureAwait(false)]);
        }

        switch (statement.Method)
        {
            case "find":
            case "findOne":
                var find = session is null ? collection.Find(Doc(0)) : collection.Find(session, Doc(0));
                if (args.Count > 1)
                {
                    find = find.Project<BsonDocument>(Doc(1));
                }

                foreach (var call in statement.Cursor)
                {
                    find = call.Name switch
                    {
                        "sort" => find.Sort(Argument(call) as BsonDocument ?? throw new FormatException("sort takes a document ({ field: 1 }).")),
                        "skip" => find.Skip(Number(call)),
                        "limit" => find.Limit(Number(call)),
                        "projection" or "project" => find.Project<BsonDocument>(Argument(call) as BsonDocument ?? throw new FormatException("projection takes a document.")),
                        "pretty" or "toArray" or "batchSize" => find,
                        "count" or "itcount" or "size" => throw new FormatException("Use db.<collection>.countDocuments({…}) to count."),
                        _ => throw new FormatException($"The cursor's {call.Name}() isn't supported here: use sort, skip, limit, projection or explain."),
                    };
                }

                if (statement.Method == "findOne")
                {
                    find = find.Limit(1);
                }

                return new Result((await find.ToCursorAsync(cancellationToken).ConfigureAwait(false)).ToAsyncEnumerable(cancellationToken).GetAsyncEnumerator(cancellationToken), -1);
            case "aggregate":
                var stages = (args.Count > 0 ? args[0] as BsonArray : null) ?? throw new FormatException("aggregate takes an array of stages ([{ $match: … }, …]).");
                var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s as BsonDocument ?? throw new FormatException("Each stage of the pipeline is a document.")));
                var options = args.Count > 1 ? new AggregateOptions { AllowDiskUse = Doc(1).GetValue("allowDiskUse", false).ToBoolean() } : null;
                var aggregate = await (session is null ? collection.AggregateAsync(pipeline, options, cancellationToken) : collection.AggregateAsync(session, pipeline, options, cancellationToken)).ConfigureAwait(false);
                return new Result(aggregate.ToAsyncEnumerable(cancellationToken).GetAsyncEnumerator(cancellationToken), -1);
            case "countDocuments":
                var count = await (session is null ? collection.CountDocumentsAsync(Doc(0), null, cancellationToken) : collection.CountDocumentsAsync(session, Doc(0), null, cancellationToken)).ConfigureAwait(false);
                return Rows([new BsonDocument("count", count)]);
            case "estimatedDocumentCount":
                return Rows([new BsonDocument("count", await collection.EstimatedDocumentCountAsync(null, cancellationToken).ConfigureAwait(false))]);
            case "distinct":
                var field = Name(args, statement.Method);
                var distinct = await (session is null ? collection.DistinctAsync<BsonValue>(field, Doc(1), null, cancellationToken) : collection.DistinctAsync<BsonValue>(session, field, Doc(1), null, cancellationToken)).ConfigureAwait(false);
                return Rows((await distinct.ToListAsync(cancellationToken).ConfigureAwait(false)).Select(v => new BsonDocument("value", v)));
            case "getIndexes":
                var indexes = await collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false);
                return Rows(await indexes.ToListAsync(cancellationToken).ConfigureAwait(false));
            case "insertOne":
                if (session is null)
                {
                    await collection.InsertOneAsync(Doc(0, required: true), null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await collection.InsertOneAsync(session, Doc(0, required: true), null, cancellationToken).ConfigureAwait(false);
                }

                return Written(1);
            case "insertMany":
                var many = ((args.Count > 0 ? args[0] as BsonArray : null) ?? throw new FormatException("insertMany takes an array of documents.")).Select(d => d as BsonDocument ?? throw new FormatException("insertMany takes documents.")).ToList();
                if (session is null)
                {
                    await collection.InsertManyAsync(many, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await collection.InsertManyAsync(session, many, null, cancellationToken).ConfigureAwait(false);
                }

                return Written(many.Count);
            case "updateOne":
            case "updateMany":
                var update = Update(args, statement.Method);
                var updateOptions = new UpdateOptions { IsUpsert = Doc(2).GetValue("upsert", false).ToBoolean() };
                var updated = statement.Method == "updateOne"
                    ? await (session is null ? collection.UpdateOneAsync(Doc(0, required: true), update, updateOptions, cancellationToken) : collection.UpdateOneAsync(session, Doc(0, required: true), update, updateOptions, cancellationToken)).ConfigureAwait(false)
                    : await (session is null ? collection.UpdateManyAsync(Doc(0, required: true), update, updateOptions, cancellationToken) : collection.UpdateManyAsync(session, Doc(0, required: true), update, updateOptions, cancellationToken)).ConfigureAwait(false);
                return Written(updated.MatchedCount + (updated.UpsertedId is null ? 0 : 1));
            case "replaceOne":
                var replaceOptions = new ReplaceOptions { IsUpsert = Doc(2).GetValue("upsert", false).ToBoolean() };
                var replaced = await (session is null ? collection.ReplaceOneAsync(Doc(0, required: true), Doc(1, required: true), replaceOptions, cancellationToken) : collection.ReplaceOneAsync(session, Doc(0, required: true), Doc(1, required: true), replaceOptions, cancellationToken)).ConfigureAwait(false);
                return Written(replaced.MatchedCount + (replaced.UpsertedId is null ? 0 : 1));
            case "deleteOne":
            case "deleteMany":
                var deleted = statement.Method == "deleteOne"
                    ? await (session is null ? collection.DeleteOneAsync(Doc(0, required: true), cancellationToken) : collection.DeleteOneAsync(session, Doc(0, required: true), null, cancellationToken)).ConfigureAwait(false)
                    : await (session is null ? collection.DeleteManyAsync(Doc(0, required: true), cancellationToken) : collection.DeleteManyAsync(session, Doc(0, required: true), null, cancellationToken)).ConfigureAwait(false);
                return Written(deleted.DeletedCount);
            case "createIndex":
                var keys = Doc(0, required: true);
                var index = new BsonDocument("key", keys).Add("name", Doc(1).GetValue("name", string.Join("_", keys.Select(k => k.Name + "_" + k.Value.ToString())))).AddRange(Doc(1).Where(e => e.Name != "name"));
                return Rows([await db.RunCommandAsync<BsonDocument>(new BsonDocument("createIndexes", statement.Collection).Add("indexes", new BsonArray { index }), cancellationToken: cancellationToken).ConfigureAwait(false)]);
            case "dropIndex":
                return Rows([await db.RunCommandAsync<BsonDocument>(new BsonDocument("dropIndexes", statement.Collection).Add("index", args.Count > 0 ? args[0] : throw new FormatException("dropIndex takes the index's name.")), cancellationToken: cancellationToken).ConfigureAwait(false)]);
            case "drop":
                await db.DropCollectionAsync(statement.Collection, cancellationToken).ConfigureAwait(false);
                return Written(0);
            default:
                throw new FormatException($"db.{statement.Collection}.{statement.Method}() isn't supported here. The query editor runs find, findOne, aggregate, countDocuments, estimatedDocumentCount, distinct, getIndexes, insertOne, insertMany, updateOne, updateMany, replaceOne, deleteOne, deleteMany, createIndex, dropIndex and drop.");
        }
    }

    /// <summary>
    /// The server's plan of a <c>find</c> or <c>aggregate</c>: <c>queryPlanner</c> (nothing runs) or <c>executionStats</c>
    /// (the query runs, its documents aren't returned).
    /// </summary>
    public static async Task<BsonDocument> ExplainAsync(MongoConnection connection, MongoShell.Statement statement, string verbosity, CancellationToken cancellationToken)
    {
        var collection = statement.Collection ?? throw new FormatException("Only a collection's find or aggregate has a plan.");
        var args = statement.Arguments;
        BsonDocument command;
        switch (statement.Method)
        {
            case "find":
            case "findOne":
                command = new BsonDocument("find", collection).Add("filter", args.Count > 0 ? args[0] : new BsonDocument());
                if (args.Count > 1)
                {
                    command.Add("projection", args[1]);
                }

                foreach (var call in statement.Cursor.Where(c => c.Name is "sort" or "skip" or "limit" or "projection"))
                {
                    command[call.Name] = Argument(call);
                }

                if (statement.Method == "findOne")
                {
                    command["limit"] = 1;
                }

                break;
            case "aggregate":
                command = new BsonDocument("aggregate", collection).Add("pipeline", args.Count > 0 ? args[0] : new BsonArray()).Add("cursor", new BsonDocument());
                break;
            case "countDocuments":
                command = new BsonDocument("count", collection).Add("query", args.Count > 0 ? args[0] : new BsonDocument());
                break;
            default:
                throw new FormatException("Only find, findOne, aggregate and countDocuments have a plan.");
        }

        return await connection.Db.RunCommandAsync<BsonDocument>(new BsonDocument("explain", command).Add("verbosity", verbosity), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static UpdateDefinition<BsonDocument> Update(BsonArray args, string method) => (args.Count > 1 ? args[1] : null) switch
    {
        BsonDocument document => document,
        BsonArray stages => Builders<BsonDocument>.Update.Pipeline(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument))),
        _ => throw new FormatException($"{method} takes a filter and an update ({{ $set: {{ … }} }}, or a pipeline)."),
    };

    private static string Name(BsonArray args, string method) =>
        args.Count > 0 && args[0].IsString ? args[0].AsString : throw new FormatException($"{method} takes a name.");

    private static BsonValue Argument(MongoShell.Call call) =>
        call.Arguments.Count > 0 ? call.Arguments[0] : throw new FormatException($"{call.Name} takes an argument.");

    private static int Number(MongoShell.Call call) =>
        Argument(call) is { IsNumeric: true } number ? number.ToInt32() : throw new FormatException($"{call.Name} takes a number.");

    private static async IAsyncEnumerable<BsonDocument> ToAsyncEnumerable(this IAsyncCursor<BsonDocument> cursor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using (cursor)
        {
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var document in cursor.Current)
                {
                    yield return document;
                }
            }
        }
    }
}
