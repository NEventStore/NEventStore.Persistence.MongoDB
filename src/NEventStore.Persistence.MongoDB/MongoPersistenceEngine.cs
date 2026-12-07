#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CA2254 // Template should be a static expression

using System.Globalization;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Servers;
using NEventStore.Logging;
using NEventStore.Persistence.MongoDB.Support;
using NEventStore.Serialization;

namespace NEventStore.Persistence.MongoDB
{
    /// <summary>
    /// Represents a persistence engine that uses MongoDB to store commits and snapshots.
    /// </summary>
    public partial class MongoPersistenceEngine : IPersistStreams, ISafeCheckpointPolling
    {
        private static readonly ILogger Logger = LogFactory.BuildLogger(typeof(MongoPersistenceEngine));
        private readonly IDocumentSerializer _serializer;
#if NET9_0_OR_GREATER
        private readonly System.Threading.Lock _initializationLock = new();
#else
        private readonly object _initializationLock = new();
#endif
        private bool _initialized;
        private bool _initializing;
        private readonly MongoPersistenceOptions _options;
        private readonly string _systemBucketName;
        private readonly bool _enableSafeCheckpointPolling;
        private readonly bool _usesDefaultCommitReadConcern;
        private readonly bool _usesDefaultCommitWriteConcern;
        private IMongoCollection<BsonDocument> _persistedCommits;
        private ICheckpointGenerator? _checkpointGenerator;
        private bool _usesEngineCreatedCheckpointGenerator;
        private volatile ClusterType _safePollingTopology = ClusterType.Unknown;
        private string _safePollingUnavailableReason = "The engine has not finished initialization.";
        private static readonly WriteConcern ReplicaSetCommitWriteConcern = WriteConcern.WMajority.With(journal: true);
        private static readonly SortDefinition<BsonDocument> SortByAscendingCheckpointNumber = Builders<BsonDocument>.Sort.Ascending(MongoCommitFields.CheckpointNumber);
        private static readonly SortDefinition<BsonDocument> SortByAscendingStreamRevisionFrom = Builders<BsonDocument>.Sort.Ascending(MongoCommitFields.StreamRevisionFrom);
        private static readonly SortDefinition<BsonDocument> SortByDescendingSnapshotRevision = Builders<BsonDocument>.Sort.Descending(MongoSnapshotFields.FullQualifiedStreamRevision);
        private readonly static UpdateOptions UpsertUpdateOptions = new() { IsUpsert = true };

        /// <summary>
        /// Initializes a new instance of the <see cref="MongoPersistenceEngine"/> class.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="options"/> resolves to an unacknowledged commit write concern.
        /// </exception>
        public MongoPersistenceEngine(
            IMongoDatabase store,
            IDocumentSerializer serializer,
            MongoPersistenceOptions options)
        {
            var db = store ?? throw new ArgumentNullException(nameof(store));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _systemBucketName = options.SystemBucketName;
            _enableSafeCheckpointPolling = options.EnableSafeCheckpointPolling;

            // set config options
            var _commitSettings = _options.GetCommitSettings();
            var _snapshotSettings = _options.GetSnapshotSettings();
            var _streamSettings = _options.GetStreamSettings();
            var _insertCommitWriteConcern = _options.GetInsertCommitWriteConcern();

            // Commit retries and optimistic concurrency need the server's duplicate-key response,
            // even without safe polling. Validate the effective option, including virtual overrides.
            if (!_insertCommitWriteConcern.IsAcknowledged)
            {
                throw new ArgumentException(
                    "Commit writes require acknowledgment. Set CommitWriteConcern or override GetInsertCommitWriteConcern() to use an acknowledged write concern.",
                    nameof(options));
            }

            // Record the source of the settings before the driver fills in inherited defaults.
            // A virtual insert concern is authoritative even when it deliberately returns Acknowledged.
            _usesDefaultCommitReadConcern = _enableSafeCheckpointPolling && _commitSettings.ReadConcern is null;
            _usesDefaultCommitWriteConcern = _enableSafeCheckpointPolling && options.CommitWriteConcern is null
                && ((Func<WriteConcern>)options.GetInsertCommitWriteConcern).Method.DeclaringType == typeof(MongoPersistenceOptions);

            // The thread-safe collection handles are local to this engine, not the shared client.
            _persistedCommits = db.GetCollection<BsonDocument>("Commits", _commitSettings).WithWriteConcern(_insertCommitWriteConcern);
            PersistedStreamHeads = db.GetCollection<BsonDocument>("Streams", _streamSettings);
            PersistedSnapshots = db.GetCollection<BsonDocument>("Snapshots", _snapshotSettings);
        }

        /// <summary>
        /// Gets the collection of commits.
        /// </summary>
        /// <remarks>
        /// The default handle may gain replica-set polling concerns during initialization. A
        /// derived engine that returns a different handle remains responsible for its concerns.
        /// </remarks>
        protected virtual IMongoCollection<BsonDocument> PersistedCommits => _persistedCommits;

        /// <summary>
        /// Gets the collection of stream heads.
        /// </summary>
        protected virtual IMongoCollection<BsonDocument> PersistedStreamHeads { get; }

