using Codalus.Data.Host.Engines;

namespace Codalus.Workbench.Tests;

/// <summary>
/// The data host's text handling for the M70a engines (ADR 0130): statements split for engines that take one per
/// request, and the plans each engine prints, in the shapes their servers send.
/// </summary>
public sealed class DataEngineTextTests
{
    [Fact]
    public void Statements_split_on_top_level_semicolons_only()
    {
        var text = """
            CREATE TABLE t (id int PRIMARY KEY, note text); -- a comment; with a semicolon
            INSERT INTO t (id, note) VALUES (1, 'a; b');
            /* block; comment */ SELECT "odd;name" FROM t;
            CREATE FUNCTION f() RETURNS int LANGUAGE java AS $$ return 1; $$;

            """;

        var statements = Statements.Split(text);

        Assert.Equal(4, statements.Count);
        Assert.StartsWith("CREATE TABLE", statements[0], StringComparison.Ordinal);
        Assert.Contains("'a; b'", statements[1], StringComparison.Ordinal);
        Assert.Contains("\"odd;name\"", statements[2], StringComparison.Ordinal);
        Assert.Contains("$$ return 1; $$", statements[3], StringComparison.Ordinal);
    }

    [Fact]
    public void Backslash_escapes_keep_a_quote_inside_a_ClickHouse_string()
    {
        Assert.Equal(2, Statements.Split(@"SELECT 'it\'s; fine'; SELECT 2", backslashEscapes: true).Count);

        // Standard SQL doubles the quote instead, and a backslash is an ordinary character.
        Assert.Equal(["SELECT 'C:\\'", "SELECT 'it''s; fine'"], Statements.Split(@"SELECT 'C:\'; SELECT 'it''s; fine'"));
    }

    [Fact]
    public void A_text_without_statements_splits_into_none()
    {
        Assert.Empty(Statements.Split("  -- only a comment\n ; ;"));
    }

    [Fact]
    public void DuckDb_plans_estimated_and_analyzed()
    {
        var estimated = Plans.DuckDb("""
            [{"name": "HASH_JOIN", "children": [
                {"name": "SEQ_SCAN ", "children": [], "extra_info": {"Table": "products", "Estimated Cardinality": "3"}},
                {"name": "SEQ_SCAN ", "children": [], "extra_info": {"Table": "categories", "Filters": "name='Tea'", "Estimated Cardinality": "1"}}],
              "extra_info": {"Join Type": "INNER", "Conditions": ["category_id = id"], "Estimated Cardinality": "3"}}]
            """);
        var join = Assert.Single(estimated);
        Assert.Equal("HASH_JOIN", join.Operation);
        Assert.Equal(3, join.EstimatedRows);
        Assert.Contains("Conditions: category_id = id", join.Detail, StringComparison.Ordinal);
        Assert.Equal("SEQ_SCAN", join.Children[0].Operation);

        // EXPLAIN ANALYZE wraps the plan in the query's own operators, and counts rows.
        var analyzed = Plans.DuckDb("""
            {"operator": [{"name": "RESULT_COLLECTOR", "children": [{"name": "EXECUTE", "children": [{"name": "EXPLAIN_ANALYZE", "children": [
                {"name": "SEQ_SCAN", "intermediate_rows": 2, "children": [], "extra_info": {"Table": "memory.main.t", "Estimated Cardinality": "1"}}]}]}]}]}
            """);
        var scan = Assert.Single(analyzed);
        Assert.Equal("SEQ_SCAN", scan.Operation);
        Assert.Equal(2, scan.ActualRows);
        Assert.Equal(1, scan.EstimatedRows);
    }

    [Fact]
    public void ClickHouse_plan_with_its_indexes()
    {
        var plan = Plans.ClickHouse("""
            [{"Plan": {"Node Type": "Expression", "Description": "(Project names)", "Plans": [
                {"Node Type": "ReadFromMergeTree", "Description": "shop.products",
                 "Indexes": [{"Type": "PrimaryKey", "Initial Granules": 10, "Selected Granules": 2}]}]}}]
            """);
        var root = Assert.Single(plan);
        Assert.Equal("Expression", root.Operation);
        var read = Assert.Single(root.Children);
        Assert.Equal("ReadFromMergeTree", read.Operation);
        Assert.Contains("PrimaryKey 2/10 granules", read.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Redshift_text_plan_nests_by_its_arrows()
    {
        var plan = Plans.PostgresText("""
            XN Hash Join DS_DIST_NONE  (cost=0.05..0.14 rows=1 width=516)
              Hash Cond: ("outer".category_id = "inner".id)
              ->  XN Seq Scan on products p  (cost=0.00..0.03 rows=3 width=520)
              ->  XN Hash  (cost=0.04..0.04 rows=1 width=4)
                    ->  XN Seq Scan on categories c  (cost=0.00..0.04 rows=1 width=4)
                          Filter: ((name)::text = 'Tea'::text)
            """);
        var join = Assert.Single(plan);
        Assert.Equal("XN Hash Join DS_DIST_NONE", join.Operation);
        Assert.Contains("Hash Cond", join.Detail, StringComparison.Ordinal);
        Assert.Equal(1, join.EstimatedRows);
        Assert.Equal(["XN Seq Scan on products p", "XN Hash"], join.Children.Select(c => c.Operation));
        var categories = Assert.Single(join.Children[1].Children);
        Assert.Contains("Filter", categories.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Snowflake_plan_nests_by_parent_operators()
    {
        var plan = Plans.Snowflake("""
            {"GlobalStats": {"partitionsTotal": 4, "partitionsAssigned": 1},
             "Operations": [[
                {"id": 0, "operation": "Result", "expressions": ["P.NAME"]},
                {"id": 1, "parentOperators": [0], "operation": "InnerJoin", "expressions": ["joinKey: (C.ID = P.CATEGORY_ID)"]},
                {"id": 2, "parentOperators": [1], "operation": "TableScan", "objects": ["SHOP.PUBLIC.PRODUCTS"], "partitionsAssigned": 1, "partitionsTotal": 2},
                {"id": 3, "parentOperators": [1], "operation": "Filter", "expressions": ["C.NAME = 'Tea'"]},
                {"id": 4, "parentOperators": [3], "operation": "TableScan", "objects": ["SHOP.PUBLIC.CATEGORIES"]}]]}
            """);
        var result = Assert.Single(plan);
        var join = Assert.Single(result.Children);
        Assert.Equal(["TableScan", "Filter"], join.Children.Select(c => c.Operation));
        Assert.Contains("partitions 1/2", join.Children[0].Detail, StringComparison.Ordinal);
        Assert.Equal("TableScan", Assert.Single(join.Children[1].Children).Operation);
    }
}
