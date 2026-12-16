# 0131. MongoDB and Redis in the data host: documents beside their JSON, keys by type

- **Status:** accepted (2026-12-15; D62 and the M70b questions, the maintainer's answers)
- **Date:** 2026-12-15
- **Deciders:** maintainer
- **Builds on:** [ADR 0037](0037-data-host-and-providers.md) (the data host), [ADR 0130](0130-more-database-engines.md) (M70a's engines, the commit preview), [ADR 0121](0121-databases-through-ssh-and-kubernetes-tunnels.md) (tunnels)

## Context

M70b is M70's second pull request (D62): the first engines that aren't SQL. A MongoDB collection holds documents of any shape; a Redis database holds keys of several types, each read and written with commands of its own. The data host's engines are ADO.NET-shaped (`DbEngine`), and the shell's table data is a grid of rows. The questions: how a document shows and is edited, what the query editor takes without running JavaScript (D62 (8)), how a Redis database is browsed and its values edited, how a commit is shown on engines without transactions (D62 (7)), and how the two fit the engines' shape.

## Decision

**Both are `DbEngine`s, through small ADO.NET wrappers of our own.** `MongoAdo` and `RedisAdo` give each driver a connection, a command and a reader, so the explorer, the query editor, sessions, cancellation, export and import go through the shared code; what only they have is in their engines and in four Redis methods.

**MongoDB: a grid with the document beside it** (the maintainer's choice of three). A collection's page is a column per top-level field (`_id` first), a nested value written as the shell's JSON, and `data/read`'s `documents` carries each row's whole document, which the shell shows beside the grid in a JSON pane. A cell edit keeps the stored field's type (a number stays a number, a fraction in an integer field makes a double, a decimal stays a decimal; a new field is read as the shell's JSON when it parses, else as text) and is an `updateOne` with `$set`; an edit in the pane replaces the document (`replaceOne` by `_id`), and a row edited both ways is refused at commit rather than guessed. A new document is typed in the pane (`insertOne`). The filter is a query document.

**MongoDB's query editor: the shell's statements, our parser** (D62 (8)). `MongoShell` reads `show dbs`, `show collections`, a database's methods and a collection's (`find`, `aggregate`, `countDocuments`, `distinct`, the inserts, updates, replaces and deletes, the index methods, `drop`) with a find's cursor methods (`sort`, `skip`, `limit`, `projection`, `explain`). Arguments are the shell's relaxed JSON, read by MongoDB.Bson's own reader (unquoted keys, single quotes, `ObjectId(…)`, `ISODate(…)`, `NumberDecimal(…)`, regular expressions). No JavaScript runs, and a statement that isn't in the subset is an error that says what is. Plans are the `explain` command's winning plan, `queryPlanner` or `executionStats`.

**MongoDB's transactions only where the server has them.** A connection asks the server (`hello`) whether it is a replica set or a sharded cluster: there, a commit is one transaction, as on the SQL engines. A standalone server has none: the commit's commands are shown first and apply one by one (`data/commitPreview`'s `transactional: false`), as Cassandra's are. One `MongoClient` is kept per connection string (its own pool), as the driver expects.

**Redis: a Keys page per database** (the maintainer's choice). The explorer lists `db0`… (`CONFIG GET databases`, 16 when the server refuses `CONFIG`) with their key counts (`INFO keyspace`). A database opens a document: a pattern (`SCAN … MATCH`), pages of keys with their type and time to live (pipelined `TYPE` and `TTL`), and the selected key's value by its type (the maintainer's choice): a string as text (JSON shown indented and written back compact), a hash's fields, a list's elements by index, a set's members, a sorted set's members and scores, each a grid whose rows are added, changed and deleted; streams and modules' types read-only. Rename, time to live and a new key of each type are edits like the others.

**Redis's commit: the commands first, then one `MULTI`/`EXEC`.** The page's edits become commands in a fixed order (the value's sets, a list's removals from the last index down, additions, the time to live, the rename last), shown before they are sent (`data/keyCommitPreview`), then sent together. `MULTI`/`EXEC` runs them without others in between but has no rollback: replies that failed (an error, `RENAMENX` or `SET NX` refused) are listed in the error, and the others stay applied, as the dialog says. A new string uses `SET … NX`, a renamed key `RENAMENX`, so neither overwrites a key someone else made; a string's new value keeps its time to live (`KEEPTTL`). A list has no remove-by-index: the element is set to a unique marker and the marker removed, in the same `MULTI`.

**Redis's query editor: `redis-cli`'s lines.** One command a line, quoted as `redis-cli` quotes (`RedisCommandLine`), each reply a grid (pairs for maps and `WITHSCORES`, a cursor row for `SCAN`). A query editor's session has a connection of its own, which a cancellation closes, so a blocking command (`BLPOP`) never holds the explorer's. `SELECT`, `MULTI`, `EXEC`, `DISCARD`, `WATCH`, the subscribe commands, `MONITOR`, `QUIT` and `RESET` are refused with the reason: the database is the editor's connection's, and a commit is the Keys page's.

**Connections.** MongoDB's is a URL (`mongodb://`, `mongodb+srv://`), the form writing `mongodb://[user@]host[:port]/database?options`; Redis's is `Host=…;Port=…;User=…;Database=…` or a `redis://`/`rediss://` URL. A URL's password is taken out of it and kept by `SecretStorage` like any other (an empty Redis user is `default`); X.509, AWS and OIDC sign-in need none. Through a tunnel, the URL's host becomes `127.0.0.1` and its port the tunnel's (MongoDB with `directConnection=true`, as the server would otherwise name its replica set's members); `mongodb+srv://`, several hosts and sockets don't go through one.

**The drivers**: MongoDB's own C# driver (Apache-2.0) and StackExchange.Redis (MIT), with what they bring (DnsClient, SharpCompress, Snappier, ZstdSharp, RESPite), all in `THIRD-PARTY-NOTICES.md`, none native, shipped as IL like M70a's (`_CodalusJitOnly`). MongoDB's client-side encryption library, which is native, is a separate package and isn't used.

**Tests**: `MongoShellTests` (the parser), and in `ContainerEngineTests` MongoDB on `mongo:8.0` (standalone, and a one-member replica set for the transaction) and Redis on `redis:7.4-alpine` with a password; `DocumentDataShellTests` drive the shell's grid and JSON pane and the Keys page against the same images (Linux CI, skipped without a container runtime).

## Consequences

- The provider API (D62 (2)) now has three shapes to fit: SQL tables, documents and keys. Its proposal is a later item.
- A MongoDB document with fields the page's columns don't show is still edited whole in the pane; the grid shows the fields of the page's documents.
- A Redis value is read up to 1,000 entries, and a string up to a megabyte (read-only beyond): editing a larger hash or list edits the entries shown, which is what the commands name.
- Redis's commits can leave part of the edits applied; the dialog says so before, and the error after.
- Cosmos DB and DynamoDB, which are document and key stores too, come with M70c's cloud sign-in and reuse the document grid and pane.
