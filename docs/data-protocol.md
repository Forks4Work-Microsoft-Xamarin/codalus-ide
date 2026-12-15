# Shell ↔ data host protocol

`codalus-datahost` ([ADR 0037](adr/0037-data-host-and-providers.md)) holds the database providers (SQL Server through Microsoft.Data.SqlClient with managed networking, PostgreSQL through Npgsql, MySQL and MariaDB through MySqlConnector, SQLite through Microsoft.Data.Sqlite, and M70's engines: [ADR 0130](adr/0130-more-database-engines.md), [ADR 0131](adr/0131-mongodb-and-redis.md)), the connections and query execution. It speaks JSON-RPC 2.0 with LSP framing (`Codalus.Rpc`) over stdio. The shell starts it on the first database action (`DataService` in `src/Codalus.Workbench/Data`) and supervises it with `SupervisedProcess`: after a crash it restarts and the open connections are registered again. `CODALUS_DATAHOST` points at another build (an apphost or a `.dll`); otherwise `datahost/` next to the shell is used. Contracts are in `src/Codalus.Data.Protocol/DataMessages.cs`.

The same executable with `--lsp` is the SQL language server ([ADR 0038](adr/0038-sql-language-service-and-database-projects.md)); see [protocol.md](protocol.md) for `codalus/sql/context`.

## Conventions

- **Connections** are registered by id with their **full** connection string (the password included), which the host keeps in memory only. Requests name the connection by id and, optionally, a `database` other than the connection's own (another connection string for PostgreSQL, which can't switch).
- **Values** travel as invariant strings; `null` is SQL NULL; binary values are `0x` hex (cut at 4 KB when read); dates are `yyyy-MM-dd HH:mm:ss.fffffff`. Values sent for edits and imports are converted to the column's type (SQLite: its declared type), and a value that doesn't convert is an error.
- **Cancellation**: `$/cancelRequest` cancels the request's command in the database (SQLite: `sqlite3_interrupt`). Handlers run on the thread pool, so a long query never holds other requests.

## Lifecycle

| Method | Params | Result | Notes |
|---|---|---|---|
| `initialize` | `{processId, protocolVersion}` | `{name, version, protocolVersion, engines}` | The first request after every (re)start. |
| `shutdown` (request), `exit` (notification) | | | |

## Requests

