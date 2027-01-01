# Change Log

All notable changes to this project will be documented in this file.

<a name="2.5.0"></a>

# 2.5.0 (Unreleased)

🐛 Bug Fixes

- Fixed (RSSL-12685): `Multicast` no longer loses rows when a linked component is busy. It used a
  `BroadcastBlock`, which keeps only the latest row for a target that postpones it, so `Multicast` in
  front of a batch destination slower than the source delivered a fraction of the rows. Every
  `LinkTo` now gets its own output buffer, and each row is cloned into every output whose predicate
  it matches. The rows a slow destination has not taken yet wait in memory. `LinkTo` on a `Pipeline`
  links its last step, so a pipeline that ends with `Multicast` still gives every row to each target.
- Fixed (RSSL-12721): `DbMerge` no longer deletes the rows it has not received when the data flow
  fails. It treated every row that had not arrived before the error as deleted in the source, so in
  `DeltaMode.Full` a failed run could empty the destination table. Now nothing is deleted after an
  error, and the component linked to `DbMerge` fails with the same error instead of completing
  successfully. The batches written before the error stay in the table. The linked component does
  not get their rows; take them from `DeltaTable`, which after an error contains only the rows of the
  written batches and no longer those of the batch that failed.
- Fixed (RSSL-12722): `DbMerge` writes every row when `BatchSize` is set after the table name, as in
  `new DbMerge<Row>(connection, "table") { BatchSize = 50 }`. It wrote only full batches of the
  previous size and completed successfully without the remaining rows, so with fewer than 1000 rows
  neither the table nor the component linked to `DbMerge` got anything.
- Fixed (RSSL-12688): `CrossJoin` fails its output when its passing input or `CrossJoinFunc` fails. The
  destination used to complete successfully with part of the rows.
- Fixed (RSSL-12686): a row goes to the first link whose predicate it matches, and to no other. A row
  that a busy target postponed used to go to the next link, such as a `VoidDestination`.
- Fixed (RSSL-12686): a failed component fails the flow. The component before it fails with the same
  error, and so do the other components linked to it; they used to wait forever. A row that matches
  no link fails the flow as well, with an error that names the component it came from.
- Fixed (RSSL-12686): when one input of `MergeJoin` ends before the other, the components linked next
  to the join by predicate get all of their rows; they used to wait forever. An error in the join
  function fails both inputs. `MergeJoinTarget.Completion` and `Wait` follow the whole join instead of
  throwing `NotSupportedException`.
- Fixed (RSSL-12686): a `Pipeline` linked by predicate always discards the rows that match none of its
  links; it used to wait forever unless its `Completion` was read.
- Changed (RSSL-12686): `LinkTo` throws an `InvalidOperationException` when the component has already
  started to send rows. A row used to wait for a link added later; now a row that matches no link
  fails the flow, so add all links before executing the source.
- Fixed (RSSL-12729): `DbMerge` no longer loses the rows it updates when a batch cannot be written. It
  deleted the old rows and inserted the new ones without a common transaction, so after a failed insert
  the table had neither. Now both happen in one transaction and the rows keep their old values. On
  ClickHouse, which has no transactions, the rows are still lost if the server rejects the insert.

<a name="2.4.0"></a>

# 2.4.0 (2026-11-17)

✨ Features

- Added (MLRSSL-1727): the abstract `KafkaSource<TOutput, TKafkaKey, TKafkaValue>` gives a Kafka
  source the whole consumed message. A derived class overrides `ConvertConsumeResult`, which receives
  `ConsumeResult<TKafkaKey, TKafkaValue>`: the key, the publish time (`Message.Timestamp`), the
  headers, the partition and the offset. `ConfigureConsumerBuilder` takes a
  `ConsumerBuilder<TKafkaKey, TKafkaValue>`. `ConvertConsumeResult` also receives messages with a
  `null` value, so a source can handle tombstones of a compacted topic; a derived class that does not
  need them overrides `SkipNullValues` to return `true`.
  `KafkaSource<TOutput, TKafkaValue>` now derives from it with the key type `Ignore`, still skips
  messages with a `null` value and keeps its public and protected members, their types and its
  constructors, so `KafkaJsonSource<TOutput>` and other existing derived sources compile and work
  without changes.

🐛 Bug Fixes

- Fixed (MLRSSL-1727): a Kafka source no longer fails when a `ConsumeException` comes from a message
  without a key or value (for example, a missing key read as `int`). The error row has `null` in
  place of the base64 key or value and goes to the linked error output.

📝 Documentation

- `docs/dataflow/kafka.md` covers reading the key and message metadata with the new base source.

<a name="2.2.0"></a>

# 2.2.0 (2026-10-06)

✨ Features

- `PostgresXminTailSource<TOutput>` can be declared in XML-defined flows and run from a scheduler.
  It now declares `IDataFlowSource<TOutput>`, so `DataFlowXmlReader` finds it by name;
  `MongoChangeStreamSource<TOutput>` got the same declaration. `RowMapper` is optional: for
  `ExpandoObject` output it defaults to the column-name-keyed mapping `DbSource` uses, and the
  internal `_xmin_val` frontier column is left off the row. For any other output type an unset
  mapper fails with an explicit message. New `StopWhenEmpty` (default `false`) ends the flow after
  the first polling round that returns no rows, so a scheduled run drains what accumulated and
  terminates without a cancellation token; the next run resumes from the committed checkpoint.
  Together with the non-generic `CheckpointWriter` and `DbCheckpointStore`, a checkpointed tail
  read needs no compiled code.

🐛 Bug Fixes