        /// <summary>
        /// Gets the collection of snapshots.
        /// </summary>
        protected virtual IMongoCollection<BsonDocument> PersistedSnapshots { get; }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        public virtual void Initialize()
        {
            lock (_initializationLock)
            {
                if (_initialized)
                {
                    return;
                }
                if (_initializing)
                {
                    throw new InvalidOperationException("Recursive storage initialization is not supported.");
                }

                _initializing = true;
                try
                {
                    InitializeStorage();
                    var (safePollingTopology, unavailableReason) = EvaluateSafePollingTopology();

                    // An explicit opt-in deserves an actionable startup warning, even when callers
                    // only see a false capability through a wrapper. Legacy operations remain available.
                    if (_enableSafeCheckpointPolling && unavailableReason is not null)
                        MongoPersistenceEngineLogMessages.SafePollingUnavailable(Logger, unavailableReason);

                    _safePollingUnavailableReason = unavailableReason ?? string.Empty;
                    _initialized = true;

                    // Publish the result and diagnostic reason after storage and the allocator are ready.
                    // Pollers can read them without taking the initialization lock or repeating warnings.
                    _safePollingTopology = safePollingTopology;
                }
                finally
                {
                    _initializing = false;
                }
            }
        }

        private void InitializeStorage()
        {
            MongoPersistenceEngineLogMessages.InitializingStorage(Logger);

            TryMongo(() =>
            {
                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys
                            .Ascending(MongoCommitFields.BucketId)
                            .Ascending(MongoCommitFields.CheckpointNumber),
                        new CreateIndexOptions()
                        {
                            Name = MongoCommitIndexes.GetFromCheckpoint,
                            Unique = true
                        }
                    )
                );

                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys
                            .Ascending(MongoCommitFields.BucketId)
                            .Ascending(MongoCommitFields.StreamId)
                            .Ascending(MongoCommitFields.StreamRevisionFrom)
                            .Ascending(MongoCommitFields.StreamRevisionTo),
                        new CreateIndexOptions()
                        {
                            Name = MongoCommitIndexes.GetFrom,
                            Unique = true
                        }
                    )
                );

