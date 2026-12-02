#if NUNIT
using FluentAssertions;
using global::MongoDB.Bson;
using global::MongoDB.Driver;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.MongoDB.Support;
using NEventStore.Serialization;
using NUnit.Framework;

namespace NEventStore.Persistence.MongoDB.Tests.AcceptanceTests.Issues;

[TestFixture]
public class Issue118SafePolling
{
    private const string Target = "target";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Resuming_after_a_competing_write_delivers_the_delayed_commit(bool useAsync, bool scoped)
    {
        var database = OpenDatabase();
        using var gate = new PausedSerializer();
        Task<ICommit?>? pending = null;
        try
        {
            using var writer = OpenEngine(database, gate);
            using var competitor = OpenEngine(database);
            var reader = (ISafeCheckpointPolling)competitor;
            reader.SupportsSafeCheckpointPolling.Should().BeTrue();
            string? bucket = scoped ? Target : null;

            (await Append(competitor, "seed", Target, useAsync))!.CheckpointToken.Should().Be(1);
            pending = Task.Run(() => Append(writer, "delayed", Target, useAsync));
            gate.Entered.Wait(Timeout).Should().BeTrue();

            // The competing writer claims checkpoint 2 while the first writer is still serializing.
            (await Append(competitor, "other", "other", useAsync))!.CheckpointToken.Should().Be(2);
            (await Append(competitor, "visible", Target, useAsync))!.CheckpointToken.Should().Be(3);
            var first = await Poll(reader, 1, bucket, useAsync);
            first.Should().Equal(scoped ? new long[] { 3 } : new long[] { 2, 3 });

            gate.Release.Set();
            (await pending)!.CheckpointToken.Should().Be(4);
            using var restarted = OpenEngine(database);
            (await Poll((ISafeCheckpointPolling)restarted, first[first.Length - 1], bucket, useAsync)).Should().Equal(4L);
        }
        finally
        {
            gate.Release.Set();
            try { if (pending is not null) await pending; }
            finally { await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName); }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Incrementing_generator_allows_a_late_commit_and_cannot_offer_safe_polling(bool useAsync)
    {
        var database = OpenDatabase();
        using var gate = new PausedSerializer();
        Task<ICommit?>? pending = null;
        try
        {
            var generator = new InMemoryCheckpointGenerator(database.GetCollection<BsonDocument>("Commits"));
            using var engine = OpenEngine(database, gate, generator);
            pending = Task.Run(() => Append(engine, "delayed", Target, useAsync));
            gate.Entered.Wait(Timeout).Should().BeTrue();

            (await Append(engine, "visible", Target, useAsync))!.CheckpointToken.Should().Be(2);
            var firstPoll = engine.GetFrom(0L).Single();
            firstPoll.CheckpointToken.Should().Be(2);
            gate.Release.Set();
            (await pending)!.CheckpointToken.Should().Be(1);
            engine.GetFrom(firstPoll.CheckpointToken).Should().BeEmpty();

            var reader = (ISafeCheckpointPolling)engine;
            reader.SupportsSafeCheckpointPolling.Should().BeFalse();
            Func<Task> read = async () => { await Poll(reader, 0, null, useAsync); };
            await read.Should().ThrowAsync<NotSupportedException>();
        }
        finally
        {
            gate.Release.Set();
            try { if (pending is not null) await pending; }
            finally { await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName); }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Recycled_checkpoint_gaps_do_not_block_progress(bool useAsync)
    {
        var database = OpenDatabase();
        try
        {
            using var engine = OpenEngine(database);
            ICommit seed = (await Append(engine, "seed", Target, useAsync))!;
            ICommit deleted = (await Append(engine, "deleted", Target, useAsync))!;
            ICommit visible = (await Append(engine, "visible", Target, useAsync))!;
            if (useAsync)
            {
                await engine.DeleteStreamAsync(Target, deleted.StreamId, CancellationToken.None);
                await engine.EmptyRecycleBinAsync(CancellationToken.None);
            }
            else
            {
                engine.DeleteStream(Target, deleted.StreamId);
                engine.EmptyRecycleBin();
            }

            var reader = (ISafeCheckpointPolling)engine;
            (await Poll(reader, seed.CheckpointToken, null, useAsync)).Should().Equal(visible.CheckpointToken);
            (await Poll(reader, visible.CheckpointToken, null, useAsync)).Should().BeEmpty();
            Func<Task> readRecycleBin = async () => { await Poll(reader, seed.CheckpointToken, MongoSystemBuckets.RecycleBin, useAsync); };
            await readRecycleBin.Should().ThrowAsync<NotSupportedException>();
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [Test]
    public async Task Safe_polling_is_opt_in_even_with_the_default_generator()
    {
        var database = OpenDatabase();
        try
        {
            using var engine = OpenEngine(database, enableSafePolling: false);
            ((ISafeCheckpointPolling)engine).SupportsSafeCheckpointPolling.Should().BeFalse();
            (await Append(engine, "legacy", Target, false))!.CheckpointToken.Should().Be(1);
            engine.GetFrom(0L).Should().ContainSingle();
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private static IMongoDatabase OpenDatabase()
    {
        _ = new AcceptanceTestMongoPersistenceFactory();
        var url = new MongoUrlBuilder(AcceptanceTestMongoPersistenceFactory.GetConnectionString())
        {
            DatabaseName = $"issue118-{Guid.NewGuid():N}"
        };
        return new MongoPersistenceOptions().ConnectToDatabase(url.ToString());
    }

    private static MongoPersistenceEngine OpenEngine(IMongoDatabase database, IDocumentSerializer? serializer = null,
        ICheckpointGenerator? generator = null, bool enableSafePolling = true)
    {
        MongoPersistenceOptions options = database.Client.Settings.ReplicaSetName is not null
            ? new MajorityCommitOptions()
            : new MongoPersistenceOptions();
        options.DisableSnapshotSupport = true;
        options.CheckpointGenerator = generator;
        options.EnableSafeCheckpointPolling = enableSafePolling;
        var engine = new MongoPersistenceEngine(database, serializer ?? new DocumentObjectSerializer(), options);
        engine.Initialize();
        return engine;
    }

    private static Task<ICommit?> Append(MongoPersistenceEngine engine, string stream, string bucket, bool useAsync)
    {
        var attempt = stream.BuildAttempt(bucketId: bucket);
        return useAsync ? engine.CommitAsync(attempt) : Task.FromResult(engine.Commit(attempt));
    }

    private static async Task<long[]> Poll(ISafeCheckpointPolling reader, long after, string? bucket, bool useAsync)
    {
        if (!useAsync) return reader.ReadForPolling(after, bucket).Select(commit => commit.CheckpointToken).ToArray();

        var checkpoints = new List<long>();
        var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
        {
            checkpoints.Add(commit.CheckpointToken);
            return Task.FromResult(true);
        }, (error, _) => Task.FromException(error));
        await reader.ReadForPollingAsync(after, bucket, observer);
        return checkpoints.ToArray();
    }

    internal sealed class MajorityCommitOptions : MongoPersistenceOptions
    {
        public override MongoCollectionSettings GetCommitSettings()
        {
            var settings = base.GetCommitSettings();
            settings.ReadConcern = ReadConcern.Majority;
            return settings;
        }

        public override WriteConcern GetInsertCommitWriteConcern() => WriteConcern.WMajority.With(journal: true);
    }

    private sealed class PausedSerializer : IDocumentSerializer, IDisposable
    {
        private readonly DocumentObjectSerializer _serializer = new();
        private int _calls;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public object Serialize<T>(T graph) where T : notnull
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.Set();
                if (!Release.Wait(Timeout)) throw new TimeoutException("Test did not release the delayed writer.");
            }
            return _serializer.Serialize(graph);
        }

        public T? Deserialize<T>(object document) => _serializer.Deserialize<T>(document);

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }
}
#endif
