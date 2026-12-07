# Poll checkpoints safely

Safe polling is opt-in in adapter 14.0.0. Add the separate `NEventStore.PollingClient` 10.3.0 package from the NEventStore project for the example below. Pass `requireSafePolling: true` when starting either public poller so startup fails if the provider cannot supply safe polling.

```sh
dotnet add package NEventStore.PollingClient --version 10.3.0
```

Use this in place of the ordinary wireup for the polling application. Set `connectionString` as in [setup](setup.md), with the same serializer and GUID configuration as the writers. `after` is the projection's saved checkpoint for `bucketId`, or `0` for a new projection. The example handles one commit and saves its original checkpoint after handling succeeds. Keep the durable checkpoint scoped to the projection and bucket. A failure between handling and saving can redeliver the commit, so make handling idempotent or persist both together.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using NEventStore;
using NEventStore.Persistence.MongoDB;
using NEventStore.PollingClient;
using NEventStore.Serialization;

static async Task<long> PollOneAsync(
    string connectionString,
    string bucketId,
    long after,
    Func<ICommit, CancellationToken, Task> handleAsync,
    Func<long, CancellationToken, Task> saveCheckpointAsync,
    CancellationToken cancellationToken)
{
    using var store = Wireup.Init()
        .UsingMongoPersistence(() => connectionString, new DocumentObjectSerializer(),
            new MongoPersistenceOptions { EnableSafeCheckpointPolling = true })
        .InitializeStorageEngine()
        .Build();

    var delivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var poller = new AsyncPollingClient(store.Advanced, new LambdaAsyncObserver<ICommit>(
        async (commit, ct) =>
        {
            await handleAsync(commit, ct);
            await saveCheckpointAsync(commit.CheckpointToken, ct);
            delivered.TrySetResult(commit.CheckpointToken);
            return false;
        },
        (error, _) =>
        {
            delivered.TrySetException(error);
            return Task.CompletedTask;
        }));

    using var cancellation = cancellationToken.Register(() => delivered.TrySetCanceled());
    poller.Start(bucketId, after, requireSafePolling: true);
    try
    {
        return await delivered.Task;
    }
    finally
    {
        await poller.StopAsync();
    }
}
```

For continuous polling, return `true` after successful handling and saving, and keep the client alive until shutdown. For synchronous polling, use `PollingClient2.StartFromBucket(bucketId, after, requireSafePolling: true)`.

## Deploy and resume

- Use normal topology discovery and an unsharded `Commits` collection. Standalone uses primary reads with default or local read concern and acknowledged commit writes, without an added journal durability barrier. A replica set uses primary reads and defaults to majority read concern and journaled majority commit writes. Sharded deployments and replica-set connections with `directConnection=true` cannot use safe polling.
- Enable the option on every writer sharing `Commits` unless its settings already meet the same requirements. Leave `CheckpointGenerator` unset on every writer. Supplying even a built-in generator disables safe polling on that engine. Drain in-flight writes before switching generators.
- Explicit commit read and write settings take precedence. Incompatible settings disable safe polling, and initialization logs the reason. URI read settings can be inherited. Set commit write settings through `CommitWriteConcern` or `GetInsertCommitWriteConcern()`. The adapter sets commit write concern on the collection, independently of URI write-concern options. Rebuild the engine after changing deployment type or eligibility settings.
- Each poll reads a bounded window after the saved checkpoint up to the tip observed at poll start. Gaps do not block progress. Safe polling excludes the recycle bin. After a failed poll, resume from the last successfully handled and saved checkpoint. Reset or rebuild projection progress if `Purge`, `Drop`, a backup restore, or recovery has removed previously visible history. Switching to safe polling cannot recover commits missed by a previous poller.
