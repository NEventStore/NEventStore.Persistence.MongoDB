# Safe checkpoint polling

Safe polling is opt-in. Set `MongoPersistenceOptions.EnableSafeCheckpointPolling = true`
before building the persistence engine, then start the NEventStore poller with
`requireSafePolling: true`. Persist the original checkpoint only after handling
the commit successfully.

Leave `CheckpointGenerator` unset for **every writer sharing the collection** so
all use the built-in database-querying allocator. The reader cannot verify how
other processes allocate checkpoints. Drain in-flight writes before switching
any writer from a custom generator. The recycle-bin bucket is not a safe
polling scope because recycling moves existing checkpoints into it.

## Supported deployments

- **Standalone:** primary reads with the default or local read concern and
  acknowledged commit writes. There is no new durability barrier or change to
  the append path.
- **Replica set with an unsharded `Commits` collection:** connect using normal
  replica-set discovery, not `directConnection=true`. Use primary reads,
  `ReadConcern.Majority` for `Commits`, and journaled majority commit writes on
  **all writers**. Configure concerns before enabling safe polling. Each poll
  uses the same causally consistent session for the tip and commit cursor.
- **Sharded clusters:** not qualified for safe polling. Sharding the `Commits`
  collection itself is tracked separately in [#57](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/57).

Example options for a replica set (use the same concerns on writer instances):

```csharp
sealed class ReplicaSetCommitOptions : MongoPersistenceOptions
{
    public override MongoCollectionSettings GetCommitSettings()
    {
        var settings = base.GetCommitSettings();
        settings.ReadPreference = ReadPreference.Primary;
        settings.ReadConcern = ReadConcern.Majority;
        return settings;
    }

    public override WriteConcern GetInsertCommitWriteConcern() =>
        WriteConcern.WMajority.With(journal: true);
}
```

Pass the options when wiring up the adapter in application startup:

```csharp
var options = new ReplicaSetCommitOptions { EnableSafeCheckpointPolling = true };
```

Unsupported configurations fail rather than falling back.
Legacy reads and writes keep their existing settings when left unchanged.

Each poll reads a bounded window: greater than the saved checkpoint and no
greater than the global tip observed at poll start. With the built-in generator,
concurrent writers that claim the same next checkpoint compete for a unique ID;
the losing writer retries at the new tip. Recycle-bin cleanup must preserve the
checkpoint markers, including during upgrades. Gaps do not block progress.

Do not reuse a polling checkpoint after `Purge`, `Drop`, restoring an older
backup, or recovery that loses writes previously visible to readers. This mode
does not make standalone reads wait for journal durability or recover commits
missed by a previous legacy poller. During a replica-set election, the old
cursor may fail. Restart from the last successfully handled checkpoint, not
the upper bound captured at the start of the failed poll.
