# Safe checkpoint polling

Safe polling is opt-in. Set `MongoPersistenceOptions.EnableSafeCheckpointPolling = true`
before building the persistence engine, then start the NEventStore poller with
`requireSafePolling: true`. Persist the original checkpoint only after handling
the commit successfully.

The adapter offers this mode on a standalone server using primary reads, the
default or local read concern, acknowledged commit writes, and the built-in
database-querying checkpoint generator. Leave `CheckpointGenerator` unset for
**every writer sharing the collection**. The reader cannot verify how other
processes allocate checkpoints. Drain in-flight writes before switching any
writer from a custom generator. The adapter rejects unsafe configurations and
the recycle-bin bucket rather than silently using legacy reads. Replica sets and
sharded clusters are not qualified by this change.

Each poll reads a bounded window: greater than the saved checkpoint and no
greater than the global tip observed at poll start. With the built-in generator,
concurrent writers that claim the same next checkpoint compete for a unique ID;
the losing writer retries at the new tip. Recycle-bin cleanup must preserve the
checkpoint markers, including during upgrades. Gaps do not block progress.

Do not reuse a polling checkpoint after `Purge`, `Drop`, restoring an older
backup, or recovery that loses writes previously visible to readers. This mode
prevents missed commits caused by concurrent appends on an intact standalone
store; it does not make standalone reads wait for journal durability. It also
cannot recover commits missed by a previous legacy poller.
