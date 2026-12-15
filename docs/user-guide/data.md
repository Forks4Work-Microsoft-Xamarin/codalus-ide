# Data and Entity Framework Core

Codalus IDE works with Entity Framework Core through your own `dotnet-ef` tool, the same one you would run in a terminal, so its behaviour always matches your EF Core version.

## The Entity Framework window

Open it from **Project → Entity Framework**, the Solution Explorer's context menu on a project that references EF Core, or **View → Other Windows → Entity Framework**. The solution must be trusted: EF's design-time tools build and run your code.

- **Context**: every `DbContext` in the solution. They are found as soon as the C# language service has loaded the projects, with the provider and the connection string name your code configures (`UseSqlite(GetConnectionString("Blogging"))`, Aspire's `AddNpgsqlDbContext<T>("db")`…). **Refresh** builds and asks `dotnet ef dbcontext list` too, which finds contexts that only a design-time factory creates.
- **Database**: where migrations apply. By default, the database your app's configuration points to. You can pick any connection string the startup project already has in `appsettings*.json` or its user secrets. It is passed to `dotnet ef` for that command only, and never stored.
- **Migrations**: oldest first, each **Applied**, **Pending**, or **Unknown** when the database can't be reached (the window says why).
- The status line shows the `dotnet-ef` version (local or global tool) and the project's EF Core version.

Commands build the startup project first, so their errors appear in the Error List. Their output goes to the **Entity Framework** output channel.

### Installing dotnet-ef

When `dotnet ef` isn't available, the window offers **Install dotnet-ef**:
- if the solution's tool manifest (`.config/dotnet-tools.json`) lists it, the .NET tools are restored (`dotnet tool restore`);
- otherwise it is installed as a local tool at your EF Core version (a tool manifest is created if needed).

The startup project must reference `Microsoft.EntityFrameworkCore.Design`, as for any use of the EF tools.

When `dotnet ef` fails to build the project, it says only "Build failed". Codalus then builds the startup project again and shows the errors that build reports, or says that the project builds, which means the failure was in `dotnet ef`'s own build (a migrations bundle builds one).

## Migrations

