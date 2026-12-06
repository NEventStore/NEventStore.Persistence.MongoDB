#if NUNIT
using FakeItEasy;
using FluentAssertions;
using global::MongoDB.Bson;
using global::MongoDB.Driver;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.MongoDB.Support;
using NEventStore.PollingClient;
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
            await read.Should().ThrowAsync<NotSupportedException>().WithMessage("*built-in database-querying checkpoint generator*");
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
    public async Task Supplied_database_querying_generator_can_skip_a_delayed_commit_and_cannot_offer_safe_polling(bool useAsync)
    {
        var database = OpenDatabase();
        var otherDatabase = OpenDatabase();
        using var gate = new PausedSerializer();
        Task<ICommit?>? pending = null;
        try
        {
            var otherCommits = otherDatabase.GetCollection<BsonDocument>("Commits");
            await otherCommits.InsertOneAsync(new BsonDocument("_id", 100L));
            var suppliedGenerator = new AlwaysQueryDbForNextValueCheckpointGenerator(otherCommits);
            using var seed = OpenEngine(database);
            using var writer = OpenEngine(database, gate);
            using var engine = OpenEngine(database, generator: suppliedGenerator);

            (await Append(seed, "seed", Target, useAsync))!.CheckpointToken.Should().Be(1);
            pending = Task.Run(() => Append(writer, "delayed", Target, useAsync));
            gate.Entered.Wait(Timeout).Should().BeTrue();

            // The supplied generator picks 101 from the other collection while checkpoint 2 is in flight.
            (await Append(engine, "visible", Target, useAsync))!.CheckpointToken.Should().Be(101);
            long saved = engine.GetFrom(1L).Single().CheckpointToken;
            saved.Should().Be(101);
            gate.Release.Set();
            (await pending)!.CheckpointToken.Should().Be(2);
            engine.GetFrom(saved).Should().BeEmpty();

            var reader = (ISafeCheckpointPolling)engine;
            reader.SupportsSafeCheckpointPolling.Should().BeFalse();
            Func<Task> read = async () => { await Poll(reader, 0, null, useAsync); };
            await read.Should().ThrowAsync<NotSupportedException>().WithMessage("*Leave CheckpointGenerator unset*");
        }
        finally
        {
            gate.Release.Set();
            try { if (pending is not null) await pending; }
            finally
            {
                await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
                await otherDatabase.Client.DropDatabaseAsync(otherDatabase.DatabaseNamespace.DatabaseName);
            }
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

    private static IMongoDatabase OpenDatabase() =>
        new MongoPersistenceOptions().ConnectToDatabase(CreateTestConnectionString());

    private static string CreateTestConnectionString()
    {
        _ = new AcceptanceTestMongoPersistenceFactory();
        var url = new MongoUrlBuilder(AcceptanceTestMongoPersistenceFactory.GetConnectionString())
        {
            DatabaseName = $"issue118-{Guid.NewGuid():N}"
        };
        return url.ToString();
    }

    private static MongoPersistenceEngine OpenEngine(IMongoDatabase database, IDocumentSerializer? serializer = null,
        ICheckpointGenerator? generator = null, bool enableSafePolling = true)
    {
        var options = new MongoPersistenceOptions { DisableSnapshotSupport = true };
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

    [Test]
    public async Task One_opt_in_applies_only_the_defaults_for_the_connected_topology()
    {
        var database = OpenDatabase();
        try
        {
            var options = new MongoPersistenceOptions
            {
                DisableSnapshotSupport = true,
                EnableSafeCheckpointPolling = true
            };
            using var engine = new InspectableEngine(database, options);
            // The connection's URI isn't used to choose the profile; the live topology is.
            engine.Initialize();
            engine.SupportsSafeCheckpointPolling.Should().BeTrue();
            engine.CommitSettings.ReadPreference.Should().Be(ReadPreference.Primary);
            bool replicaSet = database.Client.Settings.ReplicaSetName is not null;
            engine.CommitSettings.ReadConcern.Should().Be(replicaSet ? ReadConcern.Majority : ReadConcern.Default);
            engine.CommitSettings.WriteConcern.Should().Be(replicaSet ? WriteConcern.WMajority.With(journal: true) : WriteConcern.Acknowledged);
            options.CommitReadConcern.Should().BeNull();
            options.CommitWriteConcern.Should().BeNull();

            using var legacy = new InspectableEngine(database, new MongoPersistenceOptions { DisableSnapshotSupport = true });
            legacy.Initialize();
            legacy.SupportsSafeCheckpointPolling.Should().BeFalse();
            legacy.CommitSettings.ReadConcern.Should().Be(ReadConcern.Default);
            legacy.CommitSettings.WriteConcern.Should().Be(WriteConcern.Acknowledged);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [Test]
    public async Task Virtual_commit_option_overrides_are_not_replaced_by_topology_defaults()
    {
        var database = OpenDatabase();
        try
        {
            var options = new ExplicitLegacyCommitOptions { DisableSnapshotSupport = true, EnableSafeCheckpointPolling = true };
            using var engine = new InspectableEngine(database, options);
            engine.Initialize();
            engine.CommitSettings.ReadConcern.Should().Be(ReadConcern.Local);
            engine.CommitSettings.WriteConcern.Should().Be(WriteConcern.Acknowledged);
            engine.SupportsSafeCheckpointPolling.Should().Be(database.Client.Settings.ReplicaSetName is null);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Unacknowledged_commit_writes_are_rejected_before_collection_setup(bool enableSafePolling, bool useOverride)
    {
        MongoPersistenceOptions options = useOverride
            ? new UnacknowledgedCommitOptions()
            : new MongoPersistenceOptions { CommitWriteConcern = WriteConcern.Unacknowledged };
        options.EnableSafeCheckpointPolling = enableSafePolling;
        var database = A.Fake<IMongoDatabase>();

        Action create = () =>
        {
            using var engine = new MongoPersistenceEngine(database, new DocumentObjectSerializer(), options);
        };

        create.Should().Throw<ArgumentException>()
            .WithParameterName(nameof(options))
            .WithMessage("*CommitWriteConcern*GetInsertCommitWriteConcern*");
        Fake.GetCalls(database).Should().BeEmpty();
    }

    [Test]
    public async Task Unsafe_explicit_settings_do_not_change_legacy_reads()
    {
        var database = OpenDatabase();
        try
        {
            var options = new MongoPersistenceOptions
            {
                EnableSafeCheckpointPolling = true,
                DisableSnapshotSupport = true,
                CommitReadPreference = ReadPreference.Nearest,
                CommitReadConcern = ReadConcern.Local,
                CommitWriteConcern = WriteConcern.W1
            };
            using var engine = new InspectableEngine(database, options);
            engine.Initialize();
            engine.CommitSettings.ReadPreference.Should().Be(ReadPreference.Nearest);
            engine.CommitSettings.ReadConcern.Should().Be(ReadConcern.Local);
            engine.CommitSettings.WriteConcern.Should().Be(WriteConcern.W1);

            var reader = (ISafeCheckpointPolling)engine;
            reader.SupportsSafeCheckpointPolling.Should().BeFalse();
            Func<Task> read = async () => { await Poll(reader, 0, null, false); };
            await read.Should().ThrowAsync<NotSupportedException>().WithMessage("*ReadPreference.Primary*");
            engine.GetFrom(0L).Should().BeEmpty();
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [TestCase("w1-journal", false)]
    [TestCase("majority-default-journal", false)]
    [TestCase("majority-no-journal", false)]
    [TestCase("majority-journal", true)]
    public async Task Replica_set_safe_polling_requires_explicit_journaled_majority_writes(
        string concern, bool supportsReplicaSet)
    {
        var database = OpenDatabase();
        try
        {
            bool replicaSet = database.Client.Settings.ReplicaSetName is not null;
            var writeConcern = concern switch
            {
                "w1-journal" => WriteConcern.W1.With(journal: true),
                "majority-default-journal" => WriteConcern.WMajority,
                "majority-no-journal" => WriteConcern.WMajority.With(journal: false),
                "majority-journal" => WriteConcern.WMajority.With(journal: true),
                _ => throw new ArgumentOutOfRangeException(nameof(concern))
            };
            var readConcern = replicaSet ? ReadConcern.Majority : ReadConcern.Local;
            using var engine = new InspectableEngine(database, new MongoPersistenceOptions
            {
                EnableSafeCheckpointPolling = true,
                DisableSnapshotSupport = true,
                CommitReadPreference = ReadPreference.Primary,
                CommitReadConcern = readConcern,
                CommitWriteConcern = writeConcern
            });
            engine.Initialize();
            engine.CommitSettings.ReadPreference.Should().Be(ReadPreference.Primary);
            engine.CommitSettings.ReadConcern.Should().Be(readConcern);
            engine.CommitSettings.WriteConcern.Should().Be(writeConcern);

            var reader = (ISafeCheckpointPolling)engine;
            bool supportsSafePolling = !replicaSet || supportsReplicaSet;
            reader.SupportsSafeCheckpointPolling.Should().Be(supportsSafePolling);

            // A legacy primary/local reader can see an acknowledged w:1 write without
            // racing the secondaries to make it visible to a majority reader.
            using var legacy = OpenEngine(database, enableSafePolling: false);
            var appended = await Append(engine, "legacy-compatible", Target, useAsync: false);
            appended.Should().NotBeNull("acknowledged writes remain available outside the safe read path");
            long checkpoint = appended!.CheckpointToken;
            legacy.GetFrom(0L).Select(c => c.CheckpointToken).Should().Equal(checkpoint);

            foreach (bool useAsync in new[] { false, true })
            {
                if (supportsSafePolling)
                {
                    (await Poll(reader, 0, Target, useAsync)).Should().Equal(checkpoint);
                }
                else
                {
                    Func<Task> read = async () => { await Poll(reader, 0, Target, useAsync); };
                    await read.Should().ThrowAsync<NotSupportedException>()
                        .WithMessage("*journaled majority commit writes*");
                }
            }
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Public_pollers_resume_in_the_same_bucket_through_initialized_wireup(bool useAsync)
    {
        string connectionString = CreateTestConnectionString();
        var database = new MongoPersistenceOptions().ConnectToDatabase(connectionString);
        try
        {
            using (var writer = OpenEngine(database))
            {
                (await Append(writer, "first", Target, useAsync))!.CheckpointToken.Should().Be(1);
                (await Append(writer, "other-bucket", "other", useAsync))!.CheckpointToken.Should().Be(2);
                (await Append(writer, "hidden", Target, useAsync))!.CheckpointToken.Should().Be(3);
                (await Append(writer, "later", Target, useAsync))!.CheckpointToken.Should().Be(4);
            }

            // The test projection persists progress after each successful delivery.
            long saved = await PollOneThroughWireup(connectionString, after: 0, useAsync: useAsync);
            saved.Should().Be(1L);
            (await PollOneThroughWireup(connectionString, saved, useAsync)).Should().Be(4L);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private static async Task<long> PollOneThroughWireup(string connectionString, long after, bool useAsync)
    {
        using var store = Wireup.Init()
            .HookIntoPipelineUsing(new HideStreamHook())
            .UsingMongoPersistence(() => connectionString, new DocumentObjectSerializer(), new MongoPersistenceOptions
            {
                EnableSafeCheckpointPolling = true,
                DisableSnapshotSupport = true
            })
            .InitializeStorageEngine()
            .Build();

        if (useAsync)
        {
            var delivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
            {
                delivered.TrySetResult(commit.CheckpointToken);
                return Task.FromResult(false);
            }, (error, _) =>
            {
                delivered.TrySetException(error);
                return Task.CompletedTask;
            });
            using var client = new AsyncPollingClient(store.Advanced, observer);
            client.Start(Target, after, requireSafePolling: true);
            try
            {
                return await AwaitDelivery(delivered.Task, () => client.LastPollingError);
            }
            finally
            {
                await client.StopAsync();
            }
        }

        var syncDelivery = new TaskCompletionSource<(long Checkpoint, Thread Worker)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var syncClient = new PollingClient2(store.Advanced, commit =>
        {
            syncDelivery.TrySetResult((commit.CheckpointToken, Thread.CurrentThread));
            return PollingClient2.HandlingResult.Stop;
        }, waitInterval: 10000);
        syncClient.StartFromBucket(Target, after, requireSafePolling: true);
        syncClient.PollNow();
        var result = await AwaitDelivery(syncDelivery.Task, () => syncClient.LastPollingError);
        result.Worker.Join(Timeout).Should().BeTrue("the stopped reader must release its cursor before the store is disposed");
        return result.Checkpoint;
    }

    private static async Task<T> AwaitDelivery<T>(Task<T> delivered, Func<string?> getPollingError)
    {
        if (await Task.WhenAny(delivered, Task.Delay(Timeout)) != delivered)
            throw new TimeoutException($"The polling client did not deliver a commit. {getPollingError()}");
        return await delivered;
    }

    private sealed class HideStreamHook : PipelineHookBase
    {
        public override ICommit? SelectCommit(ICommit committed) =>
            committed.StreamId == "hidden" ? null : committed;
    }

    [Test]
    public async Task Repeated_capability_checks_and_rejected_polls_do_not_reinspect_the_collection()
    {
        var database = OpenDatabase();
        try
        {
            using var engine = new InspectableEngine(database, new MongoPersistenceOptions
            {
                DisableSnapshotSupport = true,
                EnableSafeCheckpointPolling = true
            });
            engine.SupportsSafeCheckpointPolling.Should().BeFalse();
            engine.Initialize();
            engine.CommitCollectionAccesses = 0;

            for (var i = 0; i < 3; i++)
                engine.SupportsSafeCheckpointPolling.Should().BeTrue();
            foreach (bool useAsync in new[] { false, true })
            {
                Func<Task> poll = async () => { await Poll(engine, 0, MongoSystemBuckets.RecycleBin, useAsync); };
                await poll.Should().ThrowAsync<NotSupportedException>();
            }

            engine.CommitCollectionAccesses.Should().Be(0);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }

    private sealed class InspectableEngine(IMongoDatabase database, MongoPersistenceOptions options)
        : MongoPersistenceEngine(database, new DocumentObjectSerializer(), options)
    {
        public MongoCollectionSettings CommitSettings => PersistedCommits.Settings;
        public int CommitCollectionAccesses { get; set; }

        protected override IMongoCollection<BsonDocument> PersistedCommits
        {
            get
            {
                CommitCollectionAccesses++;
                return base.PersistedCommits;
            }
        }
    }

    private sealed class ExplicitLegacyCommitOptions : MongoPersistenceOptions
    {
        public override MongoCollectionSettings GetCommitSettings()
        {
            var settings = base.GetCommitSettings();
            settings.ReadConcern = ReadConcern.Local;
            return settings;
        }

        public override WriteConcern GetInsertCommitWriteConcern() => WriteConcern.Acknowledged;
    }

    private sealed class UnacknowledgedCommitOptions : MongoPersistenceOptions
    {
        public override WriteConcern GetInsertCommitWriteConcern() => WriteConcern.Unacknowledged;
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
