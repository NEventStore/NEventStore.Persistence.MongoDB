# Safe checkpoint polling

Safe polling is opt-in. Configure the adapter for your topology before building
the persistence engine, then start the NEventStore poller with
`requireSafePolling: true`. Persist the original checkpoint only after handling
the commit successfully.

Leave `CheckpointGenerator` unset for **every writer sharing the collection** so
all use the built-in database-querying allocator. The reader cannot verify how
other processes allocate checkpoints. Drain in-flight writes before switching
any writer from a custom generator. The recycle-bin bucket is not a safe
polling scope because recycling moves existing checkpoints into it.

## Supported deployments

- **Standalone:** Set `MongoPersistenceOptions.EnableSafeCheckpointPolling = true`.
  Use primary reads with the default or local read concern and acknowledged commit
  writes. There is no new durability barrier or change to the append path.
- **Replica set with an unsharded `Commits` collection:** Call
  `UseReplicaSetSafePolling()` before building the engine. Connect using normal
  replica-set discovery, not `directConnection=true`. The built-in option enables
  safe polling and defaults commit operations to primary reads, majority read
  concern, and journaled majority writes. Each poll uses one causally consistent
  session for the tip and commit cursor.
- **Sharded clusters:** not qualified for safe polling. Sharding the `Commits`
  collection itself is tracked separately in [#57](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/57).

Use the same replica-set option in **every writer** sharing the collection,
not just in the process running the poller:

```csharp
var options = new MongoPersistenceOptions().UseReplicaSetSafePolling();
```

`CommitReadPreference`, `CommitReadConcern`, and `CommitWriteConcern` can be set
before or after calling the helper. It fills in only unset settings. The adapter
honors the resulting configuration, but refuses safe polling if the effective
settings are incompatible. It never silently falls back to legacy polling.

If you already supply compatible concerns, you can still set
`EnableSafeCheckpointPolling = true` directly. Standalone and legacy defaults
are unchanged unless you select different settings.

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