- Fixed: `PostgresXminTailSource` and `DbCheckpointStore` work on `CloneIfAllowed()` of their
  connection manager, like every other database component. `DataFlowXmlReader` shares one manager
  per connection string, and a per-record checkpoint commit could replace the connection under the
  source's open reader (`Received backend message BindComplete while expecting
  ReadyForQueryMessage`), intermittently. The source also reads a whole batch into memory and
  releases the reader before emitting rows; `BatchSize` bounds what is held.
- Fixed: every package now declares `PackageReadmeFile`. The README was packed into all 15
  packages, but only `EtlKit` declared it, so the other 14 packages had no README on nuget.org.

📝 Documentation

- The README, the guides, the API docs footer and the NuGet "Project website" link point to
  [www.etlkit.org](https://www.etlkit.org).
- `docs/dataflow/streaming-sources.md` covers XML-defined tail reads and scheduled runs.
- Tech debt recorded in `docs/tech-debt/`: a public API snapshot with a review plan, and a
  checkpoint that does not advance past records that produce no output rows.

🔧 Internal

- `test/Set-Configuration.ps1` resolves the config environment path relative to the script and
  stops on the first error, so a run from the repository root no longer produces configs with empty
  hosts.

<a name="2.1.0"></a>

# 2.1.0 (2026-09-02)

✨ Features

- `MongoChangeStreamSource<TOutput>` gained an explicit start position. Three additive
  properties control where a change stream starts when no checkpoint exists and how a stored token
  is applied on restart: `StartAtOperationTime` (`DateTimeOffset?`, cold-start point in time),
  `StartAfter` (`string?`, resume token to start strictly after) and `CheckpointResumeMode`
  (new `ChangeStreamResumeMode` enum, `ResumeAfter` by default, `StartAfter` to resume past an
  `invalidate` event). Exactly one of `resumeAfter`/`startAfter`/`startAtOperationTime` reaches
  `ChangeStreamOptions`; a stored checkpoint always outranks the configured seeds. Contradictory
  configuration (both seeds set, or an operation time outside the BSON timestamp range) throws
  `InvalidOperationException` before any connection is attempted. New helper
  `MongoChangeStreamPosition.Current(...)` snapshots the deployment's cluster time so callers do
  not depend on the client clock. Without a seed the source previously started wherever `Watch()`
  landed and silently lost every event written between process start and cursor open.
- Non-generic `CheckpointWriter` (`ExpandoObject` rows, `long` position exposed as
  `PositionColumn`) and non-generic `DbCheckpointStore` (`long` position) in `EtlKit.Common`, so
  checkpointing can be declared in XML-defined flows. `DataFlowXmlReader` resolves interface
  properties by simple type name and cannot close an open generic, which made the generic
  `CheckpointWriter<TInput, TPosition>` and `DbCheckpointStore<TPosition>` unusable from XML.
- `KafkaTransformation` is now two chained dataflow stages: a fire-and-forget
  produce stage, so librdkafka keeps batching on the wire, and a confirm stage that awaits delivery
  reports strictly in row order and forwards a row only once its delivery is confirmed. A delivery
  failure is attributed to the row that caused it and routed to `ErrorHandler` (or thrown) before
  any later row passes. New `MaxUnconfirmedMessages` (default `1000`) bounds how far the produce
  stage can race ahead of the confirm stage; it is applied as `BoundedCapacity` of both stages, so
  the steady-state ceiling of unconfirmed rows is roughly twice the value. `KafkaTransformation`
  now implements `IDisposable`.

🐛 Bug Fixes

- Fixed: `KafkaTransformation` no longer swallows errors from a misconfigured or
  unreachable Kafka broker. Delivery errors reported in the `DeliveryReport` are raised as
  `ProduceException` for the failing row and propagate through the error handler or fail the flow.
- Fixed: `MongoChangeStreamSource` stopped spinning at full CPU after the server closed
  the change stream cursor (for example after an `invalidate`). The outer retry loop was removed;
  when `MoveNext` returns `false` the source logs a warning and completes. On a standalone
  deployment `MongoChangeStreamPosition.Current` now throws `InvalidOperationException` naming the
  replica-set requirement instead of a bare `KeyNotFoundException`.
- Fixed: `EtlKit.Scripting` bumps `Microsoft.CodeAnalysis.CSharp.Scripting` from
  4.8.0 to 4.9.2. The netstandard2.0 binary is compiled against `System.Collections.Immutable`
  8.0.0.0, but MSCA 4.8.0 only guaranteed 7.0.0 to consumers, so `ScriptedTransformation` failed
  with `FileNotFoundException` on net6.0+ hosts. MSCA 4.9.2 declares the 8.0.0 floor in every
  dependency group.
- Fixed: `ScriptedRowTransformation` no longer fails a mapping on Roslyn compiler
  warnings. Mappings that bind Newtonsoft.Json types pull `System.Linq.Expressions` into the script
  compilation and trigger CS1701 unification warnings on newer runtimes although the script runs
  correctly. Only `Error` severity diagnostics abort a mapping; warnings are logged once per
  distinct message.
- Fixed: scripts compiled by `EtlKit.Scripting` with dynamic globals now reference
  `Microsoft.CSharp`. Any operation on a null-valued `ExpandoObject` field (declared as `dynamic`
  in the generated globals type) previously failed with CS0656 because DLR call-site support was
  never seeded into the compilation references.
- Fixed: `DbConnectionManager` recreates the connection between open retries and
  surfaces the first real exception instead of the last. `ClickHouse.Ado` refuses to reopen a
  connection whose previous `Open()` failed ("Connection already open.") while still reporting the
  state as not open, so the old retry loop looped on that misleading error instead of recovering.

📝 Documentation

- XML documentation coverage of the public API raised from 61% to 94% across `EtlKit.Primitives`,
  `EtlKit.Common`, `EtlKit`, `EtlKit.ClickHouse` and `EtlKit.Logging.Database` (GitHub PR #4).
  Contributed by Yan Shokurov (@yanshokurov-ctrl), the first external contributor to EtlKit. The two
  remaining gaps are tracked in `docs/changelog/TECH-DEBT-XML-Documentation-Coverage.md`.
- New component guides: declarative XML data flows (`EtlKit.Serialization`), `KafkaJsonSource`,
  `RestTransformation`, `AIBatchTransformation`, `RabbitMqTransformation`; new sections for
  `SqlQuery`/`SqlCommandTransformation`, `CrossJoin`, ClickHouse and Adomd connection managers.
- All 16 data flow, control flow and example guides were verified against the current code and
  corrected (class names, method signatures, non-compiling samples inherited from ETLBox docs).
- Kafka docs: `ProducerConfig.MessageTimeoutMs` remarks corrected (librdkafka default of 5 minutes
  applies unless set), `MaxUnconfirmedMessages` documents the ~2x in-flight ceiling.
- `DbConnectionString` base class documented; a `ToString()` divergence between drivers is recorded
  as tech debt.

🔧 Internal

- CI: test service images pinned to fixed tags (ClickHouse 25.8 LTS, PostgreSQL 16,
  MySQL 8.0, Azure SQL Edge 1.0.7, Kafka 3.8.1) and a readiness gate for ClickHouse; `:latest`
  had drifted to a build that crashed on the runners.
- Kafka tests inject their loggers instead of publishing mocks on the process-global
  `ControlFlow.LoggerFactory`, which made parallel test classes fail each other. A
  producer+logger constructor was added to `KafkaTransformation` for that purpose.
- MongoDB tests share one container and helper set; the change stream tests cover resume past an
  `invalidate`.
- Tech debt recorded in `docs/tech-debt/`: multi-targeting (`netstandard2.0;net6.0;net8.0`),
  `Sequence<T>` shadowing `Tasks`/`Execute`, three copies of `ExpandoObjectConverter`, unified
  timeout and cancellation, disposing graph components, aligning `KafkaSource` offset commits with
  the checkpoint model, generic type arguments in XML pipeline notation.

<a name="2.0"></a>

# 2.0.0

⛓️‍💥 Breaking changes

The entire library has been renamed from **EtlBox.Classic** to **EtlKit** to avoid future
package naming collisions with the original ETLBox project. This is a wholesale rename across
NuGet package IDs, .NET root namespaces, project/solution files, and DI registration extension
methods. **Every consumer must update package references, `using` directives, and DI registration
calls.** There is no backward-compatibility shim — code compiled against 1.x will not link
against 2.0.

### NuGet package renames

| Old package ID                  | New package ID                |
| ------------------------------- | ----------------------------- |
| `EtlBox.Classic`                | `EtlKit`                      |
| `EtlBox.Classic.Common`         | `EtlKit.Common`               |
| `EtlBox.Classic.Primitives`     | `EtlKit.Primitives`           |
| `EtlBox.Classic.Json`           | `EtlKit.Json`                 |
| `EtlBox.Classic.Kafka`          | `EtlKit.Kafka`                |
| `EtlBox.Classic.Rest`           | `EtlKit.Rest`                 |
| `EtlBox.Classic.RabbitMq`       | `EtlKit.RabbitMq`             |
| `EtlBox.Classic.ClickHouse`     | `EtlKit.ClickHouse`           |
| `EtlBox.Classic.MongoDB`        | `EtlKit.MongoDB`              |
| `EtlBox.Classic.PostgresStreaming` | `EtlKit.PostgresStreaming` |
| `EtlBox.Classic.Serialization`  | `EtlKit.Serialization`        |
| `EtlBox.Classic.Scripting`      | `EtlKit.Scripting`            |
| `EtlBox.Classic.DynamicLinq`    | `EtlKit.DynamicLinq`          |
| `EtlBox.Classic.AI`            | `EtlKit.AI`                   |
| `EtlBox.Classic.Logging.Database` | `EtlKit.Logging.Database`  |

### Root namespace renames

All `ALE.ETLBox.*` root namespaces have been renamed to `EtlKit.*`. The legacy `ALE.` prefix
is dropped entirely.

| Old root namespace              | New root namespace            |
| ------------------------------- | ----------------------------- |
| `ALE.ETLBox`                    | `EtlKit`                      |
| `ALE.ETLBox.Common`             | `EtlKit.Common`               |
| `ALE.ETLBox.DataFlow`           | `EtlKit.DataFlow`             |
| `ALE.ETLBox.Common.DataFlow`    | `EtlKit.Common.DataFlow`      |
| `ALE.ETLBox.DynamicLinq`        | `EtlKit.DynamicLinq`          |
| `ALE.ETLBox.Serialization`       | `EtlKit.Serialization`         |
| `ALE.ETLBox.Scripting`          | `EtlKit.Scripting`            |

Every `using ALE.ETLBox.…;` directive must be changed to `using EtlKit.…;`.

### DI registration extension method renames

The `IServiceCollection` extension methods that register data flow components have been
renamed to match the new package identity. All `AddEtlBox*` calls must be updated to
`AddEtlKit*`.

| Old method              | New method             |
| ------------------------ | ---------------------- |
| `AddEtlBoxCore()`        | `AddEtlKitCore()`      |
| `AddEtlBoxJson()`        | `AddEtlKitJson()`      |
| `AddEtlBoxKafka()`       | `AddEtlKitKafka()`     |
| `AddEtlBoxRabbitMq()`    | `AddEtlKitRabbitMq()`  |
| `AddEtlBoxRest()`        | `AddEtlKitRest()`      |
| `AddEtlBoxScripting()`   | `AddEtlKitScripting()` |
| `AddEtlBoxAI()`          | `AddEtlKitAI()`        |
| `AddEtlBoxSerialization()` | `AddEtlKitSerialization()` |

### Type renames

- `EtlBoxException` → `EtlKitException` (the generic exception type in `EtlKit.Common`).
- The solution file `ETLBox.sln` has been renamed to `EtlKit.sln`.

### What did NOT change

- Class names for data flow components (`MemorySource`, `DbDestination`, `JsonTransformation`,
  `KafkaSource`, etc.) are **unchanged** — only namespaces and package IDs changed.
- `ETLBoxNotSupportedException` retains its class name (namespace changed from `ALE.ETLBox`
  to `EtlKit`).
- The public API surface of every component is otherwise identical to 1.20.0; this release is
  purely a rename.

### Migration guide

1. Update all `<PackageReference>` entries from `EtlBox.Classic.*` to `EtlKit.*`.
2. Find-and-replace `using ALE.ETLBox` → `using EtlKit` across all `.cs` files.
3. Find-and-replace `EtlBoxException` → `EtlKitException`.
4. Find-and-replace `AddEtlBox` → `AddEtlKit` in DI registration calls.
5. Update solution file references from `ETLBox.sln` to `EtlKit.sln`.

🐛 Bug Fixes

- Fixed (RSSL-11946): `ScriptedRowTransformation` no longer treats Roslyn compilation warnings as a
  compilation failure. Only diagnostics with `Error` severity abort a mapping; warnings are logged
  once per distinct message and the compiled script runs. A mapping that binds a `Newtonsoft.Json`
  type such as `JObject` (which implements `IDynamicMetaObjectProvider`) pulls
  `System.Linq.Expressions` into the script compilation, and because `Newtonsoft.Json` is built
  against version 6.0.0.0 while the host runtime ships a newer one, Roslyn reports CS1701 assembly
  unification warnings. Those warnings previously failed the whole ETL package with
  `ArgumentException: Could not compile script for ...` on .NET 8 and later. Behaviour change: with
  `NullableContextOptions.Disable` a mapping that uses a `string?` annotation now compiles with a
  CS8632 warning instead of being routed to the error output.
- Fixed (RSSL-11885): `EtlKit.Scripting` bumps `Microsoft.CodeAnalysis.CSharp.Scripting` from 4.8.0
  to 4.9.2. The netstandard2.0 binary is compiled against `System.Collections.Immutable 8.0.0.0`
  (elevated transitively by Npgsql's netstandard2.0 dependency group), but MSCA 4.8.0 metadata
  guaranteed only `>= 7.0.0` to consumers; on net6.0+ the Npgsql edge disappears (SCI ships in the
  shared framework), so consumers restored 7.0.0 and the runtime binder failed with
  `FileNotFoundException` inside `ScriptedTransformation`. MSCA 4.9.2 declares
  `System.Collections.Immutable >= 8.0.0` (and `System.Reflection.Metadata >= 8.0.0`) in every
  dependency group, so the requirement now reaches consumers on all target frameworks. See
  `docs/tech-debt/TECH-DEBT-Multi-Targeting.md` for the underlying single-target debt.


<a name="1.20.0"></a>

# 1.20.0

✨ Features

- `KafkaTransformation` now supports optional message keys. `KafkaStringTransformation<TInput>` (and the
  `KafkaTransformation` ExpandoObject variant) expose a new `MessageKeyTemplate` — a Liquid template
  rendered per row from the same input as `MessageTemplate` and used as the Kafka message key. When it is
  not set (null or whitespace) the topic stays keyless (default partitioning), so existing configurations
  are unchanged; when set, every message is produced with a key (a template that renders to an empty string
  produces an explicit empty-string key, which still maps to a partition). Keyed vs keyless is decided once
  by whether the template is set and applies uniformly to the whole topic.
- New generic base `KafkaTransformation<TInput, TKafkaKey, TKafkaValue>` allows non-string Kafka keys
  (resolved per row via `MessageKeyResolver`). The original string-keyed `KafkaTransformation<TInput, TKafkaValue>`
  is retained for backward compatibility.

<a name="1.19.0"></a>

# 1.19.0 (2026-06-13)

✨ Features

- New package `ETLBox.MongoDB`: `MongoChangeStreamSource<TOutput>` tails a MongoDB change stream
  and emits one record per change event. Requires a replica set deployment. Accepts a caller-provided
  `IMongoClient`, an optional aggregation `Pipeline` for server-side filtering, and (for resumable
  processing) a `CheckpointStore` + `CheckpointId`. To checkpoint, surface the change-stream resume
  token on the mapped output so the `CheckpointWriter` can commit it (see below).

- New package `ETLBox.PostgresStreaming`: `PostgresXminTailSource<TOutput>` continuously polls a
  PostgreSQL table using `xmin`-frontier polling
  (`pg_snapshot_xmin(pg_current_snapshot())`). Rows inserted by in-flight transactions are excluded
  from each batch and automatically picked up once their transaction commits. Supports cursor
  pagination via `OrderByColumns`, server-side predicate filtering via `AdditionalWhere`, and
  resumable processing via `CheckpointStore` + `CheckpointId`. To stream UPDATEs (not just INSERTs)
  the cursor column must be re-stamped on every write (e.g. a `bigint` filled by a server-side
  sequence); use a server-side value, not an app-generated one, or concurrent writers can defeat the
  frontier.

- New: at-least-once checkpointing in `ETLBox.Common.DataFlow.Streaming`.
    - `ICheckpointStore<TPosition>` (`where TPosition : IComparable<TPosition>`) persists a typed,
      monotone stream position keyed by `checkpointId` — one stream can be tailed by many independent
      consumers, each with its own checkpoint (the Kafka consumer-group model).
    - `CheckpointWriter<TInput, TPosition>` is a terminal destination placed after the real
      destination; it commits the position (extracted from the record via a `Position` selector) only
      once a record has been durably written downstream, advancing strictly forward. A crash between
      the destination write and the commit replays the record (a duplicate) rather than dropping it —
      at-least-once; consumers must be idempotent. For a co-located destination + checkpoint, call
      `CommitAsync` inside the destination's transaction for effective exactly-once.
    - `DbCheckpointStore<TPosition>` is a ready-made store over an ETLBox `IConnectionManager`
      (configurable table/key/position columns; positions stored natively).
    - The sources are load-only: they load the committed position on start and never commit it
      themselves. Implement `ICheckpointStore<TPosition>` for any backend (Redis, database, file, …).

- New: `DataFlowResources` helper class in `ETLBox.Serialization`. Provides a composable,
  thread-safe implementation of dataflow resource ownership — the `IDataFlow` connection manager
  pool and the `IDataFlowResourceOwner` disposable resource pool. Embed it as a field and delegate
  `GetOrAddConnectionManager` / `GetOrAddResource` to it to avoid re-implementing the
  `ConcurrentDictionary` boilerplate in every `IDataFlow` implementor.

- New: `IDataFlowResourceOwner` — an **optional** capability interface that declares the full
  resource-ownership contract: `GetOrAddConnectionManager(...)` and
  `GetOrAddResource(string key, Func<IDisposable> factory)` (plus the generic
  `DataFlowResourceOwnerExtensions.GetOrAddResource<T>` extension). `GetOrAddConnectionManager` also
  stays on `IDataFlow` for backward compatibility, so a data flow implementing both interfaces
  satisfies them with one method — and the composable `DataFlowResources` helper now implements every
  resource method through this single interface rather than exposing a contract-less public method.
  Exposing `GetOrAddResource` here rather than directly on `IDataFlow` is what keeps disposable-resource
  ownership from binary-breaking existing external `IDataFlow` implementations compiled against earlier
  versions. `DataFlowXmlReader` probes for the capability (`is IDataFlowResourceOwner`) and, when
  present, automatically registers `IDisposable` component properties with the owning flow —
  components with identical XML configuration share a single instance (deduplicated by type +
  content key) and are disposed with the flow. When the flow does **not** implement
  `IDataFlowResourceOwner`, the reader falls back to plain instance creation (no dedup, no
  flow-owned disposal), preserving pre-existing behavior. This applies to both concrete class
  properties (e.g., `MongoClient`) and abstract/interface properties that resolve to an
  `IDisposable` implementation.

- New: `ILifetimeAwareActivator` — an optional `IDataFlowActivator` capability that reports whether
  instances of a type are owned by an external scope (e.g. a DI container). When a disposable
  property resolves to a container-managed service (`ServiceProviderActivator` over a registered
  type), the data flow no longer takes ownership of it — the container's lifetime applies and the
  flow does not dispose it. Instances created fresh by the activator (e.g. `DefaultDataFlowActivator`)
  remain flow-owned and are disposed with the flow.

🐛 Bug Fixes

- Fixed (SUPPORT-56620): `KafkaTransformation` now logs `DeliveryReport` errors through the standard
  ETLBox logger when a Kafka broker reports a delivery failure, so per-message failures surface
  instead of being swallowed by the producer callback.

- Fixed (SUPPORT-56620): `KafkaTransformation.CleanUp` now disposes the underlying producer in a
  `finally` block, so a `Flush` that throws still releases the producer instead of leaking it. The
  experimental `FlushTimeout` property and the "Kafka flush timed out" exception were removed —
  `Flush()` runs with the Confluent driver's default behavior again.

- Fixed (RSSL-11704): `PostgresXminTailSource` now quotes `OrderByColumns` identifiers in the
  generated SQL via `AppendQuotedColumnList`. Mixed-case columns created with quoted identifiers
  (e.g. `"StreamPosition"`) previously failed in `ORDER BY` and tuple-cursor `WHERE` clauses because
  PostgreSQL folds unquoted identifiers to lowercase. `IDataRecord` lookups (`GetOrdinal`) stay
  case-insensitive and continue to use bare names.

🔧 Internal

- `ETLBox.MongoDB` upgrades `MongoDB.Driver` from `2.28.0` to `3.8.0` and retargets from
  `netstandard2.0` to `net6.0`. MongoDB.Driver 3.x dropped `netstandard2.0` support, so consumers of
  `ETLBox.MongoDB` now need `net6.0` or newer; the rest of the ETLBox libraries are unaffected.
- CI: `test_job` migrated from Docker-in-Docker to KubeDock (SYSOPS-1668), Testcontainers Ryuk is
  disabled per-repo (SYSOPS-1667), and `hotfix/*` branches inherit their version from the nearest
  source branch instead of always patching `master`.

<a name="1.19.0"></a>

# 1.19.0 (2026-06-13)

✨ Features

- New package `ETLBox.MongoDB`: `MongoChangeStreamSource<TOutput>` tails a MongoDB change stream
  and emits one record per change event. Requires a replica set deployment. Accepts a caller-provided
  `IMongoClient`, an optional aggregation `Pipeline` for server-side filtering, and (for resumable
  processing) a `CheckpointStore` + `CheckpointId`. To checkpoint, surface the change-stream resume
  token on the mapped output so the `CheckpointWriter` can commit it (see below).

- New package `ETLBox.PostgresStreaming`: `PostgresXminTailSource<TOutput>` continuously polls a
  PostgreSQL table using `xmin`-frontier polling
  (`pg_snapshot_xmin(pg_current_snapshot())`). Rows inserted by in-flight transactions are excluded
  from each batch and automatically picked up once their transaction commits. Supports cursor
  pagination via `OrderByColumns`, server-side predicate filtering via `AdditionalWhere`, and
  resumable processing via `CheckpointStore` + `CheckpointId`. To stream UPDATEs (not just INSERTs)
  the cursor column must be re-stamped on every write (e.g. a `bigint` filled by a server-side
  sequence); use a server-side value, not an app-generated one, or concurrent writers can defeat the
  frontier.

- New: at-least-once checkpointing in `ETLBox.Common.DataFlow.Streaming`.
    - `ICheckpointStore<TPosition>` (`where TPosition : IComparable<TPosition>`) persists a typed,
      monotone stream position keyed by `checkpointId` — one stream can be tailed by many independent
      consumers, each with its own checkpoint (the Kafka consumer-group model).
    - `CheckpointWriter<TInput, TPosition>` is a terminal destination placed after the real
      destination; it commits the position (extracted from the record via a `Position` selector) only
      once a record has been durably written downstream, advancing strictly forward. A crash between
      the destination write and the commit replays the record (a duplicate) rather than dropping it —
      at-least-once; consumers must be idempotent. For a co-located destination + checkpoint, call
      `CommitAsync` inside the destination's transaction for effective exactly-once.
    - `DbCheckpointStore<TPosition>` is a ready-made store over an ETLBox `IConnectionManager`
      (configurable table/key/position columns; positions stored natively).
    - The sources are load-only: they load the committed position on start and never commit it
      themselves. Implement `ICheckpointStore<TPosition>` for any backend (Redis, database, file, …).

- New: `DataFlowResources` helper class in `ETLBox.Serialization`. Provides a composable,
  thread-safe implementation of dataflow resource ownership — the `IDataFlow` connection manager
  pool and the `IDataFlowResourceOwner` disposable resource pool. Embed it as a field and delegate
  `GetOrAddConnectionManager` / `GetOrAddResource` to it to avoid re-implementing the
  `ConcurrentDictionary` boilerplate in every `IDataFlow` implementor.

- New: `IDataFlowResourceOwner` — an **optional** capability interface that declares the full
  resource-ownership contract: `GetOrAddConnectionManager(...)` and
  `GetOrAddResource(string key, Func<IDisposable> factory)` (plus the generic
  `DataFlowResourceOwnerExtensions.GetOrAddResource<T>` extension). `GetOrAddConnectionManager` also
  stays on `IDataFlow` for backward compatibility, so a data flow implementing both interfaces
  satisfies them with one method — and the composable `DataFlowResources` helper now implements every
  resource method through this single interface rather than exposing a contract-less public method.
  Exposing `GetOrAddResource` here rather than directly on `IDataFlow` is what keeps disposable-resource
  ownership from binary-breaking existing external `IDataFlow` implementations compiled against earlier
  versions. `DataFlowXmlReader` probes for the capability (`is IDataFlowResourceOwner`) and, when
  present, automatically registers `IDisposable` component properties with the owning flow —
  components with identical XML configuration share a single instance (deduplicated by type +
  content key) and are disposed with the flow. When the flow does **not** implement
  `IDataFlowResourceOwner`, the reader falls back to plain instance creation (no dedup, no
  flow-owned disposal), preserving pre-existing behavior. This applies to both concrete class
  properties (e.g., `MongoClient`) and abstract/interface properties that resolve to an
  `IDisposable` implementation.

- New: `ILifetimeAwareActivator` — an optional `IDataFlowActivator` capability that reports whether
  instances of a type are owned by an external scope (e.g. a DI container). When a disposable
  property resolves to a container-managed service (`ServiceProviderActivator` over a registered
  type), the data flow no longer takes ownership of it — the container's lifetime applies and the
  flow does not dispose it. Instances created fresh by the activator (e.g. `DefaultDataFlowActivator`)
  remain flow-owned and are disposed with the flow.

🐛 Bug Fixes

- Fixed (SUPPORT-56620): `KafkaTransformation` now logs `DeliveryReport` errors through the standard
  ETLBox logger when a Kafka broker reports a delivery failure, so per-message failures surface
  instead of being swallowed by the producer callback.

- Fixed (SUPPORT-56620): `KafkaTransformation.CleanUp` now disposes the underlying producer in a
  `finally` block, so a `Flush` that throws still releases the producer instead of leaking it. The
  experimental `FlushTimeout` property and the "Kafka flush timed out" exception were removed —
  `Flush()` runs with the Confluent driver's default behavior again.

- Fixed (RSSL-11704): `PostgresXminTailSource` now quotes `OrderByColumns` identifiers in the
  generated SQL via `AppendQuotedColumnList`. Mixed-case columns created with quoted identifiers
  (e.g. `"StreamPosition"`) previously failed in `ORDER BY` and tuple-cursor `WHERE` clauses because
  PostgreSQL folds unquoted identifiers to lowercase. `IDataRecord` lookups (`GetOrdinal`) stay
  case-insensitive and continue to use bare names.

🔧 Internal

- `ETLBox.MongoDB` upgrades `MongoDB.Driver` from `2.28.0` to `3.8.0` and retargets from
  `netstandard2.0` to `net6.0`. MongoDB.Driver 3.x dropped `netstandard2.0` support, so consumers of
  `ETLBox.MongoDB` now need `net6.0` or newer; the rest of the ETLBox libraries are unaffected.
- CI: `test_job` migrated from Docker-in-Docker to KubeDock (SYSOPS-1668), Testcontainers Ryuk is
  disabled per-repo (SYSOPS-1667), and `hotfix/*` branches inherit their version from the nearest
  source branch instead of always patching `master`.

<a name="1.18.0"></a>

# 1.18.0

✨ Features

- New: flat XML sequence syntax for `ETLBox.Serialization` via `Pipeline<TIn, TOut>` and the
  non-generic `Pipeline`. A `<Pipeline>` can now list sources, transformations, and destinations in
  execution order instead of requiring deeply nested `<LinkTo>` elements. Existing nested `<LinkTo>`
  XML remains supported.

  Example:
  ```xml
  <EtlDataFlowStep>
    <MemorySource>
      <LinkTo>
        <Pipeline>
          <JsonTransformation />
          <ScriptedTransformation />
          <MemoryDestination />
        </Pipeline>
      </LinkTo>
    </MemorySource>
  </EtlDataFlowStep>
  ```

- New: `IDataFlowXmlSerializable` and `IDataFlowXmlContext` extension points in
  `ETLBox.Serialization`. Components can now take control of their XML deserialization while still
  creating child objects through the reader's DI-aware factory.

- New: `PassThrough` property on `JsonTransformation`. When `true`, all input fields are copied to
  the output before `Mappings` are applied, allowing mappings to add new fields or override copied
  ones. When `false` (default), only mapped fields are emitted.

- New: `JsonTransformation.ParseNative(string)` and native JSON object conversion. Mappings with
  `Path="$"` now return a native `ExpandoObject` instead of a JSON string, with nested objects,
  arrays, numbers, booleans, dates, and nulls converted to .NET values.

🐛 Bug Fixes

- Fixed: `JsonTransformation` now returns `null` when a JSONPath does not match any token.

- Fixed: `Pipeline` completion handling for XML flows without an external `LinkTo`. Pipeline output
  is drained automatically when needed so execution can complete without hanging.

- Fixed: root-level `<Pipeline>` execution tracking in `DataFlowXmlReader`. A pipeline used as the
  root source is registered for completion tracking even when it contains no external destination.

- Fixed: pipeline step type validation for components that implement more than one
  `IDataFlowLinkTarget<T>` interface, such as batched destinations.

- Fixed: `DataFlowXmlReader` context type resolution now catches expected lookup exceptions when a
  custom XML-serializable component probes for optional child types.

🔧 Internal

- CI package versioning now uses `GitVersion_SemVer` for NuGet packages and a separate assembly
  version with the GitLab pipeline IID.
- Updated `GitVersion.yml` branch rules for `1.18.0` prerelease and hotfix flows.
- Changed the shared C# language version setting from `12` to `latest`.

<a name="1.17.0"></a>

# 1.17.0

✨ Features

- New: `AdditionalImports` property on `ScriptedRowTransformation<TInput, TOutput>`. Accepts a list
  of namespaces to import into every `Mappings` expression — equivalent to `using` directives. For
  example, adding `"System.Text.Json"` allows writing `JsonSerializer.Serialize(…)` instead of the
  fully qualified `System.Text.Json.JsonSerializer.Serialize(…)`.

- Improvement: `AdditionalAssemblyNames` on `ScriptedRowTransformation<TInput, TOutput>` now accepts
  both file paths (e.g. `Files/MyLib.dll`) and runtime assembly names (e.g. `System.Text.Json`).
  Previously only file paths were supported, making it impossible to reference system assemblies
  already loaded in the process.

- New: `NullableContextOptions` property on `ScriptedRowTransformation<TInput, TOutput>` (and the
  non-generic alias `ScriptedTransformation`). Controls the nullable annotation context for
  compiled `Mappings` expressions. Defaults to `NullableContextOptions.Disable` for backward
  compatibility. Set to `NullableContextOptions.Enable` to use nullable annotations such as
  `string?` and the null-conditional operator `?.` inside scripts.

  `TypedScriptBuilder.WithNullableContextOptions(NullableContextOptions)` is also available for
  direct users of the low-level scripting API.

🐛 Bug Fixes

- Fixed: `AdditionalAssemblyNames` was silently ignored when using typed `TInput`/`TOutput` (i.e.
  any non-`ExpandoObject` pair). Additional assemblies were only passed to the script compiler on the
  dynamic path; the typed path omitted the `WithReferences` call, so scripts referencing types from
  external assemblies would fail to compile.

- New: `PassThrough` property on `ScriptedRowTransformation<TInput, TOutput>` (and the non-generic
  alias `ScriptedTransformation`). When `true`, all input fields are copied to the output before
  `Mappings` are applied — fields not listed in `Mappings` are preserved unchanged. `Mappings` can
  still add new fields or override copied ones. When `false` (default), only fields explicitly listed
  in `Mappings` appear in the output.

  Example XML usage (`PassThrough` mode):
  ```xml
  <ScriptedTransformation>
    <PassThrough>true</PassThrough>
    <Mappings>
      <!-- Adds new field FullName; original fields FirstName and LastName are preserved -->
      <FullName>$"{FirstName} {LastName}"</FullName>
      <!-- Overrides existing field Amount -->
      <Amount>Amount * 1.2</Amount>
    </Mappings>
    <LinkTo>
      <MemoryDestination />
    </LinkTo>
  </ScriptedTransformation>
  ```

<a name="1.16.1"></a>

# 1.16.1

🐛 Bug Fixes

- Fixed: `ArgumentOutOfRangeException` during XML deserialization of `DbMerge` when using
  `ServiceProviderActivator`. When `ILogger` was registered in DI, `ServiceProviderActivator`
  resolved `DbMerge` via the `DbMerge(ILogger)` constructor which left `BatchSize = 0`. The subsequent
  `set_TableName` immediately created an internal `DbDestination(batchSize: 0)`, which triggered
  `BatchBlock` creation with `BoundedCapacity = 0 * 3 = 0`, causing the exception.
    - `DataFlowBatchDestination.BatchSize` setter now treats `value <= 0` as "not set" (stores `null`),
      so `InitObjects` uses `DefaultBatchSize = 1000`
    - Same fix applied to `RowBatchTransformation.BatchSize` (same vulnerable pattern)
    - `DbMerge.BatchSize` changed from auto-property to backing-field property initialized to
      `DefaultBatchSize`; setting `BatchSize` after `TableName` now propagates to internal `DestinationTable`

<a name="1.16.0"></a>

# 1.16.0

✨ Features

- New: DI-based activator mode for `DataFlowXmlReader`. Introduced `IDataFlowActivator` abstraction
  with two implementations:
    - `DefaultDataFlowActivator` (wraps existing `Activator.CreateInstance()` behavior)
    - `ServiceProviderActivator` (resolves types via `IServiceProvider`, falling back to
      `ActivatorUtilities.CreateInstance` for unregistered types)
- New: `IServiceCollection` registration extensions for each ETLBox library:
    - `AddEtlBoxCore()` — registers all core sources, transformations, and destinations (open generics
      and non-generic shorthands)
    - `AddEtlBoxJson()`, `AddEtlBoxKafka()`, `AddEtlBoxRabbitMq()`, `AddEtlBoxRest()`,
      `AddEtlBoxScripting()`, `AddEtlBoxAI()`, `AddEtlBoxSerialization()`
- New: `ILogger<T>` constructor overloads added to all data flow steps (sources, transformations,
  destinations) across core and extension libraries. Base class hierarchy (`GenericTask` →
  `DataFlowTask` → intermediate bases) forwards `ILogger` via optional parameter chaining. Enables
  structured logging with proper log category resolution when components are resolved via DI.

🔧 Internal

- Removed `FluentAssertions` dependency from all test projects. All ~208 assertion calls across 9
  files migrated to xUnit `Assert`, unifying on a single assertion style across the solution.
- Refactored `DataFlowActivator` static class into `DefaultDataFlowActivator` implementing
  `IDataFlowActivator`
- `DataFlowXmlReader` now accepts an optional `IDataFlowActivator` to control how types are
  instantiated during XML deserialization
- Added `Microsoft.Extensions.DependencyInjection.Abstractions` dependency to `ETLBox.Common`
  and `ETLBox.Serialization`

<a name="1.15.5"></a>

# 1.15.5

✨ Features

- Refactoring: Moved `DataFlowBatchDestination` from EtlBox.Classic to EtlBox.Classic.Common for
  third-party developers to create batched transformations.

<a name="1.15.4"></a>

# 1.15.4

✨ Features

- Improvement: Add to `DataFlowXmlReader` in `ETLBox.Serialization` library ability to deserialize
  `IDictionary<string,object>` type from `DataFlow` XML.
- Improvement: Changed type of `PromptParameters` setting in `AIBatchTransformation`.
  `PromptParameters` now have `IDictionary<string,object>` type with custom parameters for
  liquid-based Propmpt template to use it in render directly.

<a name="1.15.3"></a>

# 1.15.3

✨ Features

- Improvement: `AIBatchTransformation` now supports `PromptParameters` string setting, that contains
  json dictionary with custom parameters for liquid-based Propmpt template.

<a name="1.15.2"></a>

# 1.15.2

✨ Features

- New library: `ETLBox.AI` to apply AI features to `DataFlow`
- New transformation: `AIBatchTransformation` to post prompt data to a [OpenAI](https://openai.com/)
  API endpoint and get results

<a name="1.13.3"></a>

# 1.13.3

✨ Features

- Improvement: Added `BoundedCapacity` to `DataFlowBatchDestination` options to restrict buffer size
  and max memory consumption

🐛 Bug Fixes

- Fixed a memory leak when connection managers were not owned and not disposed.
- Fixed a bug in `ScriptedRowTransformation` where the dependency injection was not working
  properly.

Other changes

- Moved back from [versionize](https://github.com/versionize/versionize) to scripted version bump in
  CI/CD pipeline

<a name="1.13.1"></a>

## 1.13.1 (2025-03-10)

Other changes

- Version bump and release preparation

<a name="1.13.0"></a>

## 1.13.0 (2025-03-10)

✨ Features

- Enhanced data flow process with connection manager pooling for better resource management
- Improved memory management and connection disposal

🐛 Bug Fixes

- Fixed vulnerabilities in dependencies (RSSL-10261)
- Added proper connection manager disposal to prevent memory leaks

Other changes

- Improved test debugging under .NET 8 SDK
- Updated documentation and TODO items

<a name="1.12.4"></a>

## 1.12.4 (2024-09-30)

Other changes

- Build improvements and dependency updates

<a name="1.12.3"></a>

## 1.12.3 (2024-09-28)

Other changes

- Added script to append GitLab changelog trailer to commits
- CI/CD pipeline improvements

<a name="1.12.2"></a>

## 1.12.2 (2024-09-28)

🐛 Bug Fixes

- Removed duplicating `<Version>` tags from project files

<a name="1.12.1"></a>

## 1.12.1 (2024-09-28)

Other changes

- Updated CI pipeline to handle version bump commits and renamed deploy job

<a name="1.12.0"></a>

## 1.12.0 (2024-09-28)

Other changes

- Added version bump script and updated CI pipeline configuration
- Improved CI/CD automation

<a name="1.11.11"></a>

## 1.11.11 (2024-09-26)

Other changes

- Updated CHANGELOG.md and documentation

<a name="1.11.10"></a>

## 1.11.10 (2024-09-12)

Other changes

- Minor release with internal improvements

<a name="1.11.9"></a>

## 1.11.9 (2024-08-24)

Other changes

- Minor release with internal improvements

<a name="1.11.8"></a>

## 1.11.8 (2024-08-24)

Other changes

- Minor release with internal improvements

<a name="1.11.7"></a>

## 1.11.7 (2024-08-24)

✨ Features

- New transformation: SqlRowTransformation, SqlCommandTransformation to run parametrised SQL
  queries/commands
- New transformation: KafkaTransformation producing to Kafka topics
- New transformation: RabbitMqTransformation publishing to RabbitMq queues
- Improvement: RestTransformation now returns the response body as a string and HTTP code

🐛 Bug Fixes

- DataFlowXmlReader: Fix to allow `<[CDATA[..]]>` in XML data
- DataFlowXmlReader: Added support for floating point properties
- DbRowTransformation: Fixed connection leak
- Updated dependencies with vulnerabilities

Other changes

- Migrated from manual versioning to [versionize](https://github.com/versionize/versionize)
- Update README.md

<a name="1.10.0"></a>

## 1.10.0 (2024-05-16)

✨ Features

- Added cancelation support for long running data flow processes
- New connection type: Added support for [Clickhouse](https://clickhouse.com/docs/) columnar store
- New source: Added [Kafka](https://kafka.apache.org/) topic support as a source
- New transformation: RestTransformation to post data to a REST endpoint and get results
- New transformation: JsonTransformation to evaluate Json path expressions and extract data from
  Json
- New transformation: ScriptedRowTransformation to evaluate C# expressions to transform data

Other changes

- DbTransformation renamed to DbRowTransformation (DbTransformation is kept as `Obsolete`)
- NLog replaced with Microsoft.Extensions.Logging (except when logs are written to DB table, NLog is
  kept as internal implementation)

<a name="1.9.1"></a>

## 1.9.1 (2023-06-18)

✨ Features

- Added DataFlowXmlReader, allowing saving data flow graph configuration as XML
