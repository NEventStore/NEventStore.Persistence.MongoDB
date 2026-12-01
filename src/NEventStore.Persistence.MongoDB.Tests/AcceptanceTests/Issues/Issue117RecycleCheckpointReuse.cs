#if NUNIT
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.MongoDB.Support;
using NEventStore.Serialization;
using NUnit.Framework;

namespace NEventStore.Persistence.MongoDB.Tests.AcceptanceTests.Issues
{
    [TestFixture]
    public class Issue117RecycleCheckpointReuse
    {
        private const string Bucket = "issue117";

        [TestCase(false)]
        [TestCase(true)]
        public async Task Recycle_cleanup_does_not_make_an_in_flight_checkpoint_reusable(bool useAsync)
        {
            _ = new AcceptanceTestMongoPersistenceFactory();
            var options = new MongoPersistenceOptions { DisableSnapshotSupport = true };
            var url = new MongoUrlBuilder(AcceptanceTestMongoPersistenceFactory.GetConnectionString())
            {
                DatabaseName = $"issue117-{Guid.NewGuid():N}"
            };
            var database = options.ConnectToDatabase(url.ToString());
            var collection = database.GetCollection<BsonDocument>("Commits");
            var gate = new PausedGenerator(collection);
            Task<ICommit?>? pending = null;

            try
            {
                using var engine = OpenEngine(database);
                using var delayed = OpenEngine(database, gate);
                (await Append(engine, "seed", useAsync))!.CheckpointToken.Should().Be(1);

                pending = Task.Run(() => Append(delayed, "delayed", useAsync));
                await WaitFor(gate.Entered.Task);
                gate.Entered.Task.Result.Should().Be(2);

                var recycled = (await Append(engine, "recycled", useAsync))!;
                var head = (await Append(engine, "head", useAsync))!;
                recycled.CheckpointToken.Should().Be(2);
                head.CheckpointToken.Should().Be(3);
                (await ReadFrom(engine, 0, useAsync)).Select(commit => commit.CheckpointToken).Should().Equal(1L, 2L, 3L);

                if (useAsync)
                    await engine.DeleteStreamAsync(Bucket, "recycled", CancellationToken.None);
                else
                    engine.DeleteStream(Bucket, "recycled");

                await Empty(engine, useAsync);
                gate.Release.TrySetResult(true);
                await WaitFor(pending);

                (await pending)!.CheckpointToken.Should().Be(4,
                    "cleanup must not let the delayed writer reuse a checkpoint a reader has already passed");
                using var restarted = OpenEngine(database);
                var seen = await ReadFrom(restarted, head.CheckpointToken, useAsync);
                seen.Should().ContainSingle().Which.StreamId.Should().Be("delayed");
                var marker = new BsonDocument
                {
                    { MongoCommitFields.CheckpointNumber, 2L },
                    { MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin },
                    { MongoCommitFields.StreamId, 2L }
                };
                var filter = new BsonDocument(MongoCommitFields.CheckpointNumber, 2L);
                collection.Find(filter).Single().Equals(marker).Should().BeTrue();
                await Empty(restarted, useAsync);
                collection.Find(filter).Single().Equals(marker).Should().BeTrue();
                await AssertRecycleReadersHideMarkers(restarted);
                (await Append(restarted, "after-restart", useAsync))!.CheckpointToken.Should().Be(5);
            }
            finally
            {
                gate.Release.TrySetResult(true);
                try
                {
                    if (pending is { IsCompleted: false }) await WaitFor(pending);
                }
                finally
                {
                    await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
                }
            }
        }

        private static MongoPersistenceEngine OpenEngine(IMongoDatabase database, ICheckpointGenerator? generator = null)
        {
            var engine = new MongoPersistenceEngine(database, new DocumentObjectSerializer(), new MongoPersistenceOptions
            {
                CheckpointGenerator = generator,
                DisableSnapshotSupport = true
            });
            engine.Initialize();
            return engine;
        }

        private static Task<ICommit?> Append(MongoPersistenceEngine engine, string stream, bool useAsync)
        {
            var attempt = stream.BuildAttempt(bucketId: Bucket);
            return useAsync ? engine.CommitAsync(attempt) : Task.FromResult(engine.Commit(attempt));
        }

        private static Task Empty(MongoPersistenceEngine engine, bool useAsync)
        {
            if (useAsync) return engine.EmptyRecycleBinAsync(CancellationToken.None);
            engine.EmptyRecycleBin();
            return Task.CompletedTask;
        }

        private static async Task<IEnumerable<ICommit>> ReadFrom(MongoPersistenceEngine engine, long checkpoint, bool useAsync)
        {
            if (!useAsync) return engine.GetFrom(checkpoint).ToArray();
            var observer = new CommitStreamObserver();
            await engine.GetFromAsync(checkpoint, observer, CancellationToken.None);
            return observer.Commits;
        }

        private static async Task AssertRecycleReadersHideMarkers(MongoPersistenceEngine engine)
        {
            const string bin = MongoSystemBuckets.RecycleBin;
            engine.GetDeletedCommits().Should().BeEmpty();
            engine.GetFrom(bin, 0).Should().BeEmpty();
            engine.GetFromTo(bin, 0L, 3L).Should().BeEmpty();
            engine.GetFrom(bin, "recycled", 0, int.MaxValue).Should().BeEmpty();
#pragma warning disable CS0618
            engine.GetFrom(bin, DateTime.MinValue).Should().BeEmpty();
            engine.GetFromTo(bin, DateTime.MinValue, DateTime.MaxValue).Should().BeEmpty();
#pragma warning restore CS0618

            var observer = new CommitStreamObserver();
            await engine.GetDeletedCommitsAsync(observer, CancellationToken.None);
            await engine.GetFromAsync(bin, 0L, observer, CancellationToken.None);
            await engine.GetFromToAsync(bin, 0L, 3L, observer, CancellationToken.None);
            await engine.GetFromAsync(bin, "recycled", 0, int.MaxValue, observer, CancellationToken.None);
            observer.Commits.Should().BeEmpty();
        }

        private static async Task WaitFor(Task operation)
        {
            if (await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(15))) != operation)
                throw new TimeoutException("The delayed checkpoint operation did not finish in time.");
            await operation;
        }

        private sealed class PausedGenerator(IMongoCollection<BsonDocument> collection)
            : AlwaysQueryDbForNextValueCheckpointGenerator(collection)
        {
            public TaskCompletionSource<long> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override long Next()
            {
                var checkpoint = base.Next();
                if (Entered.TrySetResult(checkpoint)) WaitFor(Release.Task).GetAwaiter().GetResult();
                return checkpoint;
            }

            public override async Task<long> NextAsync(CancellationToken cancellationToken)
            {
                var checkpoint = await base.NextAsync(cancellationToken);
                if (Entered.TrySetResult(checkpoint)) await WaitFor(Release.Task);
                return checkpoint;
            }
        }
    }
}
#endif