| Method | Params | Result | Notes |
|---|---|---|---|
| `data/connect` | `{id, engine (sqlserver \| postgresql \| mysql \| sqlite \| duckdb \| clickhouse \| redshift \| snowflake \| cassandra \| mongodb \| redis), connectionString, library?}` | `{serverVersion, database?, defaultSchema?}` | Opens the connection once (testing it) and registers it. `library`: the engine's native library when the host doesn't carry it (DuckDB's, a downloaded component); without it, a missing library is `-33201` with a message that says so. |
| `data/disconnect` | `{id}` | `{}` | Forgets it and closes its sessions (SQLite: releases the file). |
| `data/test` | `{engine, connectionString, library?}` | `{succeeded, serverVersion?, error?}` | Opens and closes; never registers. |
| `data/databases` | `{id}` | `{databases, current?, counts?}` | SQL Server's databases the login can open, PostgreSQL's that allow connections, MySQL's schemas without the system ones, SQLite's attached schemas, MongoDB's databases, Redis's numbered ones (`db0`…, `CONFIG GET databases`) with their key counts in `counts` (`INFO keyspace`). |
| `data/schema` | `{id, database?}` | `{database?, defaultSchema?, objects}` | Every table, view, procedure and function: `{schema?, name, kind, columns: [{name, type, nullable, isKey, isIdentity, default?}], keys: [{name, kind (primary \| foreign \| unique), columns, referencedSchema?, referencedTable?, referencedColumns?}], indexes: [{name, columns, isUnique}]}`. From each engine's catalogs (`INFORMATION_SCHEMA` and `sys.*`, `pg_catalog`, `information_schema`, `sqlite_schema` and `pragma_*`). |
| `data/read` | `{id, database?, table: {schema?, name}, offset, count, orderBy?, descending, filter?}` | `{columns: [{name, type, nullable?}], rows, keyColumns, readOnly, readOnlyReason?, elapsedMilliseconds, documents?}` | A page, ordered by `orderBy` or the primary key. `filter` is a `WHERE` condition the user typed (MongoDB: a query document in the shell's JSON). Views and tables without a primary key are read-only. MongoDB: a column per top-level field (nested values as the shell's JSON, `_id` first), and `documents`, each row's whole document in the shell's JSON. |
| `data/count` | `{id, database?, table, filter?}` | `{count}` | |
| `data/commit` | `{id, database?, table, changes: [{kind (insert \| update \| delete), key?, values?, document?}]}` | `{affected}` | One transaction (MongoDB: on a replica set or a sharded cluster; a standalone server's changes apply one by one). MongoDB's `values` keep each stored field's type, and a `document` (the shell's JSON) is inserted, or replaces the one with the key's `_id`. Updates and deletes find their row by its key values as read; one that matches no row rolls everything back with `-33203`. Cassandra has no transactions: each statement applies on its own (`INSERT … IF NOT EXISTS`, `UPDATE`/`DELETE … IF EXISTS`), and the first that isn't applied stops the rest with `-33203`, the ones before it kept. ClickHouse's tables are read-only. |
| `data/commitPreview` | as `data/commit` | `{statements, transactional}` | The statements `data/commit` would run, with their values written as literals, and whether they run in one transaction. The shell shows them before a commit on an engine without one. Runs nothing. |
| `data/execute` | `{id, text, database?, session?, plan (none \| estimated \| actual), maxRows}` | `{resultSets: [{columns, rows, truncated, recordsAffected}], messages: [{kind (info \| warning \| error), text, line?}], elapsedMilliseconds, plan?}` | A batch (SQL Server: split on `GO` lines, the next batch runs after an error). `session` keeps a connection for a query editor until `data/closeSession`. The engine's messages (`PRINT`, notices) and errors come back as messages; rows changed become an info message. `plan`: `{format (xml \| json \| text), raw, roots: [PlanNode], actual}`, a `PlanNode` being `{operation, detail?, estimatedRows?, actualRows?, estimatedCost?, costPercent?, children}`; see below. |
| `data/closeSession` | `{id, session}` | `{}` | |
| `data/export` | `{id, database?, format (csv \| json), path, table?, query?}` | `{rows}` | Every row of the table (or the query), streamed: CSV with a header row (RFC 4180), or a JSON array of objects. |
| `data/import` | `{id, database?, table, format, path}` | `{rows}` | CSV with a header row of column names (an empty unquoted field is NULL, `""` an empty string) or a JSON array of objects; one transaction, so a failing row imports nothing. MongoDB inserts each JSON object as a whole document, and exports relaxed Extended JSON. |
| `data/keys` | `{id, database?, pattern, cursor, count}` | `{keys: [{key, type, ttl?}], cursor}` | Redis: a `SCAN` page (`MATCH pattern COUNT count`) from `cursor` (`"0"` first), each key with its type (`string`, `hash`, `list`, `set`, `zset`, `stream`, or a module's) and time to live in seconds; the next `cursor`, `"0"` after the last. |
| `data/keyValue` | `{id, database?, key, maxEntries}` | `{key, type?, ttl?, text?, entries?, length, truncated, readOnly}` | Redis: a key's value by its type. A string's `text` (its first megabyte, read-only when cut); the others' `entries`, `{field?, value, score?}`: a hash's fields (`HSCAN`), a list's elements with their index as `field`, a set's members, a sorted set's members and scores, a stream's entries (id and fields, read-only), at most `maxEntries`. `type` is null when the key doesn't exist. |
| `data/keyCommit` | `{id, database?, edits: [{kind, key, field?, value?, score?, index?, ttl?, newKey?, type?}]}` | `{commands, applied}` | Redis: the edits as commands sent in one `MULTI`/`EXEC`. Kinds: `setString` (`SET … KEEPTTL`), `setField`, `removeField`, `setIndex`, `append`, `removeIndex` (`LSET` to a marker, then `LREM`), `addMember` (a score: a sorted set's), `removeMember`, `expire` (`ttl` null: `PERSIST`), `rename` (`RENAMENX`), `delete`, `create` (a new key of `type` with its first entry, `SET … NX` for a string). Redis has no rollback: replies that failed (an error, `RENAMENX` or `SET NX` refused) are listed in a `-33201` error, the others applied. |
| `data/keyCommitPreview` | as `data/keyCommit` | `{commands, applied: 0}` | The commands `data/keyCommit` would send, as `redis-cli` quotes them. Runs nothing. |

**Plans.**
- SQL Server: `SET SHOWPLAN_XML ON` (estimated, nothing runs) or `SET STATISTICS XML ON` (actual: the statements run and their results come back too), parsed from the showplan XML's `RelOp` tree, each operator with its own share of the statement's cost.
- PostgreSQL: `EXPLAIN (FORMAT JSON)`, with `ANALYZE` for actual (the statement runs).
- MySQL: `EXPLAIN FORMAT=JSON`, and `EXPLAIN ANALYZE` (a text tree) for actual; MariaDB: `ANALYZE FORMAT=JSON` for actual.
- SQLite: `EXPLAIN QUERY PLAN`; there is no actual plan (`-33202`).
- DuckDB: `EXPLAIN (FORMAT JSON)`, and `EXPLAIN (ANALYZE, FORMAT JSON)` for actual, its result-collector and explain wrappers dropped.
- ClickHouse: `EXPLAIN json = 1, indexes = 1`; Redshift: `EXPLAIN` text, read by its indentation; Snowflake: `EXPLAIN USING JSON`. Estimated only (`-33202`). Cassandra has no plans.
- MongoDB: the `explain` command on a `find`, `aggregate` or `countDocuments`, `queryPlanner` (estimated) or `executionStats` (actual: it runs, its documents aren't returned); the winning plan's stages are the tree. Redis has no plans.

**The query editor's text.** MongoDB takes the shell's statements, read by the host's own parser (`MongoShell`; no JavaScript runs): `show dbs`, `show collections`, database methods and a collection's methods with a find's cursor methods, their arguments in the shell's relaxed JSON. Redis takes one command a line, quoted as `redis-cli` quotes, on the editor's own connection (`session`), which a cancellation closes; `SELECT`, `MULTI`, `EXEC`, `DISCARD`, `WATCH`, the subscribe commands, `MONITOR`, `QUIT` and `RESET` are refused with the reason.

## Errors

| Code | Meaning |
|---|---|
| -33200 | The connection isn't registered (the shell connects again and retries). |
| -33201 | The database answered with an error, or a value didn't convert; the message is meant for the user. |
| -33202 | Not supported here (an actual plan on SQLite, ClickHouse, Redshift or Snowflake; any plan on Cassandra). |
| -33203 | A commit's row changed or was deleted since it was read: nothing was committed. |
