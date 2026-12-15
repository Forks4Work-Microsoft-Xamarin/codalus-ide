# 0130. More database engines in the data host: DuckDB, ClickHouse, Redshift, Snowflake and Cassandra

- **Status:** accepted (2026-12-15; D62 and the M70 grilling, the maintainer's answers)
- **Date:** 2026-12-15
- **Deciders:** maintainer
- **Builds on:** [ADR 0037](0037-data-host-and-providers.md) (the data host and its engines), [ADR 0119](0119-components-downloaded-on-first-use.md) (parts downloaded on first use), [ADR 0121](0121-databases-through-ssh-and-kubernetes-tunnels.md) (tunnels)

## Context

The data host (`codalus-datahost`) had four engines, each a `DbEngine` over an ADO.NET driver: SQL Server, PostgreSQL, MySQL/MariaDB and SQLite. M70 adds nine more in four pull requests (D62). This one, M70a, adds the five that are SQL, or close to it: DuckDB, ClickHouse, Amazon Redshift, Snowflake (password and key pair) and Apache Cassandra. The questions it had to answer: whether engines are plugins, where DuckDB's large native library comes from, what the new drivers cost the package, how an edit is saved on an engine without transactions, and how engines without a container image are tested.

## Decision

**Built in, one `DbEngine` each.** The engines live in the data host beside the first four (D62 (1)): a provider API is proposed once three kinds of engine (SQL, document, key-value) show its shape, after M70b. Each engine says what it has instead of the shared code asking which engine it is: `Parameter`, `DefaultSchema`, `Transactional`, `EditsUnsupported` (ClickHouse: its primary key orders rows and doesn't name one), `Count`, `Insert`, `PageSkip` (Cassandra: CQL has no `OFFSET`), `Update`, `Delete`, `Literal`, `IsViewAsync`, `EmptySelect`, `ReaderKnowsKeys`, `KeysAsync`, `VersionAsync` (ClickHouse.Driver has no `ServerVersion`) and `ReleaseAsync` (the drivers that keep their own pools: Snowflake's, Cassandra's clusters, Redshift's data sources).

**The drivers**, all open source, with their licences in `THIRD-PARTY-NOTICES.md`:
- DuckDB: DuckDB.NET (MIT), DuckDB's own library (MIT).
- ClickHouse: ClickHouse.Driver, ClickHouse's own .NET client (MIT), over HTTP.
- Redshift: Npgsql, already the PostgreSQL driver, with its type loading off (its catalog query uses what Redshift lacks), one `NpgsqlDataSource` per connection string so the pool is kept; the engine is PostgreSQL's with Redshift's catalog (no indexes, informational constraints) and a text plan read by its indentation.
- Snowflake: Snowflake.Data (Apache-2.0), with its small native `sf_mini_core` (Apache-2.0, snowflakedb/drivers). Password or key pair (`snowflake_jwt` with `private_key_file`); an encrypted key's passphrase is the connection's password, kept like one (`SecretStorage`). Browser sign-in is M70c's.
- Cassandra: CassandraCSharpDriver (DataStax, Apache-2.0). It has no ADO.NET provider, so `CassandraAdo` is one of our own, small: a connection is a session of a cluster kept per contact points, credentials and port; commands bind `?` parameters; a reader is a row set paged by the driver. Its keyspaces are the explorer's databases; a table's key is its partition key, then its clustering columns.

**DuckDB's engine is a downloaded part.** Its native library is about 100 MB on Linux (28 MB gzipped), half again the whole data host. It is a component of ADR 0119, `duckdb-<rid>` (linux-x64, linux-arm64, osx universal, win-x64, win-arm64), built by `eng/package-components.sh` from DuckDB.NET.Bindings.Full's own `runtimes/` and left out of the packages by `names_component`. The first DuckDB connection asks for it (`ComponentDownloads.EnsureAsync`, the same one question), and the shell names its path in `data/connect`'s `library`; the host loads it through `ResolvingUnmanagedDll`, called only when nothing was found next to the host, so a source build, which has it, never downloads it. A missing library is an error that says so, not a crash.

**The new drivers ship as IL.** The data host is ReadyToRun for a fast first query. The new drivers and everything only they bring (Snowflake's AWS, Azure and Google storage SDKs, MSAL, BouncyCastle, Arrow, NodaTime, LZ4 and the rest, listed by name in `Codalus.Data.Host.csproj`'s `_CodalusJitOnly`) are excluded from it: with them compiled, the host grew from 36 MB to 83 MB; as IL, to 56 MB (14 MB to 22 MB zipped, on Linux x64). The cost is the JIT on a new engine's first queries, paid only by those who use it (not measured as a budget yet: TODO(issue)). The 20 MB are about 8.6% of the Linux package (`shell_mb`), so the next stable release's size gate may need the maintainer's accepted value from CI (`benchmarks/README.md`).

**Edits without a transaction are shown first.** `data/commitPreview` answers the statements `data/commit` would run, with their values as literals, and whether they run in one transaction. On Cassandra, the only engine here that edits without one (ClickHouse has none either, and its grid doesn't edit; its imports insert row by row, as Cassandra's do), **Commit** shows them (at most 30, then a count) and says they apply one by one with no rollback; inserts carry `IF NOT EXISTS` and updates and deletes `IF EXISTS`, so a row someone else changed or deleted stops the rest, and the message counts what was saved (D62 (7)). DuckDB, Snowflake and Redshift commit in one transaction, as the first four do. ClickHouse's grid is read-only, with the reason the grid gives (`readOnlyReason`).

**Plans** come from each engine's own `EXPLAIN`, read into the same tree: DuckDB's JSON, estimated and actual (the actual one's result-collector and explain wrappers dropped, its rows from `operator_cardinality`); ClickHouse's `EXPLAIN json = 1, indexes = 1`; Redshift's text; Snowflake's `EXPLAIN USING JSON` (its operators' parents in `parentOperators`). The last three have no actual plan here, and Cassandra no plan at all: each says where to look instead (`system.query_log`, `SVL_QUERY_SUMMARY`, the query profile, `TRACING ON`).

**Tunnels** reach ClickHouse, Redshift and Cassandra as the first engines (`DataTunnels.HostKeys`: `Host`, `Contact Points`; default ports 8123, 5439 and 9042). Snowflake is reached by its account's name over HTTPS and refuses a tunnel; a DuckDB file has none.

**Tests** (D62 (3)): DuckDB in process on temp files; ClickHouse and Cassandra on their images in `ContainerEngineTests` (Linux CI, skipped without a container runtime, removed afterwards), Redshift's catalog queries on PostgreSQL's image (they are PostgreSQL 8.0's); Snowflake against a stand-in on `MockHttpServer` that answers its login, query and logout requests as the service does, and checks a key pair's JWT signature with the public key. Each engine's plan parser and statement splitter against recorded output. Real Redshift and Snowflake are checked by hand at the checkpoint.

## Consequences

- A user of the first four engines gets nothing bigger to download and a data host 20 MB larger on disk; DuckDB's user downloads its engine once.
- A driver's quirk stays in its engine; the shared reading, paging and commit code asks the engine.
- ClickHouse and Cassandra take one statement a request: a script is split at its semicolons (`Statements.Split`, quotes and comments respected) and run in order.
- The stand-in for Snowflake can drift from the service; the checkpoint's run against a real account is what catches it.
- Snowflake's browser sign-in, Entra ID and AWS IAM sign-in for Redshift come with M70c's cloud sign-in.
