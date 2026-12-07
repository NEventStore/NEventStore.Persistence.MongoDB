# NEventStore.Persistence.MongoDB

## Unreleased

## 14.0.0

- Updated the minimum `NEventStore` dependency from 10.2.1 to 10.3.0.

- Prevent recycle-bin cleanup from releasing checkpoints that a delayed append could reuse. Standalone MongoDB remains supported. Physical deletion without checkpoint reuse is deferred to [#119](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/119). [#117](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/117)

- Add safe checkpoint polling for standalone and replica-set MongoDB with one opt-in: `MongoPersistenceOptions.EnableSafeCheckpointPolling = true`. During initialization, replica sets get majority reads and journaled majority commit writes when not explicitly configured. Standalone and legacy defaults are unchanged. Explicit overrides are honored; incompatible settings or any explicitly supplied checkpoint generator disable safe polling without changing legacy operations. Polling eligibility is established at initialization; rebuild the engine after changing deployment type or safety settings. [#118](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/118)

### Breaking Changes

See the [14.0.0 migration guide](.agents/skills/neventstore-persistence-mongodb/references/upgrade-14.md) for the rollout order and snapshot replay example.

- The MongoDB engine now rejects an unacknowledged commit write concern at construction, even with safe polling disabled. If a custom `GetInsertCommitWriteConcern()` override returns `WriteConcern.Unacknowledged`, change it to an acknowledged concern so rejected inserts cannot be reported as successful. The default and the concerns for stream heads and snapshots are unchanged. [#118](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/118)
- `EmptyRecycleBin` and `EmptyRecycleBinAsync` now compact eligible recycled commits into three-field checkpoint markers rather than deleting the documents. Markers are internal, contain no original identity or payload, and are not returned by the adapter. The existing strict cutoff is unchanged.
- Pause recycle-bin cleanup during a mixed-version rollout. Upgrade **all** processes that read or clean the recycle bin before running the new cleanup: older readers cannot interpret the marker shape, and older cleanup can delete the markers and reintroduce checkpoint reuse. Once markers exist, do not roll those operations back to an older adapter. Keep markers intact; do not delete them manually. No eager data migration is needed. This change does not alter `Purge` or `Drop` behavior.
- With `DisableSnapshotSupport = true`, `GetSnapshot` and `GetSnapshotAsync` now return `null` instead of throwing `NotSupportedException`. They do not query MongoDB, even if a snapshot exists, so consumers such as NEventStore.Domain can replay the full stream. Code that caught the exception should handle the null result instead. Enabled reads, snapshot writes, and snapshot candidate enumeration are unchanged. [#122](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/122)

## 13.0.0

- Updated NEventStore 10.2.1

- Harden duplicate-write classification using driver error codes/categories and structured key patterns, with a narrowly matched legacy index-message fallback. Preserve checkpoint retries, duplicate commit detection and concurrency handling without matching index names inside user payloads. No stored-schema change; obsolete public constants are removed as noted below. [#92](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/92)

- Run the same acceptance and regression suite with pinned MongoDB.Driver 3.0.0 and 3.14.1 test dependencies in isolated CI jobs on MongoDB 7.0.45, retaining a net10.0/current-driver lane on MongoDB 9.0.4. Verify restored Driver/BSON versions and the packed dependency contract across supported frameworks. Production dependencies and the published `[3.0.0,4.0.0)` range are unchanged; no API, schema or migration change. [#93](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/93)

- Guard recycle-bin checkpoint reads and deletion together in synchronous and asynchronous cleanup. Disposed engines fail before collection access, failed reads never reach deletion, and acquired cursors are disposed. Preserve async cancellation, query shape and the strict checkpoint cutoff. No public API, stored-schema or MongoDB minimum-version change; no data migration required. [#107](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/107)

- Translate MongoDB driver failures from all nine lazy synchronous reads at cursor acquisition and subsequent batches, preserving streaming, cursor disposal, and serializer exception identity. Async reads, public signatures, stored data, CI, and the MongoDB 4.2 minimum are unchanged. [#91](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/91)

- Make exact-ID explain assertions accept MongoDB IDHACK as well as named index plans, while verifying the built-in index, bounded examined work and absence of collection scans. Add plan-layout regression coverage and a forced-scan negative control. Test-only change; no API, schema or MongoDB minimum-version change and no migration required. [#94](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/94)

- Atomically advance snapshot metadata without losing concurrent or delayed commit increments. Older snapshots cannot regress the recorded snapshot revision. Preserve configured write concerns; legacy heads without an unsnapshotted counter use the current head-minus-snapshot value as a fallback. Existing incorrect counters are not repaired. [#90](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/90)

- Keep stream-head revisions monotonic when synchronous or asynchronous commit metadata writes complete out of order, while retaining every write's unsnapshotted event increment and existing snapshot revision. No API/schema breaking changes or migration are required; existing regressed metadata is not backfilled. Snapshot-update races (#90) and deletion/recreation races (#96) remain separate. See [stream-head invariants](docs/Stream-Heads.md). [#89](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/89)

- Fix async checkpoint reads to acquire and dispose cursors through `FindAsync`, preserving cancellation tokens, checkpoint values, duplicate-ID recovery, and recycle-bin cleanup boundaries. No public API or data-format changes; no migration is required. [#88](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/88)

- Update CI and packaging actions to exact stable version tags and use MongoDB 9.0.4 in CI for the startup fix in [SERVER-131779](https://jira.mongodb.org/browse/SERVER-131779). This changes CI database coverage from MongoDB 8 to 9; the library, driver dependency, and supported-target declarations are unchanged. No library breaking changes are introduced by this workflow update.

- Fix recycle-bin identity collisions by assigning each deletion attempt a synthetic stored `StreamId` while preserving `OriginalBucketId` and `OriginalStreamId`; new reads restore the original stream identity, and legacy recycled records remain readable. [#87](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/87)

- Add a nonunique, recycle-only original-stream/revision index for selective synchronous and asynchronous recycle reads; preserve existing unique indexes and legacy lookup support. [#87](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/87)

- Fix initialization races: serialize initialization with a lock and retain success only after all setup completes. A waiting or later caller retries after failure; successful calls remain idempotent. Same-thread recursive initialization fails explicitly. Use `System.Threading.Lock` on .NET 9+ and an object lock on older targets. [#85](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/85)

- Propagate cancellation from async operations, including snapshot writes. Observer reads signal request cancellation through `OnCompletedAsync` with the original token; `OperationCanceledException` while the request token is active is reported through `OnErrorAsync`. Observer reads use `ObserveMongoAsync` to complete successfully outside the guarded operation, retaining the protected virtual `TryMongoAsync` guard and its existing success behavior for derived engines. Terminal callbacks are awaited, and callback outcomes reach the returned task. [#86](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/86)

### Breaking Changes

- **MongoDB 4.2 or later is now required** for aggregation-based snapshot metadata updates. Upgrade MongoDB before upgrading this adapter. No stored-schema migration is needed; MongoDB 4.2 is the feature minimum, not a recommended production release. This change does not repair historical metadata or solve stream lifecycle races. [#90](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/90)

- Removed the unused public constants `MongoCommitIndexes.CheckpointNumberMMApV1` and `MongoCommitIndexes.CheckpointNumberWiredTiger`. Source consumers and reflection-based code referencing these members must be updated. Duplicate-key classification and legacy message support are unchanged. [#92](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/92)

- Async observer reads now use `EnumerateMongoAsync` to translate only cursor acquisition and advancement errors, matching synchronous `EnumerateMongo`. Mongo exceptions from application deserializers, `OnNextAsync`, and cursor disposal reach `OnErrorAsync` unchanged instead of being wrapped as storage failures. Driver errors still retain the original exception as `InnerException`. No public observer signatures change. [#108](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/108)

- Default async observer reads invoke the protected `Task`-returning (non-result) `TryMongoAsync<T>` guard for acquisition and each batch advance, with no observer argument, rather than once around the whole read. The existing result-returning guard overload is not used by these observer reads. Overrides no longer encompass application callbacks or cleanup. Per-batch calls enforce disposed-engine checks like sync enumeration. Cursor disposal remains unconditional and outside translation, like sync `using`; a cleanup failure may replace an earlier error under normal `using` semantics. [#108](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/108)

- Active async observer reads now check engine disposal before every cursor batch advancement, matching synchronous enumeration. After disposal is observed, the owned cursor is disposed and `ObjectDisposedException` is sent once to `OnErrorAsync`, without completion notification; a successful error handler leaves the returned task successful, while a failing handler propagates its exception. Already-disposed invocations still fault directly without observer notification. In-flight acquisition/advancement and callbacks are not canceled, and documents in an already fetched batch can still be delivered. Early observer stop still completes normally. [#109](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/109)

- `EmptyRecycleBin()` and `EmptyRecycleBinAsync(...)` now translate checkpoint-read driver failures to `StorageException` or `StorageUnavailableException` (for `MongoConnectionException`), retaining the original inner exception. Consumers catching raw driver exceptions must handle the persistence exceptions instead. The existing protected virtual guard is still invoked once, but its callback now includes checkpoint acquisition and iteration before deletion. Non-driver exceptions and cancellation retain their identity. [#107](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/107)

- Synchronous reads reuse one cursor `MoveNext` callback per enumeration. Both protected virtual `TryMongo` overloads are still called for cursor acquisition and every batch attempt, including completion. Source and binary APIs are unchanged, but overrides that inspect callback reference identity now observe the same callback within an enumeration. [#91](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/91)

- Synchronous enumeration now reports driver failures as `StorageException` or `StorageUnavailableException` (for `MongoConnectionException`), rather than leaking raw driver exceptions. Consumers that caught driver exceptions from iteration must handle the persistence exceptions instead. Keep the persistence engine alive until enumeration finishes; deferred driver calls now enforce its existing disposed-engine guard. Serializer errors remain unchanged. [#91](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/91)

- New recycled records use the synthetic stored `StreamId`. Older adapter binaries expose that value and cannot find these records by the original stream ID; raw readers that assume stored `StreamId` is original see the same change. Upgrade recycle-bin readers before deleting streams with the new format. Existing recycled records need no backfill. [#87](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/87)

- Non-observer async callers must now handle `OperationCanceledException` (including `TaskCanceledException`) from operations that previously swallowed cancellation or returned success/default values; for example, `AddSnapshotAsync` now propagates cancellation instead of returning `false`. Observer reads invoke `OnCompletedAsync` with the original token only when the request token is canceled; cancellation exceptions with an active request token go to `OnErrorAsync`. Cancellation or failure from a terminal callback propagates after it is awaited, without a second terminal notification. [#86](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/86)

### Migration notes

- For async observer reads, handle application Mongo exceptions directly in `OnErrorAsync`. Set `MongoPersistenceOptions.WrapAsyncApplicationExceptions = true` to select the legacy whole-read guard once per operation, restoring legacy application/cleanup wrapping and protected guard scope. The option is read once per read and does not alter other async operations. Subclasses relying on whole-read timing, retries or interception should opt out or adapt to the new driver-operation scope. Cancellation, early-stop completion and terminal callback failures retain their observer contract. [#108](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/108)

- Keep the engine alive until all synchronous enumerations and async observer reads finish. For shutdown, cancel and await active async reads before disposing the shared engine; disposal is a batch-boundary guard, not immediate cancellation or atomic exclusion of concurrent reads. No data migration is required. [#109](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/109)

- `Initialize()` now creates `GetFrom_RecycleBin_Index` on existing databases. No data backfill or old-index replacement is required, but deployments must budget index build time and disk/I/O costs and retain index-creation permission. Operators can pre-create the documented definition to move build work out of startup. See [recycle-bin rollout and indexing](docs/Recycle-Bin.md#recycle-lookup-index-and-deployment). [#87](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/87)

## 12.1.0

- Added explicit support for net8.0, net9.0, net10.0.
- Updated NEventStore to 10.2.0
- Performance: per-stream read queries require in-memory sort (CheckpointNumber not in index) [#73](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/73)
- Some code cleanup and refactoring.

### Breaking Changes

- Requires updating NEventStore to 10.2.0 or higher

## 12.0.0

- Async methods added to IPersistStreams interfaces [#71](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/71)
- Updated NEventStore to 10.0.0

### Breaking Changes

- `EmptyRecycleBin()` is not called anymore during engine `MongoPersistenceEngine.Initialize()`.

## 11.0.0

- Support: net6.0, netstandard2.1, net472
- Updated MongoDb driver to 3.0.0
- Updated nuget package icon.

### Breaking Changes

- Carefully read the [MongoDB C# Driver 3.0 Migration Guide](https://www.mongodb.com/docs/drivers/csharp/v3.0/upgrade/v3/)
- dropped netstandard2.0 support.
- dropped net461 support.
- Removed Obsolete Extension methods: `ExtensionMethods.ToMongoCommit_original()`, `ExtensionMethods.ToCommit_original()`, `ExtensionMethods.AsDictionary<Tkey, Tvalue>()`, `ExtensionMethods.ToMongoCommitIdQuery()`
- Check your GUID serialization:
  - if it's a new project, you should not have any problem; you'll use the new GUID serialization format.
  - if it's an old project, you should check the GUID serialization format:
    - if you are using the `Standard` format, you should not have any problem.
    - if you are (most likely) using the `CSharpLegacy` format, you should change the GUID serialization format to `CSharpLegacy`:
      ```csharp
      BsonSerializer.RegisterSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
      ```
      or:
      ```csharp
      BsonClassMap.RegisterClassMap<MongoCommit>(cm =>
      {
        cm.AutoMap();
        cm.GetMemberMap(c => c.CommitId).SetSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
      });
      ```
    - To serialize GUIDs in Lists or Dictionary of objects, you should also remember to properly set the Guid representation for the object serializer, with something like:
      ```csharp
      BsonSerializer.RegisterSerializer(new ObjectSerializer(
        BsonSerializer.LookupDiscriminatorConvention(typeof(object)), GuidRepresentation.CSharpLegacy, ObjectSerializer.AllAllowedTypes));
      
      ```
      see README.md for more information.
- class `MongoShapshotFields` renamed to: `MongoSnapshotFields`

## 10.0.1

- Limit MongoDb allowed versions from 2.28.0 to anything less than 3.0.0 (which has many breaking changes to take care of).
- Added NuGet Symbol package generation.

## 10.0.0

- Updated MongoDB drivers to 2.28.0

### Breaking Changes

- MongoDB drivers are now strongly signed, binary compatibility with previous versions is now broken. If you update to this version of NEventStore.Persistence.MongoDB package
  you are forced to use the same version of MongoDB drivers (or setup assembly binding redirects).

## 9.1.2

- Fixed connectionString validation when connecting to a replica set using an already built MongoClient instance.

## 9.1.1

- Target Frameworks supported: netstandard2.0, net462
- Updated MongoDB driver to 2.20.0
- MongoDB initialization changed: MongoPersistenceOptions allows to specify a MongoClient instance to connect to MongoDB;
  due to [MongoDB Connection Guide](https://www.mongodb.com/docs/drivers/csharp/current/fundamentals/connection/connect/#connection-guide)
  and [How Does Connection Pooling Work in the .NET/C# Driver?](https://www.mongodb.com/docs/drivers/csharp/current/faq/#how-does-connection-pooling-work-in-the-.net-c--driver-)
  we should have just one instance of MongoClient per application.
  If we let the deriver to creates its own instance of MongoClient, that instance will be cached.
- Fix: Log exceptions from AddSnapshot [#63](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/63)

## 9.0.1

- Updated NEventStore reference to version 9.0.1
- Added documentation files to NuGet packages (improved intellisense support) [#61](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/61)

## 9.0.0

- Updated NEventStore 9.0.0.
- Added support for net6.0.
- Updated MongoDB driver to 2.14.0.
- Configuration: allow to configure MongoClientSettings to edit driver specific client connection settings [#60](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/60).
- Added a new [BucketId, CheckpointNumber] index to speed up some queries.

### Breaking Change

- Minimum server version is now MongoDB 3.6+ (due to MongoDB C# driver update).

## 8.0.0

- Updated NEventStore to 8.0.0.
- Added support for net5.0, net461.
- Updated MongoDB driver to 2.11.x.

### Breaking Changes

- dropped net45 support.

## 7.0.0

- Updated NEventStore to 7.0.0.
- Updated the Persistence.Engine to implement new IPersistsStreams.GetFromTo(Int64, Int64) and IPersistsStreams.GetFromTo(String, Int64, Int64) interface methods.
- Optimized the query construction to remove edge cases from GetFrom methods (0, Int.MinValue. Int.MaxValue, DateTime.MinValue, DateTime.MaxValue)

## 6.0.0

__Version 6.x is not backwards compatible with version 5.x.__ Updating to NEventStore 6.x without doing some preparation work will result in problems.

Please read all the previous 6.x release notes.

## 6.0.0-rc-0

__Version 6.x is not backwards compatible with version 5.x.__ Updating to NEventStore 6.x without doing some preparation work will result in problems.

### New Features

- .Net Standard 2.0 / .Net Core 2.0 support.

### Breaking Changes

- **Removed Dispatcher and dispatching mechanic**: the Dispatched field in your previous commits is now meaningless, so is the Index associated with it.
- `ConfigurationErrorsException` has been replaced by `ConfigurationException`
- Added support for Id Generation done from client.
- Removed LongCheckpoint.
- Removed ServerSideLoop to generate CheckpointId.

### Manual upgrade operations:

- remove the `Dispatched` field from all your Commits in the Commits collection.
- remove the `Dispatched_Index` index from the Commits collection.

## 5.2.0

- Add support for IPersistStreams.GetFrom(BucketId, CheckpointToken) 
https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/25


## 5.0.1

- Added an unique index "LogicalKey_Index" on BucketId + StreamId + CommitSequence.

  To check the commits collection before updating for duplicates run this aggregation:

      db.Commits.aggregate([
        {$project : { _id: 1, BucketId:1, StreamId:1, CommitSequence:1}},
        {$group : { _id : { BucketId: "$BucketId", StreamId: "$StreamId", Seq :     "$CommitSequence"}, count : {$sum : 1}, checkpoints : {$push : "$_id"}}},
        {$match : {count : {$gt:1}}}
      ])

## 5.0.0.94

- changed the sort on GetFrom to avoid ScanAndOrder in memory on Commits collection
