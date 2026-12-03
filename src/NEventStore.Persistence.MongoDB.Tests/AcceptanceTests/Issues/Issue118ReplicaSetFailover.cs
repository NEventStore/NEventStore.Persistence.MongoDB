#if NUNIT
using FluentAssertions;
using global::MongoDB.Bson;
using global::MongoDB.Driver;
using global::MongoDB.Driver.Core.Connections;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Serialization;
using NUnit.Framework;

namespace NEventStore.Persistence.MongoDB.Tests.AcceptanceTests.Issues;

[TestFixture]
[Category("ReplicaSetFailover")]
[NonParallelizable]
public class Issue118ReplicaSetFailover
{
    private static readonly TimeSpan ElectionTimeout = TimeSpan.FromSeconds(45);

    [TestCase(false)]
    [TestCase(true)]
    public async Task Resuming_after_an_election_delivers_every_remaining_commit(bool useAsync)
    {
        var control = OpenTestReplicaSet();
        var database = control.GetDatabase($"issue118-election-{Guid.NewGuid():N}");
        var oldPrimary = await GetPrimary(control);
        var oldAdmin = DirectAdmin(oldPrimary);
        try
        {
            using var engine = OpenEngine(database);
            // More than the default first batch, so the election can interrupt a live cursor.
            for (var i = 1; i <= 105; i++)
                engine.Commit($"stream-{i}".BuildAttempt())!.CheckpointToken.Should().Be(i);

            var seen = new List<long>();
            var reader = (ISafeCheckpointPolling)engine;
            Exception? failure = null;
            try
            {
                if (useAsync)
                {
                    var observer = new LambdaAsyncObserver<ICommit>(async (commit, _) =>
                    {
                        seen.Add(commit.CheckpointToken);
                        if (seen.Count == 1) await ElectSuccessor(control, oldAdmin, oldPrimary);
                        return true;
                    }, (error, _) =>
                    {
                        failure = error;
                        return Task.CompletedTask;
                    });
                    await reader.ReadForPollingAsync(0, null, observer);
                }
                else
                {
                    foreach (var commit in reader.ReadForPolling(0, null))
                    {
                        seen.Add(commit.CheckpointToken);
                        if (seen.Count == 1) await ElectSuccessor(control, oldAdmin, oldPrimary);
                    }
                }
            }
            catch (StorageException error)
            {
                failure = error;
            }

            // Losing the old cursor is allowed; advancing past an unseen commit is not.
            if (failure is not null) failure.Should().BeAssignableTo<StorageException>();
            seen.Should().NotBeEmpty();
            (await GetPrimary(control)).Should().NotBe(oldPrimary);
            using var restarted = OpenEngine(database);
            await Read((ISafeCheckpointPolling)restarted, seen.Last(), useAsync, c => seen.Add(c.CheckpointToken));
            seen.Should().Equal(Enumerable.Range(1, 105).Select(i => (long)i));
        }
        finally
        {
            await Unfreeze(oldAdmin);
            await control.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_local_write_that_rolls_back_does_not_advance_the_safe_checkpoint(bool useAsync)
    {
        var control = OpenTestReplicaSet();
        var database = control.GetDatabase($"issue118-rollback-{Guid.NewGuid():N}");
        // Discover the actual roles, not seed aliases. The preceding test may have just
        // stepped down a primary, which can still be recovering when this case starts.
        BsonDocument[] members = Array.Empty<BsonDocument>();
        await Eventually(async () =>
        {
            var status = await control.GetDatabase("admin")
                .RunCommandAsync<BsonDocument>(new BsonDocument("replSetGetStatus", 1));
            members = status["members"].AsBsonArray.Select(member => member.AsBsonDocument).ToArray();
            return members.Length == 3
                && members.Count(member => member["stateStr"].AsString == "PRIMARY") == 1
                && members.Count(member => member["stateStr"].AsString == "SECONDARY") == 2;
        });
        string oldPrimary = members.Single(member => member["stateStr"].AsString == "PRIMARY")["name"].AsString;
        var secondaries = members.Where(member => member["stateStr"].AsString == "SECONDARY")
            .Select(member => member["name"].AsString).ToArray();

        // These commands are only for the validated disposable loopback fixture.
        var fixturePorts = control.Settings.Servers.Select(seed => seed.Port).ToArray();
        foreach (var endpoint in secondaries.Append(oldPrimary))
            fixturePorts.Any(port => endpoint == $"localhost:{port}" || endpoint == $"127.0.0.1:{port}")
                .Should().BeTrue("the member must belong to the dedicated loopback test fixture");
        var oldAdmin = DirectAdmin(oldPrimary);
        var secondaryAdmins = secondaries.Select(DirectAdmin).ToArray();
        bool inMaintenance = false;
        try
        {
            using var engine = OpenEngine(database);
            using var legacy = OpenEngine(database, safe: false);
            engine.Commit("durable".BuildAttempt())!.CheckpointToken.Should().Be(1);

            foreach (var admin in secondaryAdmins)
                await PauseReplication(admin);

            legacy.Commit("will-roll-back".BuildAttempt())!.CheckpointToken.Should().Be(2);
            legacy.GetFrom(1).Select(c => c.StreamId).Should().Equal("will-roll-back");

            var safeCheckpoints = new List<long>();
            await Read((ISafeCheckpointPolling)engine, 0, useAsync, c => safeCheckpoints.Add(c.CheckpointToken));
            safeCheckpoints.Should().Equal(1L);

            await StepDown(oldAdmin);
            // Keep the former primary from serving as an oplog source while the two members
            // with the shorter history elect a successor and make the replacement durable.
            await SetMaintenance(oldAdmin, true);
            inMaintenance = true;
            // A candidate can win the vote before it is writable. The producer must be
            // unblocked for the elected member to finish draining and accept writes.
            await Eventually(async () =>
            {
                foreach (var admin in secondaryAdmins)
                {
                    var status = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetGetStatus", 1));
                    if (status["myState"].ToInt32() == 1) return true;
                }
                return false;
            });
            foreach (var admin in secondaryAdmins)
                await SetReplicationPause(admin, false);
            await Eventually(async () => await GetPrimary(control) != oldPrimary);

            using var restarted = OpenEngine(database);
            restarted.Commit("replacement".BuildAttempt())!.CheckpointToken.Should().Be(2);
            var received = new List<string>();
            await Read((ISafeCheckpointPolling)restarted, safeCheckpoints.Single(), useAsync, c => received.Add(c.StreamId));
            received.Should().Equal("replacement");

            // The former primary must discard its old history and replicate the replacement.
            await SetMaintenance(oldAdmin, false);
            inMaintenance = false;
            var formerPrimaryCollection = oldAdmin.Client.GetDatabase(database.DatabaseNamespace.DatabaseName)
                .GetCollection<BsonDocument>("Commits").WithReadPreference(ReadPreference.Secondary);
            await Eventually(async () => await formerPrimaryCollection.Find(
                Builders<BsonDocument>.Filter.Eq(MongoCommitFields.StreamId, "replacement")).AnyAsync());
        }
        finally
        {
            foreach (var admin in secondaryAdmins)
                await SetReplicationPause(admin, false);
            if (inMaintenance) await SetMaintenance(oldAdmin, false);
            await Unfreeze(oldAdmin);
            await control.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private static MongoClient OpenTestReplicaSet()
    {
        if (Environment.GetEnvironmentVariable("NEventStore.MongoDB.TestReplicaSetFailover") != "1")
            NUnit.Framework.Assert.Ignore("Requires the dedicated local replica-set test fixture.");
        var uri = AcceptanceTestMongoPersistenceFactory.GetConnectionString();
        var url = MongoUrl.Create(uri);
        if (url.ReplicaSetName != "nes118" || url.Servers.Count() != 3 ||
            url.Servers.Any(s => s.Host != "localhost" && s.Host != "127.0.0.1"))
            throw new InvalidOperationException("Failover tests must use the dedicated three-member loopback replica set nes118.");
        _ = new AcceptanceTestMongoPersistenceFactory();
        var settings = MongoClientSettings.FromConnectionString(uri);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
        settings.SocketTimeout = TimeSpan.FromSeconds(20);
        return new MongoClient(settings);
    }

    private static MongoPersistenceEngine OpenEngine(IMongoDatabase database, bool safe = true)
    {
        MongoPersistenceOptions options = safe
            ? new MongoPersistenceOptions { EnableSafeCheckpointPolling = true }
            : new LocalCommitOptions();
        options.DisableSnapshotSupport = true;
        var engine = new MongoPersistenceEngine(database, new DocumentObjectSerializer(), options);
        engine.Initialize();
        return engine;
    }

    private static async Task Read(ISafeCheckpointPolling reader, long checkpoint, bool useAsync, Action<ICommit> accept)
    {
        if (!useAsync)
        {
            foreach (var commit in reader.ReadForPolling(checkpoint, null)) accept(commit);
            return;
        }

        await reader.ReadForPollingAsync(checkpoint, null, new LambdaAsyncObserver<ICommit>((commit, _) =>
        {
            accept(commit);
            return Task.FromResult(true);
        }, (error, _) => Task.FromException(error)));
    }

    private static IMongoDatabase DirectAdmin(string server) =>
        new MongoClient($"mongodb://{server}/?directConnection=true&serverSelectionTimeoutMS=2000").GetDatabase("admin");

    private static async Task<string> GetPrimary(MongoClient control)
    {
        var reply = await control.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1));
        return reply["primary"].AsString;
    }

    private static async Task ElectSuccessor(MongoClient control, IMongoDatabase oldAdmin, string oldPrimary)
    {
        await StepDown(oldAdmin);
        await Eventually(async () => await GetPrimary(control) != oldPrimary);
    }

    private static async Task StepDown(IMongoDatabase oldAdmin)
    {
        try
        {
            await oldAdmin.RunCommandAsync<BsonDocument>(new BsonDocument { { "replSetStepDown", 60 }, { "force", true } });
        }
        catch (MongoConnectionException)
        {
            // The command can close its own connection; callers verify the successor separately.
        }
    }

    private static async Task PauseReplication(IMongoDatabase admin)
    {
        var result = await SetReplicationPause(admin, true);
        await admin.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "waitForFailPoint", "stopReplProducer" },
            { "timesEntered", result["count"].ToInt64() + 1 },
            { "maxTimeMS", 15000 }
        });
    }

    private static Task<BsonDocument> SetReplicationPause(IMongoDatabase admin, bool pause) =>
        admin.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "configureFailPoint", "stopReplProducer" },
            { "mode", pause ? "alwaysOn" : "off" }
        });

    private static Task<BsonDocument> SetMaintenance(IMongoDatabase admin, bool enabled) =>
        admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetMaintenance", enabled));

    private static async Task Unfreeze(IMongoDatabase admin)
    {
        try
        {
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetFreeze", 0));
        }
        catch (MongoCommandException error) when (error.CodeName == "NotSecondary")
        {
            // Nothing is frozen if the election never happened and this node is still primary.
        }
    }

    private sealed class LocalCommitOptions : MongoPersistenceOptions
    {
        public override WriteConcern GetInsertCommitWriteConcern() => WriteConcern.W1;
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < ElectionTimeout)
        {
            try
            {
                if (await condition()) return;
            }
            catch (MongoException) { }
            catch (TimeoutException) { }
            await Task.Delay(200);
        }
        throw new TimeoutException("The replica set did not reach the expected state.");
    }
}
#endif
