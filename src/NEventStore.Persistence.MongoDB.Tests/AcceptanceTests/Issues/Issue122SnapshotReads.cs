#if NUNIT
using FluentAssertions;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Serialization;
using NUnit.Framework;

namespace NEventStore.Persistence.MongoDB.Tests.AcceptanceTests.Issues;

public class Issue122SnapshotReads
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Disabled_reads_ignore_existing_snapshots_without_querying_MongoDB(bool useAsync)
    {
        const string bucket = "snapshot-reads";
        const string stream = "order";
        const string collection = "Snapshots";
        string databaseName = $"issue122-{Guid.NewGuid():N}";
        int snapshotReads = 0;
        var settings = MongoClientSettings.FromUrl(new MongoUrl(AcceptanceTestMongoPersistenceFactory.GetConnectionString()));
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.DatabaseNamespace.DatabaseName == databaseName &&
                command.Command.TryGetValue(command.CommandName, out var target) &&
                target.IsString && target.AsString == collection)
            {
                Interlocked.Increment(ref snapshotReads);
            }
        });
        var client = new MongoClient(settings);
        var database = client.GetDatabase(databaseName);
        using var enabled = new MongoPersistenceEngine(database, new DocumentObjectSerializer(), new SeedOptions());
        using var disabled = new MongoPersistenceEngine(database, new DocumentObjectSerializer(),
            new MongoPersistenceOptions { DisableSnapshotSupport = true });
        Task<ISnapshot?> Read(MongoPersistenceEngine engine, int maxRevision) => useAsync
            ? engine.GetSnapshotAsync(bucket, stream, maxRevision)
            : Task.FromResult(engine.GetSnapshot(bucket, stream, maxRevision));

        try
        {
            enabled.Initialize();
            enabled.CommitMany(2, stream, bucket).ToArray();
            enabled.AddSnapshot(new Snapshot(bucket, stream, 1, "earlier")).Should().BeTrue();
            enabled.AddSnapshot(new Snapshot(bucket, stream, 2, "latest")).Should().BeTrue();
            disabled.Initialize();

            // The enabled control proves the documents exist and the command listener observes reads.
            Interlocked.Exchange(ref snapshotReads, 0);
            (await Read(enabled, 2))!.Payload.Should().Be("latest");
            (await Read(enabled, 1))!.Payload.Should().Be("earlier");
            (await Read(enabled, 0)).Should().BeNull();
            Volatile.Read(ref snapshotReads).Should().BeGreaterThan(0);

            Interlocked.Exchange(ref snapshotReads, 0);
            (await Read(disabled, 2)).Should().BeNull();
            Volatile.Read(ref snapshotReads).Should().Be(0);
            (await Read(enabled, 2))!.Payload.Should().Be("latest", "a disabled read must not erase a stored snapshot");
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    private sealed class SeedOptions : MongoPersistenceOptions
    {
        public SeedOptions() => PersistStreamHeadsOnBackgroundThread = false;

        public override MongoCollectionSettings GetStreamSettings()
        {
            var settings = base.GetStreamSettings();
            settings.WriteConcern = WriteConcern.Acknowledged;
            return settings;
        }

        public override MongoCollectionSettings GetSnapshotSettings()
        {
            var settings = base.GetSnapshotSettings();
            settings.WriteConcern = WriteConcern.Acknowledged;
            return settings;
        }
    }
}
#endif
