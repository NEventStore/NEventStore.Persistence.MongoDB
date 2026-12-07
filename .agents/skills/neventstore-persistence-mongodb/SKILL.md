---
name: neventstore-persistence-mongodb
description: Configure and use the NEventStore MongoDB persistence adapter, including safe checkpoint polling, snapshot reads, and recycle-bin upgrades.
---

# NEventStore MongoDB persistence

Default to `NEventStore.Persistence.MongoDB` 14.0.0, matching repository tag `14.0.0`. Check the application's installed version before using release-specific APIs.

- [Setup and first commit](references/setup.md) for NuGet dependencies, MongoDB prerequisites, and wireup.
- [Safe checkpoint polling](references/safe-polling.md) for the 14.0.0 opt-in, topology requirements, and a polling example.
- [Upgrade from 13.0.0](references/upgrade-14.md) for commit acknowledgment, disabled snapshot reads, and recycle-bin rollout order.