                // Original identities can repeat across buckets and deletion attempts.
                // Keep the existing unique stored-identity indexes for live and legacy reads.
                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys
                            .Ascending(MongoCommitFields.BucketId)
                            .Ascending(MongoCommitFields.OriginalStreamId)
                            .Ascending(MongoCommitFields.StreamRevisionFrom)
                            .Ascending(MongoCommitFields.StreamRevisionTo),
                        new CreateIndexOptions<BsonDocument>()
                        {
                            Name = MongoCommitIndexes.GetFromRecycleBin,
                            Unique = false,
                            PartialFilterExpression = Builders<BsonDocument>.Filter
                                .Eq(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin)
                        }
                    )
                );

                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys
                            .Ascending(MongoCommitFields.BucketId)
                            .Ascending(MongoCommitFields.StreamId)
                            .Ascending(MongoCommitFields.CommitSequence),
                        new CreateIndexOptions()
                        {
                            Name = MongoCommitIndexes.LogicalKey,
                            Unique = true
                        }
                    )
                );

                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                        Builders<BsonDocument>.IndexKeys
                            .Ascending(MongoCommitFields.CommitStamp),
                        new CreateIndexOptions()
                        {
                            Name = MongoCommitIndexes.CommitStamp,
                            Unique = false
                        }
                    )
                );

                PersistedCommits.Indexes.CreateOne(
                    new CreateIndexModel<BsonDocument>(
                       Builders<BsonDocument>.IndexKeys
                           .Ascending(MongoCommitFields.BucketId)
                           .Ascending(MongoCommitFields.StreamId)
                           .Ascending(MongoCommitFields.CommitId),
                       new CreateIndexOptions()
                       {
                           Name = MongoCommitIndexes.CommitId,
                           Unique = true
                       }
                   )
                );

                if (!_options.DisableSnapshotSupport)
                {
                    PersistedSnapshots.Indexes.CreateOne(
                        new CreateIndexModel<BsonDocument>(
                            Builders<BsonDocument>.IndexKeys
                                .Ascending(MongoSnapshotFields.FullQualifiedBucketId)
                                .Ascending(MongoSnapshotFields.FullQualifiedStreamId)
                                .Descending(MongoSnapshotFields.FullQualifiedStreamRevision),
                            new CreateIndexOptions()
                            {
                                Name = MongoSnapshotIndexes.BucketStreamRevision,
                                Unique = false
                            }
                        )
                    );

                    PersistedStreamHeads.Indexes.CreateOne(
                        new CreateIndexModel<BsonDocument>(
                            Builders<BsonDocument>.IndexKeys
                                .Ascending(MongoStreamHeadFields.Unsnapshotted),
                            new CreateIndexOptions()
                            {
                                Name = MongoStreamIndexes.Unsnapshotted,
                                Unique = false
                            }
                        )
                    );

                    PersistedStreamHeads.Indexes.CreateOne(
                        new CreateIndexModel<BsonDocument>(
                            Builders<BsonDocument>.IndexKeys
                                .Ascending(MongoStreamHeadFields.FullQualifiedBucketId)
                                .Descending(MongoStreamHeadFields.Unsnapshotted),
                            new CreateIndexOptions()
                            {
                                Name = MongoStreamIndexes.BucketUnsnapshotted,
                                Unique = false
                            }
                        )
                    );
                }

                // Index setup has already discovered the topology. Apply defaults before creating
                // the allocator so it and the commit operations use the same collection handle.
                ConfigureSafePollingDefaults();

                var suppliedGenerator = _options.CheckpointGenerator;
                _checkpointGenerator = suppliedGenerator ??
                    new AlwaysQueryDbForNextValueCheckpointGenerator(PersistedCommits);
                _usesEngineCreatedCheckpointGenerator = suppliedGenerator is null;

                // EmptyRecycleBin();
            });
        }

        /// <summary>Applies the replica-set concerns that an opted-in caller has not configured.</summary>
        /// <remarks>
        /// Called under the initialization lock, after the first real MongoDB commands. An extra
        /// discovery round trip is unnecessary, and the same options instance can be used for
        /// standalone and replica-set engines without changing that instance. Only the default
        /// commits handle is replaced; standalone, legacy, and custom handles keep their settings.
        /// </remarks>
        private void ConfigureSafePollingDefaults()
        {
            if (!_enableSafeCheckpointPolling)
                return;

            var commits = PersistedCommits;
            var client = commits.Database.Client;
            if (!ReferenceEquals(commits, _persistedCommits) || client.Settings.DirectConnection == true
                || client.Cluster.Description.Type != ClusterType.ReplicaSet)
                return;

            // MongoDB already defaults to primary reads. Do not mask a different inherited preference
            // or read concern: an incompatible explicit setting must make the polling capability fail.
            if (_usesDefaultCommitReadConcern && commits.Settings.ReadConcern.IsServerDefault)
                commits = commits.WithReadConcern(ReadConcern.Majority);
            if (_usesDefaultCommitWriteConcern)
                commits = commits.WithWriteConcern(ReplicaSetCommitWriteConcern);

            _persistedCommits = commits;
        }

        // A retired checkpoint keeps only _id, the reserved bucket, and a numeric StreamId.
        // StreamId is always a string for real commits and must be unique here to avoid collisions
        // in the existing compound unique indexes. Reuse _id as its value, without adding a flag.
        private static readonly FilterDefinition<BsonDocument> RecycledCommitFilter =
            Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin) &
            Builders<BsonDocument>.Filter.Type(MongoCommitFields.StreamId, BsonType.String);

        private static FilterDefinition<BsonDocument> GetCommitBucketFilter(string bucketId) =>
            bucketId == MongoSystemBuckets.RecycleBin
                ? RecycledCommitFilter
                : Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, bucketId);

        private static UpdateDefinition<BsonDocument> RetireCheckpoint()
        {
            // Replace the document in place. The unique checkpoint is never released, and
            // a whitelist prevents unknown payload or metadata fields from being retained.
            PipelineDefinition<BsonDocument, BsonDocument> pipeline = new[]
            {
                new BsonDocument("$replaceWith", new BsonDocument
                {
                    { MongoCommitFields.CheckpointNumber, "$" + MongoCommitFields.CheckpointNumber },
                    { MongoCommitFields.BucketId, "$" + MongoCommitFields.BucketId },
                    { MongoCommitFields.StreamId, "$" + MongoCommitFields.CheckpointNumber }
                })
            };
            return Builders<BsonDocument>.Update.Pipeline(pipeline);
        }

        private static FilterDefinition<BsonDocument> GetStreamReadFilter(string bucketId, string streamId)
        {
            var filter = Builders<BsonDocument>.Filter;
            var storedIdentity = filter.Eq(MongoCommitFields.StreamId, streamId);
            if (bucketId != MongoSystemBuckets.RecycleBin)
                return storedIdentity;

            return filter.Or(
                filter.Eq(MongoCommitFields.OriginalStreamId, streamId),
                filter.And(filter.Exists(MongoCommitFields.OriginalStreamId, false), storedIdentity));
        }

        /// <inheritdoc/>
        public virtual IEnumerable<ICommit> GetFrom(string bucketId, string streamId, int minRevision, int maxRevision)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsBetween(Logger, streamId, bucketId, minRevision, maxRevision);

            return TryMongo(() =>
            {
                var filters = new List<FilterDefinition<BsonDocument>>()
                {
                    GetCommitBucketFilter(bucketId),
                    GetStreamReadFilter(bucketId, streamId)
                };
                if (minRevision > 0)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Gte(MongoCommitFields.StreamRevisionTo, minRevision)
                        );
                }
                if (maxRevision < int.MaxValue)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Lte(MongoCommitFields.StreamRevisionFrom, maxRevision)
                        );
                }

                var query = Builders<BsonDocument>.Filter.And(filters);

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingStreamRevisionFrom))
                    .Select(mc => mc.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        [Obsolete("DateTime is problematic in distributed systems. Use GetFrom(Int64 checkpointToken) instead. This method will be removed in a later version.")]
        public virtual IEnumerable<ICommit> GetFrom(string bucketId, DateTime startDate)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFrom(Logger, startDate, bucketId);

            return TryMongo(() =>
            {
                var query = GetCommitBucketFilter(bucketId);
                if (startDate != DateTime.MinValue)
                {
                    query = Builders<BsonDocument>.Filter.And(
                        query,
                        Builders<BsonDocument>.Filter.Gte(MongoCommitFields.CommitStamp, startDate)
                    );
                }

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        public bool SupportsSafeCheckpointPolling => _safePollingTopology != ClusterType.Unknown;

        /// <summary>Qualifies the initialized topology and commit settings for safe polling.</summary>
        /// <remarks>
        /// A primary election changes the selected server, not the replica-set strategy. The
        /// driver continues to handle server selection and failures. Rebuild the engine after
        /// changing the actual deployment type or its safety configuration.
        /// </remarks>
        /// <returns>The supported topology, or <see cref="ClusterType.Unknown"/> and the reason it is unavailable.</returns>
        private (ClusterType Topology, string? UnavailableReason) EvaluateSafePollingTopology()
        {
            if (!_enableSafeCheckpointPolling)
                return (ClusterType.Unknown, "EnableSafeCheckpointPolling is false.");

            // Only the engine-created generator is bound to this engine's Commits collection and read settings.
            // A supplied generator can query a different collection even if it is the same concrete type.
            if (!_usesEngineCreatedCheckpointGenerator)
                return (ClusterType.Unknown, "Safe polling requires the built-in database-querying checkpoint generator created by the engine. Leave CheckpointGenerator unset.");

            var settings = PersistedCommits.Settings;
            if (settings.ReadPreference.ReadPreferenceMode != ReadPreferenceMode.Primary)
                return (ClusterType.Unknown, "The Commits collection must use ReadPreference.Primary.");
            if (!settings.WriteConcern.IsAcknowledged)
                return (ClusterType.Unknown, "The Commits collection must use acknowledged writes.");

            var client = PersistedCommits.Database.Client;
            var topology = client.Cluster.Description;
            if (topology.Servers.Count == 1 && topology.Servers[0].Type == ServerType.Standalone)
                return settings.ReadConcern.IsServerDefault || settings.ReadConcern.Level == ReadConcernLevel.Local
                    ? (ClusterType.Standalone, null)
                    : (ClusterType.Unknown, "Standalone safe polling requires the default or local read concern.");

            if (topology.Type != ClusterType.ReplicaSet)
                return (ClusterType.Unknown, $"The detected topology ({topology.Type}) is not supported. Use standalone MongoDB or a replica set.");
            if (client.Settings.DirectConnection == true)
                return (ClusterType.Unknown, "Replica-set safe polling requires replica-set discovery; remove directConnection=true.");
            if (settings.ReadConcern.Level != ReadConcernLevel.Majority)
                return (ClusterType.Unknown, "Replica-set safe polling requires ReadConcern.Majority.");

            // Do not publish a cursor based on a write that can disappear during an ordinary election.
            // An explicit journal requirement avoids relying on the replica set's default for majority writes.
            if (settings.WriteConcern.Journal != true || !Equals(settings.WriteConcern.W, WriteConcern.WMajority.W))
                return (ClusterType.Unknown, "Replica-set safe polling requires journaled majority commit writes (w:majority, j:true).");

            return (ClusterType.ReplicaSet, null);
        }

        /// <inheritdoc/>
        /// <exception cref="NotSupportedException">The configuration or bucket does not support safe polling.</exception>
        public IEnumerable<ICommit> ReadForPolling(long afterCheckpoint, string? bucketId)
        {
            return RequireSafePolling(bucketId) == ClusterType.ReplicaSet
                ? ReadReplicaSetPollingWindow(afterCheckpoint, bucketId)
                : ReadPollingWindow(afterCheckpoint, bucketId, session: null).Select(doc => doc.ToCommit(_serializer));
        }

        /// <summary>Reads one replica-set window in a causally consistent session.</summary>
        /// <param name="afterCheckpoint">The exclusive lower checkpoint bound.</param>
        /// <param name="bucketId">The bucket to poll, or <see langword="null"/> for all active buckets.</param>
        /// <returns>The commits in the polling window.</returns>
        private IEnumerable<ICommit> ReadReplicaSetPollingWindow(long afterCheckpoint, string? bucketId)
        {
            // Keep the session alive until the cursor is disposed. A new primary must not serve a
            // view older than the one used to capture the bound.
            using var session = TryMongo(() => PersistedCommits.Database.Client.StartSession(
                new ClientSessionOptions { CausalConsistency = true }));
            foreach (var doc in ReadPollingWindow(afterCheckpoint, bucketId, session))
                yield return doc.ToCommit(_serializer);
        }

        /// <summary>Streams one bounded polling window using the requested session.</summary>
        /// <param name="afterCheckpoint">The exclusive lower checkpoint bound.</param>
        /// <param name="bucketId">The bucket to poll, or <see langword="null"/> for all active buckets.</param>
        /// <param name="session">The replica-set session, or <see langword="null"/> for a standalone poll.</param>
        /// <returns>The stored documents in the polling window.</returns>
        private IEnumerable<BsonDocument> ReadPollingWindow(long afterCheckpoint, string? bucketId, IClientSessionHandle? session)
        {
            return TryMongo(() =>
            {
                // Freeze the observed tip for this poll; subsequent batches must not extend the window.
                var upperCheckpoint = GetLastCommittedCheckPointNumber(session);
                if (upperCheckpoint <= afterCheckpoint)
                    return Enumerable.Empty<BsonDocument>();

                return EnumerateMongo(FindPollingWindow(afterCheckpoint, upperCheckpoint, bucketId, session));
            });
        }

        /// <summary>Checks the cached polling capability and the bucket supplied for this poll.</summary>
        /// <param name="bucketId">The bucket to poll, or <see langword="null"/> for all active buckets.</param>
        /// <returns>The topology to use for this poll.</returns>
        /// <exception cref="NotSupportedException">Safe polling is not supported or the recycle bin was requested.</exception>
        private ClusterType RequireSafePolling(string? bucketId)
        {
            var topology = _safePollingTopology;
            if (topology == ClusterType.Unknown)
                throw new NotSupportedException($"Safe checkpoint polling is unavailable: {_safePollingUnavailableReason}");

            // Recycling moves existing checkpoints into this bucket, so old IDs can become newly eligible.
            if (bucketId == MongoSystemBuckets.RecycleBin)
                throw new NotSupportedException("The recycle bin does not support safe checkpoint polling.");

            return topology;
        }

        /// <summary>Builds the ordered cursor query for a captured polling window.</summary>
        /// <param name="afterCheckpoint">The exclusive lower checkpoint bound.</param>
        /// <param name="upperCheckpoint">The inclusive checkpoint bound captured at the start of the poll.</param>
        /// <param name="bucketId">The bucket to poll, or <see langword="null"/> for all active buckets.</param>
        /// <param name="session">The replica-set session, or <see langword="null"/> for a standalone poll.</param>
        /// <returns>The sorted find operation for the polling window.</returns>
        private IFindFluent<BsonDocument, BsonDocument> FindPollingWindow(long afterCheckpoint, long upperCheckpoint,
            string? bucketId, IClientSessionHandle? session)
        {
            var query = CreateSafePollingFilter(afterCheckpoint, upperCheckpoint, bucketId);
            return (session is null ? PersistedCommits.Find(query) : PersistedCommits.Find(session, query))
                .Sort(SortByAscendingCheckpointNumber);
        }

        /// <summary>Restricts a poll to active commits in its fixed checkpoint window.</summary>
        /// <param name="afterCheckpoint">The exclusive lower checkpoint bound.</param>
        /// <param name="upperCheckpoint">The inclusive checkpoint bound captured at the start of the poll.</param>
        /// <param name="bucketId">The bucket to poll, or <see langword="null"/> for all active buckets.</param>
        /// <returns>The MongoDB filter for the requested window.</returns>
        private static FilterDefinition<BsonDocument> CreateSafePollingFilter(long afterCheckpoint, long upperCheckpoint, string? bucketId)
        {
            var filter = Builders<BsonDocument>.Filter;
            var scope = bucketId is null
                ? filter.Ne(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin)
                : GetCommitBucketFilter(bucketId);
            return scope & filter.Gt(MongoCommitFields.CheckpointNumber, afterCheckpoint)
                & filter.Lte(MongoCommitFields.CheckpointNumber, upperCheckpoint);
        }

        /// <inheritdoc/>
        public virtual IEnumerable<ICommit> GetFrom(string bucketId, Int64 checkpointToken)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFromBucketAndCheckpoint(Logger, bucketId, checkpointToken);

            return TryMongo(() =>
            {
                var query = GetCommitBucketFilter(bucketId);
                if (checkpointToken > 0)
                {
                    query = Builders<BsonDocument>.Filter.And(
                        query,
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, checkpointToken)
                    );
                }

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        public virtual IEnumerable<ICommit> GetFromTo(string bucketId, long fromCheckpointToken, long toCheckpointToken)
        {
            MongoPersistenceEngineLogMessages.GettingCommitsFromBucketAndFromToCheckpoint(Logger, bucketId, fromCheckpointToken, toCheckpointToken);

            return TryMongo(() =>
            {
                var filters = new List<FilterDefinition<BsonDocument>>()
                {
                    GetCommitBucketFilter(bucketId)
                };
                if (fromCheckpointToken > 0)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, fromCheckpointToken)
                        );
                }
                if (toCheckpointToken < long.MaxValue)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Lte(MongoCommitFields.CheckpointNumber, toCheckpointToken)
                        );
                }

                var query = Builders<BsonDocument>.Filter.And(filters);

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        public virtual IEnumerable<ICommit> GetFrom(Int64 checkpointToken)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFromCheckpoint(Logger, checkpointToken);

            return TryMongo(() =>
            {
                var query = Builders<BsonDocument>.Filter.Ne(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin);
                if (checkpointToken > 0)
                {
                    query = Builders<BsonDocument>.Filter.And(
                        query,
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, checkpointToken)
                    );
                }

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        public virtual IEnumerable<ICommit> GetFromTo(long fromCheckpointToken, long toCheckpointToken)
        {
            MongoPersistenceEngineLogMessages.GettingCommitsFromToCheckpoint(Logger, fromCheckpointToken, toCheckpointToken);

            return TryMongo(() =>
            {
                var filters = new List<FilterDefinition<BsonDocument>>()
                {
                    Builders<BsonDocument>.Filter.Ne(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin)
                };
                if (fromCheckpointToken > 0)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, fromCheckpointToken)
                        );
                }
                if (toCheckpointToken < long.MaxValue)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Lte(MongoCommitFields.CheckpointNumber, toCheckpointToken)
                        );
                }

                var query = Builders<BsonDocument>.Filter.And(filters);

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        [Obsolete("DateTime is problematic in distributed systems. Use GetFromTo(Int64 fromCheckpointToken, Int64 toCheckpointToken) instead. This method will be removed in a later version.")]
        public virtual IEnumerable<ICommit> GetFromTo(string bucketId, DateTime startDate, DateTime endDate)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFromTo(Logger, startDate, endDate);

            return TryMongo(() =>
            {
                var filters = new List<FilterDefinition<BsonDocument>>()
                {
                    GetCommitBucketFilter(bucketId)
                };
                if (startDate > DateTime.MinValue)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Gte(MongoCommitFields.CommitStamp, startDate)
                        );
                }
                if (endDate < DateTime.MaxValue)
                {
                    filters.Add(
                        Builders<BsonDocument>.Filter.Lt(MongoCommitFields.CommitStamp, endDate)
                        );
                }

                var query = Builders<BsonDocument>.Filter.And(filters);

                return EnumerateMongo(PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber))
                    .Select(x => x.ToCommit(_serializer));
            });
        }

        /// <inheritdoc/>
        public virtual ICommit? Commit(CommitAttempt attempt)
        {
            MongoPersistenceEngineLogMessages.AttemptingToCommit(Logger, attempt.Events.Count, attempt.StreamId, attempt.CommitSequence);

            return TryMongo(() =>
            {
                Int64 checkpointId = _checkpointGenerator!.Next();
                var commitDoc = attempt.ToMongoCommit(
                    checkpointId,
                    _serializer
                );

                bool retry = true;
                while (retry)
                {
                    try
                    {
                        // for concurrency / duplicate commit detection safe mode is required
                        PersistedCommits.InsertOne(commitDoc);

                        retry = false;
                        if (!_options.DisableSnapshotSupport)
                        {
                            UpdateStreamHeadInBackgroundThread(attempt.BucketId, attempt.StreamId, attempt.StreamRevision, attempt.Events.Count);
                        }

                        MongoPersistenceEngineLogMessages.CommitPersisted(Logger, attempt.CommitId);
                    }
                    catch (MongoException e)
                    {
                        var duplicate = DuplicateKeyClassifier.Classify(e);
                        if (duplicate == DuplicateKeyKind.None)
                        {
                            MongoPersistenceEngineLogMessages.GenericPersistingError(Logger, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId, e.ToString(), e);
                            throw;
                        }

                        // checkpoint index? 
                        if (duplicate == DuplicateKeyKind.Checkpoint)
                        {
                            MongoPersistenceEngineLogMessages.DuplicatedCheckpointTokenError(Logger, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId, e);
                            _checkpointGenerator.SignalDuplicateId(checkpointId);
                            checkpointId = _checkpointGenerator.Next();
                            commitDoc[MongoCommitFields.CheckpointNumber] = checkpointId;
                        }
                        else
                        {
                            if (_options.ConcurrencyStrategy == ConcurrencyExceptionStrategy.FillHole)
                            {
                                FillHole(attempt, checkpointId);
                            }

                            if (duplicate == DuplicateKeyKind.Commit)
                            {
                                var msg = string.Format(CultureInfo.InvariantCulture, MongoPersistenceEngineLogMessages.DuplicatedCommitErrorTemplate, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId);
                                MongoPersistenceEngineLogMessages.Information(Logger, msg);
                                throw new DuplicateCommitException(msg);
                            }

                            ICommit? savedCommit = null;
                            var bsonSavedCommit = PersistedCommits
                                .FindSync(attempt.ToMongoCommitIdQuery())
                                .FirstOrDefault();
                            if (bsonSavedCommit != null)
                            {
                                savedCommit = bsonSavedCommit.ToCommit(_serializer);
                            }

                            if (savedCommit != null && savedCommit.CommitId == attempt.CommitId)
                            {
                                var msg = string.Format(CultureInfo.InvariantCulture, MongoPersistenceEngineLogMessages.DuplicatedCommitErrorTemplate, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId);
                                MongoPersistenceEngineLogMessages.Information(Logger, msg);
                                throw new DuplicateCommitException(msg);
                            }

                            MongoPersistenceEngineLogMessages.ConcurrencyExceptionError(Logger, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId, e);
                            throw new ConcurrencyException();
                        }
                    }
                }

                return commitDoc.ToCommit(_serializer);
            });
        }

        private void FillHole(CommitAttempt attempt, Int64 checkpointId)
        {
            try
            {
                var holeFillDoc = attempt.ToEmptyCommit(
                   checkpointId,
                   _systemBucketName
                );
                PersistedCommits.InsertOne(holeFillDoc);
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (Exception e)
            {
                MongoPersistenceEngineLogMessages.FillHoleError(Logger, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId, e);
            }
        }

        /// <inheritdoc/>
        public virtual IEnumerable<IStreamHead> GetStreamsToSnapshot(string bucketId, int maxThreshold)
        {
            CheckIfSnapshotEnabled();

            MongoPersistenceEngineLogMessages.GettingStreamsToSnapshot(Logger);

            var result = TryMongo(() =>
            {
                var query = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.FullQualifiedBucketId, bucketId),
                    Builders<BsonDocument>.Filter.Gte(MongoStreamHeadFields.Unsnapshotted, maxThreshold)
                );
                return EnumerateMongo(PersistedStreamHeads
                    .Find(query)
                    .Sort(Builders<BsonDocument>.Sort.Descending(MongoStreamHeadFields.Unsnapshotted)))
                    .Select(x => x.ToStreamHead());
            });
            return result ?? [];
        }

        /// <inheritdoc/>
        public virtual ISnapshot? GetSnapshot(string bucketId, string streamId, int maxRevision)
        {
            // Callers replay from the beginning when there is no snapshot. Ignore stored snapshots
            // when disabled, without accessing MongoDB or changing the snapshot write contract.
            if (_options.DisableSnapshotSupport)
            {
                return null;
            }


            MongoPersistenceEngineLogMessages.GettingRevision(Logger, streamId, maxRevision);

            return TryMongo(() =>
            {
                var query = ExtensionMethods.GetSnapshotQuery(bucketId, streamId, maxRevision);

                return PersistedSnapshots
                    .Find(query)
                    .Sort(SortByDescendingSnapshotRevision)
                    .Limit(1)
                    .FirstOrDefault()
                    ?.ToSnapshot(_serializer);
            });
        }

        private static UpdateDefinition<BsonDocument> CreateSnapshotMetadataUpdate(int snapshotRevision)
        {
            var currentSnapshot = "$" + MongoStreamHeadFields.SnapshotRevision;
            var nextSnapshot = new BsonDocument("$max", new BsonArray { currentSnapshot, snapshotRevision });
            // Subtract only the snapshot advance: commit increments may arrive before or after this update.
            // Recomputing from HeadRevision would count delayed commit metadata twice. Do not clamp negatives.
            // Legacy heads without Unsnapshotted retain the previous head-minus-snapshot fallback.
            var currentCount = new BsonDocument("$ifNull", new BsonArray
            {
                "$" + MongoStreamHeadFields.Unsnapshotted,
                new BsonDocument("$subtract", new BsonArray { "$" + MongoStreamHeadFields.HeadRevision, currentSnapshot })
            });
            var advance = new BsonDocument("$subtract", new BsonArray { nextSnapshot, currentSnapshot });
            PipelineDefinition<BsonDocument, BsonDocument> pipeline = new[]
            {
                new BsonDocument("$set", new BsonDocument
                {
                    { MongoStreamHeadFields.SnapshotRevision, nextSnapshot },
                    { MongoStreamHeadFields.Unsnapshotted, new BsonDocument("$subtract", new BsonArray { currentCount, advance }) }
                })
            };
            return Builders<BsonDocument>.Update.Pipeline(pipeline);
        }

        /// <inheritdoc/>
        public virtual bool AddSnapshot(ISnapshot snapshot)
        {
            CheckIfSnapshotEnabled();

            if (snapshot == null)
            {
                return false;
            }

            MongoPersistenceEngineLogMessages.AddingSnapshot(Logger, snapshot.StreamId, snapshot.BucketId, snapshot.StreamRevision);

            try
            {
                BsonDocument mongoSnapshot = snapshot.ToMongoSnapshot(_serializer);
                var query = Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.Id, mongoSnapshot[MongoSnapshotFields.Id]);
                var update = Builders<BsonDocument>.Update.Set(MongoSnapshotFields.Payload, mongoSnapshot[MongoSnapshotFields.Payload]);

                // Doing an upsert instead of an insert allows us to overwrite an existing snapshot and not get stuck with a
                // stream that needs to be snapshotted because the insert fails and the SnapshotRevision isn't being updated.
                PersistedSnapshots.UpdateOne(query, update, UpsertUpdateOptions);

                // Retain validation of missing/invalid heads, but calculate the update from current server-side values.
                BsonDocument streamHeadId = GetStreamHeadId(snapshot.BucketId, snapshot.StreamId);
                _ = PersistedStreamHeads.Find(Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, streamHeadId))
                    .First()
                    .ToStreamHead();

                PersistedStreamHeads.UpdateOne(
                    Builders<BsonDocument>.Filter
                        .Eq(MongoStreamHeadFields.Id, streamHeadId),
                    CreateSnapshotMetadataUpdate(snapshot.StreamRevision)
                );

                return true;
            }
            catch (Exception e)
            {
                MongoPersistenceEngineLogMessages.AddingSnapshotError(Logger, snapshot.StreamId, snapshot.BucketId, snapshot.StreamRevision, e);
                return false;
            }
        }

        /// <inheritdoc/>
        public virtual void Purge()
        {
            MongoPersistenceEngineLogMessages.PurgingStorage(Logger);
            TryMongo(() =>
            {
                PersistedCommits.DeleteMany(Builders<BsonDocument>.Filter.Empty);
                PersistedStreamHeads.DeleteMany(Builders<BsonDocument>.Filter.Empty);
                PersistedSnapshots.DeleteMany(Builders<BsonDocument>.Filter.Empty);
            });
        }

        /// <inheritdoc/>
        public void Purge(string bucketId)
        {
            MongoPersistenceEngineLogMessages.PurgingBucket(Logger, bucketId);
            TryMongo(() =>
            {
                PersistedStreamHeads.DeleteMany(Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.FullQualifiedBucketId, bucketId));
                PersistedSnapshots.DeleteMany(Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedBucketId, bucketId));
                PersistedCommits.DeleteMany(Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, bucketId));
            });
        }

        /// <inheritdoc/>
        public void Drop()
        {
            Purge();
        }

        /// <inheritdoc/>
        public void DeleteStream(string bucketId, string streamId)
        {
            MongoPersistenceEngineLogMessages.DeletingStream(Logger, streamId, bucketId);

            TryMongo(() =>
            {
                // Recycle acknowledged commits before removing reconstructible metadata.
                // UpdateMany is not atomic across documents; partial failures still require retry.
                PersistedCommits.UpdateMany(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, bucketId),
                        Builders<BsonDocument>.Filter.Eq(MongoCommitFields.StreamId, streamId)
                    ),
                    Builders<BsonDocument>.Update
                        .Set(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin)
                        .Set(MongoCommitFields.OriginalBucketId, bucketId)
                        .Set(MongoCommitFields.OriginalStreamId, streamId)
                        .Set(MongoCommitFields.StreamId, Guid.NewGuid().ToString("N"))
                );

                PersistedStreamHeads.DeleteOne(
                    Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, new BsonDocument{
                        {MongoStreamHeadFields.BucketId, bucketId},
                        {MongoStreamHeadFields.StreamId, streamId}
                    })
                );

                PersistedSnapshots.DeleteMany(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedBucketId, bucketId),
                        Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedStreamId, streamId)
                    )
                );
            });
        }

        /// <inheritdoc/>
        public bool IsDisposed { get; private set; }

        /// <inheritdoc/>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || IsDisposed)
            {
                return;
            }

            MongoPersistenceEngineLogMessages.ShuttingDownPersistence(Logger);
            IsDisposed = true;
        }

        private void UpdateStreamHeadInBackgroundThread(string bucketId, string streamId, int streamRevision, int eventsCount)
        {
            StartBackgroundThread(() =>
            {
                try
                {
                    BsonDocument streamHeadId = GetStreamHeadId(bucketId, streamId);
                    PersistedStreamHeads.UpdateOne(
                        Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, streamHeadId),
                        Builders<BsonDocument>.Update
                            // Completion order can differ from commit order; every write still adds its events.
                            .Max(MongoStreamHeadFields.HeadRevision, streamRevision)
                            .Inc(MongoStreamHeadFields.SnapshotRevision, 0)
                            .Inc(MongoStreamHeadFields.Unsnapshotted, eventsCount),
                        UpsertUpdateOptions
                    );
                }
                catch (OutOfMemoryException ex)
                {
                    MongoPersistenceEngineLogMessages.OutOfMemoryException(Logger, ex);
                    throw;
                }
                catch (Exception ex)
                {
                    //It is safe to ignore transient exception updating stream head.
                    MongoPersistenceEngineLogMessages.IgnoredStreamHeadUpsertException(Logger, bucketId, streamId, ex);
                }
            });
        }

        private IEnumerable<BsonDocument> EnumerateMongo(IAsyncCursorSource<BsonDocument> source)
        {
            // Keep only driver work inside TryMongo. Callers project documents outside
            // this iterator so serializer errors retain their original exception types.
            using var cursor = TryMongo(() => source.ToCursor());
            Func<bool> moveNext = () => cursor.MoveNext();
            while (TryMongo(moveNext))
            {
                foreach (var document in cursor.Current)
                    yield return document;
            }
        }

        /// <summary>
        /// Executes the callback within a try/catch block to handle exceptions.
        /// </summary>
        protected virtual T TryMongo<T>(Func<T> callback)
        {
            T? results = default;
#pragma warning disable RCS1021 // Simplify lambda expression.
            TryMongo(() => { results = callback(); }); // do not remove the { } or you'll get recursive calls!
#pragma warning restore RCS1021 // Simplify lambda expression.
            return results!;
        }

        /// <summary>
        /// Executes the callback within a try/catch block to handle exceptions.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        /// <exception cref="StorageUnavailableException"></exception>
        /// <exception cref="StorageException"></exception>
        protected virtual void TryMongo(Action callback)
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException("Attempt to use storage after it has been disposed.");
            }
            try
            {
                callback();
            }
            catch (MongoConnectionException e)
            {
                MongoPersistenceEngineLogMessages.StorageUnavailable(Logger, e);
                throw new StorageUnavailableException(e.Message, e);
            }
            catch (MongoException e)
            {
                MongoPersistenceEngineLogMessages.StorageThrewException(Logger, e);
                throw new StorageException(e.Message, e);
            }
        }

        private static BsonDocument GetStreamHeadId(string bucketId, string streamId)
        {
            return new BsonDocument
            {
                [MongoStreamHeadFields.BucketId] = bucketId,
                [MongoStreamHeadFields.StreamId] = streamId
            };
        }

        /// <summary>Reads the greatest visible checkpoint, including retained recycle-bin markers.</summary>
        /// <param name="session">The polling session, or <see langword="null"/> for a regular read.</param>
        /// <returns>The greatest checkpoint, or zero when no checkpoints exist.</returns>
        private Int64 GetLastCommittedCheckPointNumber(IClientSessionHandle? session = null)
        {
            var filter = Builders<BsonDocument>.Filter.Empty;
            var findOptions = new FindOptions<BsonDocument, BsonDocument>()
            {
                Limit = 1,
                Projection = Builders<BsonDocument>.Projection.Include(MongoCommitFields.CheckpointNumber),
                Sort = Builders<BsonDocument>.Sort.Descending(MongoCommitFields.CheckpointNumber)
            };

            // The replica-set tip and cursor must share the same causal history.
            var max = (session is null
                ? PersistedCommits.FindSync(filter, findOptions)
                : PersistedCommits.FindSync(session, filter, findOptions)).FirstOrDefault();

            return max?[MongoCommitFields.CheckpointNumber].AsInt64 ?? 0L;
        }

        /// <summary>
        /// Removes eligible recycled payloads while retaining their checkpoint reservations.
        /// </summary>
        public void EmptyRecycleBin()
        {
            TryMongo(() =>
            {
                var lastCheckpointNumber = GetLastCommittedCheckPointNumber();
                PersistedCommits.UpdateMany(
                    RecycledCommitFilter & Builders<BsonDocument>.Filter.Lt(MongoCommitFields.CheckpointNumber, lastCheckpointNumber),
                    RetireCheckpoint());
            });
        }

        /// <summary>
        /// Gets the commits that have been marked as deleted.
        /// </summary>
        public IEnumerable<ICommit> GetDeletedCommits()
        {
            return TryMongo(() => EnumerateMongo(PersistedCommits
                .Find(RecycledCommitFilter)
                .Sort(SortByAscendingCheckpointNumber))
                .Select(mc => mc.ToCommit(_serializer)));
        }

        private void CheckIfSnapshotEnabled()
        {
            if (_options.DisableSnapshotSupport)
                throw new NotSupportedException("Snapshot is disabled from MongoPersistenceOptions");
        }

        private void StartBackgroundThread(ThreadStart threadStart)
        {
            if (threadStart != null && _options.PersistStreamHeadsOnBackgroundThread)
            {
                Task.Run(() => threadStart());
            }
            else
            {
                threadStart?.Invoke();
            }
        }

        private void StartBackgroundThread(Func<Task> asyncFunc)
        {
            if (asyncFunc != null && _options.PersistStreamHeadsOnBackgroundThread)
            {
                asyncFunc();
            }
            else
            {
                asyncFunc?.Invoke().ConfigureAwait(false).GetAwaiter().GetResult();
            }
        }
    }
}

#pragma warning restore CA2254 // Template should be a static expression
#pragma warning restore IDE0079 // Remove unnecessary suppression