- **Add Migration…** asks for a name (a C# identifier) and opens the new migration.
- **Update Database** applies the pending migrations. **The SQL is shown first**: the exact script the update runs, with **Apply**, **Open in Editor** (to read or save it, without applying) and **Cancel**.
- **Update to This Migration** (or double-click) moves the database to the selected migration. When it is older than the last applied one, that is a revert, and the Down script is shown first.
- **Remove Last Migration** deletes the last migration's files and updates the model snapshot. If it is applied, it is reverted first, after a confirmation.
- **Script…** generates SQL from one migration to another (from the empty database by default), optionally idempotent (each migration checks the history table first; SQLite doesn't support it) and without transactions. It opens as an unsaved `.sql` file.
- **Bundle…** creates a migrations bundle: an executable that applies the migrations without the SDK or the source, optionally self-contained. Run it with `--connection` to update another database.

EF Core 9 and later refuse to update a database while the model has changes no migration covers: add a migration first.

## The model view

**Model** opens the context's model as a diagram: a box per entity type with its table, keys (`PK`), foreign keys (`FK`) and properties, owned types next to their owner (dashed), and a line per relationship from the dependent to the principal, with its multiplicity and delete behaviour. Many-to-many relationships show their join entity. The **Debug View** tab is EF's own description of the model (`DebugView.LongView`). Refresh builds and reads the model again.

The model is read by a small helper that runs on your app's runtime with your app's EF Core, like `dotnet ef` does: it creates the context the way the EF tools do (your app's host builder, or your `IDesignTimeDbContextFactory`).

## Compiled models

**Compiled Model…** runs `dotnet ef dbcontext optimize` into a folder of the project (`CompiledModels` by default). Use the result with `options.UseModel(<Context>Model.Instance)` to make startup faster for large models.

## Reverse engineering

**Reverse Engineer…** (also on a project's context menu) generates entity types and a `DbContext` from an existing database with `dotnet ef dbcontext scaffold`:
- the project the files go to, which needs the provider's EF Core package and `Microsoft.EntityFrameworkCore.Design`;
- the connection string (pick one the project already has, or type one) and the provider;
- the output folder, the context's name, and the tables and schemas (all by default);
- options: data annotations instead of the fluent API, no `OnConfiguring` (the default, so no connection string with a password ends up in your code), the database's own names, no pluralization, and overwriting existing files.

The generated context opens when it is done.

## The Database Explorer

**View → Other Windows → Database Explorer** (`Ctrl+Alt+D`), or **Tools → Database Explorer**, lists:
- **your connections**, which you add with **Add Connection…**: SQL Server, PostgreSQL, MySQL/MariaDB, SQLite, DuckDB, ClickHouse, Amazon Redshift, Snowflake, Apache Cassandra ([the newer engines](#duckdb-clickhouse-redshift-snowflake-and-cassandra)), MongoDB or Redis ([documents and keys](#mongodb-and-redis)); the server, port, database (or the SQLite or DuckDB file), the user and password (or Windows authentication for SQL Server), extra options, or a whole connection string; **Test Connection** checks it. **Edit Connection** opens one in the fields it was made with (a connection string they can't write again, such as SQL Server's `tcp:` or several hosts, opens as its string), with its password (saved, or given this session) in the masked box: the eye at its end shows it, and emptying the box removes the password. Connections are kept for your user account, without their password: tick **Save the password** to keep it in the operating system's credential store (Windows Credential Manager, the macOS Keychain, the Secret Service on Linux); otherwise you are asked once per session. A connection can reach its server [through an SSH host or into a Kubernetes cluster](#through-an-ssh-host-or-a-kubernetes-cluster).
- **From the solution**: the connection strings of the open solution's `appsettings*.json` files and user secrets, and the databases of a .NET Aspire AppHost that have a fixed port (with the password Aspire generated in the AppHost's user secrets). They are read from those files each time and never copied anywhere. A SQLite file named relative to the project is looked for in the project's folder. **Copy to My Connections** (on the connection's context menu) makes one of them yours, to change it or put it behind a tunnel: its password is kept for the session, or in the credential store if you tick **Save the password**.

Expanding a connection connects it and shows its databases (the connection's own first), then **Tables**, **Views**, **Procedures** and **Functions**, and for each table its columns (type, nullability, identity, foreign key), keys and indexes. The context menu has View Data, New Query, Reverse Engineer with EF Core (which fills the reverse engineering form with the connection and the selected tables), Refresh, Disconnect, Edit and Remove Connection (your connections), and Copy to My Connections (the solution's).

Database work happens in a separate process, `codalus-datahost`: a query that hangs or a driver that crashes never stops the IDE. SQL Server is reached through managed networking on every OS: Microsoft's native networking library for Windows isn't open source, so it isn't shipped. A server name with several addresses (an availability group's listener, a name with IPv4 and IPv6 addresses) is tried on all of them at once; add `MultiSubnetFailover=False` to the connection's options to try them one at a time.

### DuckDB, ClickHouse, Redshift, Snowflake and Cassandra

These engines are in the Database Explorer, table data and the query editor like the others, with what each of them has:
- **DuckDB** opens a `.duckdb` file in the data host itself, like SQLite, with its views, macros, keys and indexes, real transactions, and plans (`EXPLAIN` and `EXPLAIN ANALYZE`). Its engine (about 30 MB to download) isn't in the package: the first time you open a DuckDB database, it is downloaded from your version's release after a question ([Components](settings.md#components)). A source build has it already.
- **ClickHouse** connects over HTTP (port 8123; `Protocol=https` in the options for 8443) with its user, or the server's `default` user when the user is empty. Its catalog lists databases, tables, views, functions and data-skipping indexes; plans are `EXPLAIN json = 1` with the indexes each step used (estimated only). Table data is read-only: ClickHouse's primary key orders rows and doesn't identify one, so change data with a query (`ALTER TABLE … UPDATE`, `DELETE FROM`). A script runs one statement at a time.
- **Amazon Redshift** connects like PostgreSQL (port 5439), with its tables, views, keys and routines from its catalog. Its plans are the estimated `EXPLAIN` text, read into a tree; Redshift has no actual plan here.
- **Snowflake** connects to its **Account** (its identifier, such as `myorg-account1`) with a **Warehouse** (empty: the user's default), signing in with a password or with a **key pair** (`Sign in with a key pair`: the private key's `.p8` file, and its passphrase in the password box when the key is encrypted; the passphrase is kept like a password). Its catalog comes from its `INFORMATION_SCHEMA` and `SHOW … KEYS` (Snowflake's keys are informational). Plans are `EXPLAIN USING JSON` (estimated only). Snowflake connects over HTTPS by its account's name, so it doesn't go through a tunnel.
- **Apache Cassandra** connects to its **Contact points** (port 9042) and **Keyspace**, with or without a user. Its keyspaces are the databases, with their tables, materialized views, functions, aggregates and secondary indexes; a table's key is its partition key, then its clustering columns. Cassandra has no transactions: **Commit** first shows the statements it will run, one by one (each `INSERT` with `IF NOT EXISTS`, each `UPDATE` and `DELETE` with `IF EXISTS`), and if one fails, the ones before it stay saved. Pages are read from the start of the table (CQL has no `OFFSET`), a filter adds `ALLOW FILTERING`, and there are no plans. A script runs one statement at a time.

The drivers are open source: DuckDB.NET, ClickHouse.Driver, Npgsql for Redshift, Snowflake's own connector, and DataStax's driver for Cassandra.

### MongoDB and Redis

**MongoDB** connects with a `mongodb://` URL, written by the form's fields (server, port, database, an optional user, and the URL's options such as `authSource=admin` or `tls=true`), or a whole connection string (`mongodb+srv://` too). Its databases hold **Collections**, each with the fields of its first documents and its indexes.
- **View Data** shows a collection's documents a page at a time: each top-level field is a column, a nested value shows as JSON, and the selected document shows whole beside the grid, in the MongoDB shell's JSON (`ObjectId("…")`, `ISODate("…")`, `NumberDecimal("…")`). Edit a cell (it keeps the field's type: a number stays a number) or the document itself in the pane, which then replaces the stored one; a document is edited in one or the other before a commit, not both. **Add Row** makes a new document: type it in the pane. The **filter** is a query document (`{ status: "active", qty: { $gt: 5 } }`).
- **Commit** on a replica set or a sharded cluster saves in one transaction. A standalone server has none: Commit shows the commands first (`updateOne`, `replaceOne`, `insertOne`, `deleteOne`, each by `_id`), and they apply one by one.
- **New Query** takes the MongoDB shell's statements, read by the IDE (no JavaScript runs): `show dbs`, `show collections`, `db.runCommand({…})`, `db.createCollection("…")`, and a collection's `find`, `findOne`, `aggregate`, `countDocuments`, `distinct`, `insertOne`/`Many`, `updateOne`/`Many`, `replaceOne`, `deleteOne`/`Many`, `createIndex`, `dropIndex`, `getIndexes` and `drop`, with `.sort()`, `.skip()`, `.limit()`, `.projection()` and `.explain()` after a find. Documents show as a grid of their fields. **Display Estimated Execution Plan** shows the query planner's winning plan, and **Execute with Actual Execution Plan** its execution stats (the documents each stage returned).
- **Export…** writes documents as JSON (MongoDB's relaxed Extended JSON) or CSV; **Import…** inserts each object of a JSON array as a whole document.

**Redis** connects to its server and port (6379), with a user and password when the server has them (an empty user is Redis's `default`), a database number, and options such as `Ssl=true`; or a `redis://` or `rediss://` URL.
- Its databases (`db0`…`db15`) show their key counts. **View Data** (or double-click) on one opens its **Keys** page: a **pattern** (`user:*`, as `SCAN … MATCH` takes it), the keys with their type and time to live, **More** for the next page, and the selected key's value by its type: a string as text (JSON indented), a hash as fields and values, a list as its elements by index, a set as its members, a sorted set as members and scores. Streams and modules' types show read-only.
- Change values, add and delete entries, rename the key, set or clear its time to live (seconds; empty for none), make a **New Key** of any of those types, or **Delete Key**. **Commit** shows the commands, then sends them together in one `MULTI`/`EXEC`: Redis has no rollback, so if one fails the others still apply, and the error lists what failed. A list's element is deleted by index (`LSET` to a marker, then `LREM`).
- **New Query** takes Redis commands, one per line, as `redis-cli` quotes them (`HSET user:1 name "Ada Lovelace"`), and shows each reply as a grid. `SELECT`, `MULTI`/`EXEC`, `WATCH`, the subscribe commands and `MONITOR` are refused (choose the database in the editor's connection; Commit uses `MULTI`); **Cancel** closes the editor's own connection to the server.

The drivers are open source: MongoDB's own C# driver and StackExchange.Redis.

### Through an SSH host or a Kubernetes cluster

A database that this machine can't reach directly, one behind a bastion host or inside a cluster, connects through a tunnel the IDE opens with your own tools. In the connection's form, **Tunnel › Connect** chooses:
- **Directly** (the default).
- **Through an SSH host (ssh -L)**: the **SSH host** is `user@host`, `host:port` or a name from your `~/.ssh/config`. The server and port above it are the database's address **as the SSH host sees it** (`localhost` for a database on that host, `db.internal:5432` for one next to it). Your system's `ssh` (OpenSSH) signs in with its keys, agent and config (`ProxyJump` and the rest apply), or with the **Key file** you give the connection: ssh then offers only that key (`-i <file> -o IdentitiesOnly=yes`), for a key kept apart from the ones in your agent. A key's passphrase, a password or an unknown host key is asked in a dialog, passed to ssh once and never stored.
- **Into a Kubernetes cluster (kubectl port-forward)**: the **Resource** to forward to (`svc/postgres`, `pod/db-0`, `deployment/db`), its **Namespace** and the **Context**, kubectl's current ones when empty. **Browse…** lists the namespace's services and pods to pick from, and fills the port when the resource has one. Its **Port** is the database's port in the service or pod; no server is needed. Your `kubectl` and its kubeconfig sign in: a cloud's sign-in plugin works when it signs in without typed input (a browser, a cached token), as kubectl gets none.

The tunnel opens when the connection connects (Test Connection opens one of its own) and closes when it disconnects, is edited or removed, or the IDE exits; it listens only on this machine's loopback (`127.0.0.1`), on any free port unless you give the connection a **Local port**. With a local port, other tools on this machine (a database CLI, your app) can reach the database at `127.0.0.1` on that port while the connection is connected; if the port is taken, connecting says so instead of choosing another. If it ends by itself (the network dropped, the pod restarted), a notification says why, and the connection opens a new one the next time it is used. The tools' messages are in the **Data** output channel.

Through a tunnel:
- SQL Server needs a TCP port: a named instance (`server\instance`) is found through the SQL Browser, which a tunnel can't reach, so give its port (`server,port`). Its certificate is still checked against the server's own name. Windows authentication isn't expected to work (Kerberos needs the server's name); use SQL Server authentication.
- PostgreSQL's, Redshift's and MySQL's `SSL Mode=VerifyFull` check the certificate against `127.0.0.1` and fail; use `Require` or `VerifyCA`. ClickHouse over HTTPS checks its certificate against `127.0.0.1` too.
- `ssh` and `kubectl` must be on the search path. SQLite and DuckDB files, Snowflake, and connections with several hosts (or contact points) don't go through a tunnel. Only your own connections do: copy one of the solution's first.
- Only the Database Explorer, table data and query editors use the tunnel. **Reverse Engineer with EF Core** says it can't start from a tunnelled connection, as `dotnet ef` connects by itself: open a tunnel (or connect one with a **Local port**) and reverse engineer from a connection string that points at `127.0.0.1` on its port. Your app, EF commands and tests use their own connection strings.

## Table data

**View Data** (or double-click a table) shows its rows a page at a time (`data.pageSize`, 200), with First, Previous, Next and Last, the row count, and a **filter** (a `WHERE` condition, then Enter). A MongoDB collection shows its documents [beside their JSON](#mongodb-and-redis), and a Redis database opens its keys.
- Each column starts as wide as its values; drag a title's right edge to resize it. The rows keep the database's order (a page sorted in the window would pass for the table's): sort with an `ORDER BY` in a query.
- Edit cells in place; **Ctrl+0** sets a cell to NULL. Changed rows show `*`, new ones `+` (**Add Row**), deleted ones `−` (**Delete Row**).
- Nothing is saved until **Commit**, which applies every change in one transaction, finding rows by their primary key. If another session changed or deleted one of the rows in the meantime, nothing is saved. **Revert** discards the changes. Cassandra and a standalone MongoDB server have no transactions: Commit shows the statements first, and they apply one by one.
- Views, tables without a primary key, and ClickHouse's tables are read-only.
- **Export…** writes every row (not just the page) as CSV or JSON; **Import…** inserts the rows of a CSV file (with a header row of column names) or a JSON array of objects, in one transaction (Cassandra and ClickHouse, which have none, insert them one by one, and an error says how many were imported).

## Queries

**New Query** opens a SQL editor connected to the selected connection (and database); any `.sql` file can be connected with **Change the Query's Connection…** (also the status bar item `$(database) …` of a SQL editor).
- **Execute** (`Ctrl+Shift+E`) runs the selection, or the whole editor; **Execute Current Statement** (`Ctrl+Shift+Enter`) the statement at the caret. SQL Server scripts may use `GO` lines. ClickHouse and Cassandra take one statement a request, so a script is split at its semicolons and run in order.
- The **Query Results** window shows each result set as a grid (at most `data.maxRows` rows, 10,000, and it says when a result was cut), the **Messages** (`PRINT` output, notices, errors with their line, rows affected), the time and the row count. **Cancel** (`Alt+Break`) stops the query in the database.
- **Display Estimated Execution Plan** (`Ctrl+Shift+L`) and **Execute with Actual Execution Plan** (`Ctrl+Shift+M`) show the plan of the statement at the caret (or the selection) as a tree, with each operator's share of the cost and its estimated and actual rows: SQL Server's showplan, PostgreSQL's, MySQL's and DuckDB's `EXPLAIN`, SQLite's `EXPLAIN QUERY PLAN`, ClickHouse's `EXPLAIN json = 1`, Redshift's `EXPLAIN` text and Snowflake's `EXPLAIN USING JSON` (those four estimated only; Cassandra has none). **Open Plan** opens the engine's own plan (XML, JSON or text). An actual plan runs the statement, as it does in other tools.
- A query editor keeps its connection between runs, so temporary tables and `SET` options last.
- **History** lists your last 200 queries with their connection, time and outcome; double-click one to open it in a new editor.

## SQL editing

`.sql` files are colored for every dialect. With a connection, completion offers the dialect's keywords (each engine's own: DuckDB's `QUALIFY` and `read_parquet`, ClickHouse's `FINAL` and `PREWHERE`, Snowflake's `FLATTEN`, CQL's `ALLOW FILTERING`…), the database's tables, views and routines, and their columns (after `alias.` or `table.`, with the statement's aliases resolved); hovering a table shows its columns. SQL Server's T-SQL also gets syntax errors as you type and **Format Document**, from Microsoft's T-SQL parser (formatting is skipped for scripts with comments, which it would drop).

## SQL database projects

SDK-style SQL projects (`.sqlproj` using `Microsoft.Build.Sql`) open with their scripts and build into a `.dacpac` with Build, like any project. In a `.slnx`, give them `Type="C#"` (in a `.sln`, the SDK-style project type), as `dotnet build` needs. Schema compare and publishing to a database aren't available: they need DacFx, whose license isn't open source.
