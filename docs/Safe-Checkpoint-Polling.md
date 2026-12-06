# Safe checkpoint polling

Use the same opt-in for standalone MongoDB and replica sets:

```csharp
var options = new MongoPersistenceOptions { EnableSafeCheckpointPolling = true };
```

With the public MongoDB wireup, initialize storage before building the store.
This is when the engine discovers the topology and enables safe polling:

```csharp
using var store = Wireup.Init()
    .UsingMongoPersistence(() => connectionString, new DocumentObjectSerializer(), options)
    .InitializeStorageEngine()
    .Build();
```

Pass `store.Advanced` to the NEventStore poller and start it with
`requireSafePolling: true`. Save the commit's original checkpoint only after
handling the commit successfully.

The engine discovers the topology during ordinary index initialization, without
a separate discovery command. It applies defaults to its own `Commits` handle
before constructing the allocator; it does not mutate the caller's options or
shared MongoClient.

The engine checks polling eligibility once, after successful initialization.
A replica-set election does not change it; MongoDB still handles server
selection and reports failed operations. Rebuild the engine if you change the
deployment type (for example, converting a standalone server into a replica
set) or settings that affect the guarantee.

- **Standalone:** Keeps the ordinary primary/default-or-local read settings and
  acknowledged commits. Safe polling doesn't add a journal durability barrier.
- **Replica set with an unsharded `Commits` collection:** Use normal replica-set
  discovery, not `directConnection=true`. With no explicit overrides, commits use
  primary reads, majority read concern and journaled majority writes. Each poll
  uses the same causally consistent session for its tip and commit cursor.
- **Sharded clusters:** Safe polling is not supported. Sharding the `Commits`
  collection itself is tracked separately in [#57](https://github.com/NEventStore/NEventStore.Persistence.MongoDB/issues/57).

Explicit `CommitReadPreference`, `CommitReadConcern` and `CommitWriteConcern`
settings and virtual option overrides take precedence. The engine rejects an
unacknowledged commit write concern at construction, even when safe polling is
off: commit retries and concurrency checks require MongoDB's duplicate-key
response. Other settings that are incompatible with safe polling are honored for
legacy operations but disable safe polling. When explicitly enabled but
unavailable, the engine logs one warning at initialization with the
first incompatible setting. Direct safe reads include that reason in
`NotSupportedException`. The core poller never silently falls back; if it rejects
the capability at startup, check the MongoDB provider's warning. With the opt-in
disabled, defaults remain unchanged.

Read settings can also be inherited from the MongoDB URI. Commit writes are
different: the adapter sets the concern on the `Commits` handle. Use
`CommitWriteConcern` (or its existing virtual override) for options such as a
custom write-concern timeout; URI-level `w`, `journal` and `wtimeoutMS` do not
override it.

Enable the option on every writer sharing `Commits`, unless all writers already
have compatible settings. Leave `CheckpointGenerator` unset on every writer so
the engine builds the allocator from its own commits collection and read
settings. Supplying a generator, even one of the built-in type, disables safe
polling on that engine but does not change legacy operations. The polling engine
cannot verify the settings of other writers. Drain in-flight writes before
switching generators. The recycle bin cannot be polled safely because existing
checkpoints can move into it.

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
