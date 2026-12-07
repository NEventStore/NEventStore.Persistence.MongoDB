# Upgrade from 13.0.0 to 14.0.0

Upgrade `NEventStore` to at least 10.3.0 and below 11.0.0. The adapter package name, target frameworks, and MongoDB server and driver requirements carry over from 13.0.0. [Safe polling](safe-polling.md) is new and remains opt-in.

## Commit writes require acknowledgment

Engine construction rejects an unacknowledged result from `GetInsertCommitWriteConcern()` even with safe polling off. Remove a custom unacknowledged override to use the provider defaults, or return an acknowledged write concern. The provider needs the server's duplicate-key response for commit retries and concurrency checks. Stream-head and snapshot write-concern defaults carry over.

## Handle disabled snapshot reads as missing snapshots

With `DisableSnapshotSupport = true`, `GetSnapshot` and `GetSnapshotAsync` return `null` without querying MongoDB, even when a snapshot exists. Replace `NotSupportedException` handling for these reads with the ordinary missing-snapshot path. Enabled reads, snapshot writes, and snapshot candidate enumeration retain their existing behavior.

Given an initialized `IStoreEvents store`, replay after a snapshot when available, or open the full stream when the result is `null`.

```csharp
using System.Threading;
using System.Threading.Tasks;
using NEventStore;

static async Task<IEventStream> OpenForReplayAsync(
    IStoreEvents store, string bucketId, string streamId, CancellationToken cancellationToken)
{
    var snapshot = await store.Advanced.GetSnapshotAsync(
        bucketId, streamId, int.MaxValue, cancellationToken);

    return snapshot is null
        ? await store.OpenStreamAsync(bucketId, streamId, 0, int.MaxValue, cancellationToken)
        : await store.OpenStreamAsync(snapshot, int.MaxValue, cancellationToken);
}
```

Dispose the returned stream after replay. For synchronous consumers, use `GetSnapshot` and the matching `OpenStream` overloads.

## Upgrade recycle-bin readers before resuming cleanup

`MongoPersistenceEngine.EmptyRecycleBin` and `EmptyRecycleBinAsync` compact recycled commits strictly below the greatest stored checkpoint into internal markers. The original identity and payload are removed. The marker reserves its checkpoint against delayed inserts and stays out of adapter read results.

1. Pause scheduled and manual recycle-bin cleanup during the mixed-version rollout.
2. Upgrade every process that reads or cleans the recycle bin and adjust any direct BSON readers or maintenance jobs for the marker format. Older adapter readers cannot interpret markers, and older cleanup can remove them.
3. Resume cleanup only after those upgrades. Once markers exist, keep them intact and keep those operations on 14.0.0 or later.

Existing recycled documents can be compacted by normal cleanup without a separate backfill. `Purge` and `Drop` retain their existing destructive behavior.
