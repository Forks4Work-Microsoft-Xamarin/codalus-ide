using Codalus.Data.Host.Engines;
using MongoDB.Bson;

namespace Codalus.Workbench.Tests;

/// <summary>
/// The MongoDB shell statements the query editor runs (ADR 0131): read by a parser of our own, never by JavaScript,
/// and the plans <c>explain</c> sends.
/// </summary>
public sealed class MongoShellTests
{
    [Fact]
    public void A_find_with_its_cursor_methods()
    {
        var statement = MongoShell.Parse("""db.orders.find({ status: 'open', total: { $gt: NumberLong(10) } }, { _id: 0 }).sort({ total: -1 }).skip(5).limit(10);""");

        Assert.Equal("orders", statement.Collection);
        Assert.Equal("find", statement.Method);
        Assert.Equal(2, statement.Arguments.Count);
        var filter = statement.Arguments[0].AsBsonDocument;
        Assert.Equal("open", filter["status"].AsString);
        Assert.Equal(10L, filter["total"]["$gt"].AsInt64);
        Assert.Equal(["sort", "skip", "limit"], statement.Cursor.Select(c => c.Name));
        Assert.Equal(10, statement.Find("limit")!.Arguments[0].AsInt32);
    }

    [Fact]
    public void Shell_values_read_as_their_bson_types()
    {
        var document = MongoShell.Document("""{ _id: ObjectId("65a1f0c2e4b0a1b2c3d4e5f6"), at: ISODate("2026-01-02T03:04:05Z"), price: NumberDecimal("9.99"), name: /^tea/i, 'quoted key': 1 }""");

        Assert.Equal(new ObjectId("65a1f0c2e4b0a1b2c3d4e5f6"), document["_id"].AsObjectId);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), document["at"].ToUniversalTime());
        Assert.Equal(9.99m, document["price"].AsDecimal);
        Assert.Equal("^tea", document["name"].AsBsonRegularExpression.Pattern);
        Assert.Equal("i", document["name"].AsBsonRegularExpression.Options);
        Assert.Equal(1, document["quoted key"].AsInt32);

        // And written back the same way, for the statements shown before an edit runs.
        Assert.Contains("ObjectId(\"65a1f0c2e4b0a1b2c3d4e5f6\")", MongoShell.Write(document), StringComparison.Ordinal);
        Assert.Empty(MongoShell.Document("  "));
    }

    [Fact]
    public void Collections_by_name_dotted_or_through_getCollection()
    {
        Assert.Equal("system.profile", MongoShell.Parse("db.system.profile.find()").Collection);

        var odd = MongoShell.Parse("""db.getCollection("order-lines").aggregate([{ $match: { qty: { $gte: 2 } } }, { $count: "n" }])""");
        Assert.Equal("order-lines", odd.Collection);
        Assert.Equal("aggregate", odd.Method);
        Assert.Equal(2, odd.Arguments[0].AsBsonArray.Count);
    }

    [Fact]
    public void Database_methods_and_show()
    {
        var command = MongoShell.Parse("db.runCommand({ ping: 1 })");
        Assert.Null(command.Collection);
        Assert.Equal("runCommand", command.Method);

        Assert.Equal("show dbs", MongoShell.Parse("show databases").Method);
        Assert.Equal("show collections", MongoShell.Parse("show tables;").Method);
        Assert.Empty(MongoShell.Parse("db.getCollectionNames()").Arguments);
    }

    [Theory]
    [InlineData("var x = 1")]
    [InlineData("db.orders.find({ $where: 'x' }) + 1")]
    [InlineData("db.getSiblingDB('admin').stats()")]
    [InlineData("db.orders.find({ a: 1 )")]
    [InlineData("db.orders.find({ a: function() { return 1 } })")]
    [InlineData("show users")]
    public void Anything_else_is_refused_with_a_reason(string text)
    {
        var error = Assert.Throws<FormatException>(() => MongoShell.Parse(text));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void Statements_split_on_semicolons_and_lines_but_not_inside_values()
    {
        var text = """
            // the open orders
            db.orders.find({ note: "a; b", path: /x;y\/z/ })
              .sort({ total: -1 })
              .limit(5)
            db.orders.countDocuments({
              status: 'open'
            }); /* two; more */ db.orders.distinct("status")
            show collections
            """;

        var statements = MongoShell.Split(text);

        Assert.Equal(4, statements.Count);
        Assert.StartsWith("db.orders.find", statements[0], StringComparison.Ordinal);
        Assert.EndsWith(".limit(5)", statements[0], StringComparison.Ordinal);
        Assert.Contains("status: 'open'", statements[1], StringComparison.Ordinal);
        Assert.Equal("db.orders.distinct(\"status\")", statements[2]);
        Assert.Equal("show collections", statements[3]);

        // Each one parses on its own, the regular expression with its escaped slash included.
        var find = MongoShell.Parse(statements[0]);
        Assert.Equal("x;y/z", find.Arguments[0]["path"].AsBsonRegularExpression.Pattern);
        Assert.Equal(["sort", "limit"], find.Cursor.Select(c => c.Name));
    }

    [Fact]
    public void Plan_of_a_find_as_it_ran()
    {
        var plan = Plans.Mongo(BsonDocument.Parse("""
            { queryPlanner: { winningPlan: { stage: "FETCH" } },
              executionStats: { nReturned: 2, executionStages: {
                stage: "FETCH", nReturned: 2, docsExamined: 2, filter: { status: { $eq: "open" } },
                inputStage: { stage: "IXSCAN", nReturned: 2, keysExamined: 3, indexName: "total_1", keyPattern: { total: 1 } } } } }
            """));

        var fetch = Assert.Single(plan);
        Assert.Equal("FETCH", fetch.Operation);
        Assert.Equal(2, fetch.ActualRows);
        Assert.Contains("2 documents examined", fetch.Detail, StringComparison.Ordinal);
        var scan = Assert.Single(fetch.Children);
        Assert.Equal("IXSCAN", scan.Operation);
        Assert.Contains("total_1", scan.Detail, StringComparison.Ordinal);
        Assert.Contains("3 keys examined", scan.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Plan_of_an_estimate_and_of_an_aggregate()
    {
        // The slot-based engine nests the plan in queryPlan.
        var estimated = Plans.Mongo(BsonDocument.Parse("""{ queryPlanner: { winningPlan: { queryPlan: { stage: "COLLSCAN", filter: {} } } } }"""));
        Assert.Equal("COLLSCAN", Assert.Single(estimated).Operation);
        Assert.Null(estimated[0].Detail);

        // An aggregate's stages are a chain, the first one's $cursor holding the query's plan.
        var aggregate = Plans.Mongo(BsonDocument.Parse("""
            { stages: [
                { $cursor: { queryPlanner: { winningPlan: { stage: "COLLSCAN" } } } },
                { $group: { _id: "$status", n: { $sum: { $const: 1 } } }, nReturned: 2 },
                { $sort: { sortKey: { n: -1 } } } ] }
            """));
        var sort = Assert.Single(aggregate);
        Assert.Equal("$sort", sort.Operation);
        var group = Assert.Single(sort.Children);
        Assert.Equal("$group", group.Operation);
        Assert.Equal(2, group.ActualRows);
        Assert.Equal("COLLSCAN", Assert.Single(group.Children).Operation);
    }
}
