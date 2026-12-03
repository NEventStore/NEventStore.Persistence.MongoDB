# Docker

Docker must be configured to use LCOW in Windows OS.

Run the following scripts to start and stop all the Database engines:

```
DockerComposeUp.ps1
DockerComposeDown.ps1
```

## Docker Environment Variables

NEventStore.MongoDB="mongodb://localhost:50002/NEventStore"

## Replica-set tests

From the repository root, use Docker Compose v2 with Linux containers (Docker
Desktop in Linux-container mode on Windows). This starts the same disposable
three-member MongoDB 7.0.45 replica set that GitHub CI uses. It waits for one
primary and two healthy secondaries. A one-member replica set is not enough for
the election and rollback tests.

```powershell
git submodule update --init --recursive
docker compose -f docker/docker-compose.replica-set.yml up -d --wait --wait-timeout 120
```

The fixture uses the host's loopback ports `27117`, `27118`, and `27119`.
These are separate from the standalone container. If a port is already in use,
stop the conflicting **test** instance before starting the fixture. The tests
deliberately step down primaries and pause replication; **never use this
configuration with application data or an existing replica set**.

Run the full provider suite in PowerShell:

```powershell
[Environment]::SetEnvironmentVariable('NEventStore.MongoDB', 'mongodb://localhost:27117,localhost:27118,localhost:27119/NEventStore?replicaSet=nes118')
[Environment]::SetEnvironmentVariable('NEventStore.MongoDB.TestReplicaSetFailover', '1')
dotnet test ./src/NEventStore.Persistence.MongoDB.Tests/NEventStore.Persistence.MongoDB.Core.Tests.csproj -f net10.0
```

Or on Bash:

```bash
env 'NEventStore.MongoDB=mongodb://localhost:27117,localhost:27118,localhost:27119/NEventStore?replicaSet=nes118' \
    'NEventStore.MongoDB.TestReplicaSetFailover=1' \
    dotnet test ./src/NEventStore.Persistence.MongoDB.Tests/NEventStore.Persistence.MongoDB.Core.Tests.csproj -f net10.0
```

Add `--filter 'TestCategory=ReplicaSetFailover'` to run only the four sync/async
election and rollback tests. Add `-p:MongoDbDriverTestVersion=3.0.0` to test
the minimum supported driver; the default test driver is 3.14.1.

Inspect the logs if startup fails, then remove the disposable environment when done:

```powershell
docker compose -f docker/docker-compose.replica-set.yml logs --tail 200
docker compose -f docker/docker-compose.replica-set.yml down --volumes
[Environment]::SetEnvironmentVariable('NEventStore.MongoDB', $null)
[Environment]::SetEnvironmentVariable('NEventStore.MongoDB.TestReplicaSetFailover', $null)
```
