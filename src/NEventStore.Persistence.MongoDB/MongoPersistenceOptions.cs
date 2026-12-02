using NEventStore.Persistence.MongoDB.Support;
using MongoDB.Driver;

namespace NEventStore.Persistence.MongoDB
{
    /// <summary>
    /// <para>Options for the MongoPersistence engine.</para>
    /// <para>
    /// links to check:
    /// https://www.mongodb.com/docs/drivers/csharp/current/fundamentals/connection/connect/#connection-guide
    /// https://www.mongodb.com/docs/drivers/csharp/current/faq/#how-does-connection-pooling-work-in-the-.net-c--driver-
    /// http://docs.mongodb.org/manual/core/write-concern/#write-concern
    /// </para>
    /// </summary>
    public class MongoPersistenceOptions
    {
        private static readonly WriteConcern ReplicaSetCommitWriteConcern = WriteConcern.WMajority.With(journal: true);

        /// <summary>Gets or sets the read preference for the commits collection.</summary>
        /// <value>The override, or <see langword="null"/> to inherit the MongoDB settings.</value>
        public ReadPreference? CommitReadPreference { get; set; }

        /// <summary>Gets or sets the read concern for the commits collection.</summary>
        /// <value>The override, or <see langword="null"/> to inherit the MongoDB settings.</value>
        public ReadConcern? CommitReadConcern { get; set; }

        /// <summary>Gets or sets the write concern for the commits collection.</summary>
        /// <value>The override, or <see langword="null"/> to keep acknowledged commit writes.</value>
        public WriteConcern? CommitWriteConcern { get; set; }

        /// <summary>
        /// <para>
        /// The <see cref="IMongoClient"/> instance to use to connect to the Mongo server.
        /// According to MongoDB best practices, a single MongoClient instance should be used for the entire application.
        /// </para>
        /// <para>If you specify a MongoClient instance, the ConfigureClientSettingsAction will not be used.</para>
        /// </summary>
        public IMongoClient? MongoClient { get; set; }

        /// <summary>
        /// A delegate to configure the <see cref="MongoClientSettings"/> used to connect to the Mongo server.
        /// A new MongoClient instance will be created for each MongoPersistenceEngine instance.
        /// </summary>
        public Action<MongoClientSettings>? ConfigureClientSettingsAction { get; set; }

        /// <summary>
        /// Get the  <see href="http://docs.mongodb.org/manual/core/write-concern/#write-concern">WriteConcern</see> for the commit insert operation.
        /// Concurrency / duplicate commit detection require a safe mode so level should be at least Acknowledged
        /// </summary>
        /// <returns>the write concern for the commit insert operation</returns>
        public virtual WriteConcern GetInsertCommitWriteConcern()
        {
            // Preserve the historical behavior when no commit write concern is selected.
            return CommitWriteConcern ?? WriteConcern.Acknowledged;
        }

        /// <summary>
        /// Gets the settings for the commits collection.
        /// </summary>
        /// <returns>The commit collection settings for this options instance.</returns>
        public virtual MongoCollectionSettings GetCommitSettings()
        {
            var settings = new MongoCollectionSettings
            {
                AssignIdOnInsert = false,
                WriteConcern = CommitWriteConcern ?? WriteConcern.Acknowledged
            };
            // Only set explicit concerns so an unconfigured engine still inherits the existing read settings.
            if (CommitReadPreference is { } preference)
                settings.ReadPreference = preference;
            if (CommitReadConcern is { } concern)
                settings.ReadConcern = concern;

            return settings;
        }

        /// <summary>
        /// Get the MongoCollectionSettings for the Snapshots collection.
        /// </summary>
        public virtual MongoCollectionSettings GetSnapshotSettings()
        {
            return new MongoCollectionSettings
            {
                AssignIdOnInsert = false,
                WriteConcern = WriteConcern.Unacknowledged
            };
        }

        /// <summary>
        /// Get the MongoCollectionSettings for the Streams collection.
        /// </summary>
        public virtual MongoCollectionSettings GetStreamSettings()
        {
            return new MongoCollectionSettings
            {
                AssignIdOnInsert = false,
                WriteConcern = WriteConcern.Unacknowledged
            };
        }

        private static readonly object _connectToDatabaseLock = new();

        /// <summary>
        /// Connects to NEventStore Mongo database
        /// </summary>
        /// <param name="connectionString">Connection string</param>
        public virtual IMongoDatabase ConnectToDatabase(string connectionString)
        {
            var builder = new MongoUrlBuilder(connectionString);
            // if there's a MongoClient instance, use it
            IMongoClient? client = MongoClient;
            if (client == null)
            {
                var cacheKey = new MongoClientCache.MongoClientCacheKey(
                    connectionString,
                    ConfigureClientSettingsAction
                    );
                client = MongoClientCache.GetClient(cacheKey);
                if (client == null)
                {
                    lock (_connectToDatabaseLock)
                    {
                        client = MongoClientCache.GetClient(cacheKey);
                        if (client == null)
                        {
                            var clientSettings = MongoClientSettings.FromConnectionString(connectionString);
                            ConfigureClientSettingsAction?.Invoke(clientSettings);
                            client = new MongoClient(clientSettings);
                            MongoClientCache.TryAddClient(cacheKey, client);
                        }
                    }
                }
            }
            else
            {
                // check that the connection string matches the client settings (to some degree)
                var clientSettings = client.Settings;
                // check if we are connected to a single node or to a cluster
                // hosts and ports should match
                if (clientSettings.Servers.Count() > 1)
                {
                    var servers = clientSettings.Servers;
                    var hosts = servers.Select(s => s.Host);
                    var ports = servers.Select(s => s.Port);
                    var builderServers = builder.Servers;
                    var builderHosts = builderServers.Select(s => s.Host);
                    var builderPorts = builderServers.Select(s => s.Port);
                    if (!hosts.SequenceEqual(builderHosts))
                    {
                        throw new ArgumentException("MongoClient instance was created with a different connection string: hosts and ports should match.");
                    }
                    if (!ports.SequenceEqual(builderPorts))
                    {
                        throw new ArgumentException("MongoClient instance was created with a different connection string: hosts and ports should match.");
                    }
                }
                // Reject a multi-seed URI before using the single-server accessor, which would throw first.
                else if (builder.Servers.Count() != 1
                    || clientSettings.Server.Host != builder.Server.Host
                    || clientSettings.Server.Port != builder.Server.Port)
                {
                    throw new ArgumentException("MongoClient instance was created with a different connection string: host and port should match.");
                }
            }
            return client.GetDatabase(builder.DatabaseName);
        }

        /// <summary>
        /// This is the instance of the Id Generator I want to use to
        /// generate checkpoint.
        /// </summary>
        public ICheckpointGenerator? CheckpointGenerator { get; set; }

        /// <summary>
        /// Gets or sets whether to offer safe checkpoint polling on a supported standalone server or replica set.
        /// </summary>
        /// <remarks>
        /// Enable only when every writer uses the built-in database-querying checkpoint generator
        /// and recycle-bin cleanup preserves checkpoint markers. On replica sets, use primary reads,
        /// majority read concern and journaled majority write concern for commits. Call
        /// <see cref="UseReplicaSetSafePolling"/> to apply those defaults.
        /// Destructive maintenance or recovery that discards visible commits invalidates saved resume positions.
        /// </remarks>
        /// <value><see langword="true"/> to opt in; otherwise, <see langword="false"/>. The default is false.</value>
        public bool EnableSafeCheckpointPolling { get; set; }

        /// <summary>
        /// Enables safe polling with the required commit defaults for a MongoDB replica set.
        /// </summary>
        /// <remarks>
        /// Applies primary reads, majority read concern, and journaled majority writes to the
        /// commits collection. Apply this configuration before building the engine and on every
        /// writer sharing the collection. The built-in checkpoint generator is required.
        /// Only fills in unset concerns. Callers may override them, but the engine will not
        /// offer safe polling if the resulting settings cannot guarantee a safe resume position.
        /// This option does not change settings on other options instances or collections.
        /// </remarks>
        /// <returns>This options instance, for method chaining.</returns>
        public MongoPersistenceOptions UseReplicaSetSafePolling()
        {
            // Supply durable commit defaults without replacing the caller's deliberate overrides.
            CommitReadPreference ??= ReadPreference.Primary;
            CommitReadConcern ??= ReadConcern.Majority;
            CommitWriteConcern ??= ReplicaSetCommitWriteConcern;
            EnableSafeCheckpointPolling = true;
            return this;
        }

        /// <summary>
        /// The strategy to use when a concurrency exception is detected.
        /// </summary>
        public ConcurrencyExceptionStrategy ConcurrencyStrategy { get; set; }

        /// <summary>
        /// Name of the bucket that will contain the system streams.
        /// </summary>
        public String SystemBucketName { get; set; }

        /// <summary>
        /// Set this property to true to ask Persistence Engine to disable
        /// snapshot support. If you are not using snapshot functionalities
        /// this options allows you to save the extra insert to insert Stream Heads.
        /// </summary>
        /// <remarks>
        /// If you disable Stream Heads, you are not able to ask
        /// for stream that need to be snapshotted. Basically you should set
        /// this to true if you not use NEventStore snapshot functionalities.
        /// </remarks>
        public Boolean DisableSnapshotSupport { get; set; }

        /// <summary>
        /// Restores legacy whole-read exception translation and protected guard invocation
        /// for async observer reads. Defaults to false: only cursor acquisition and
        /// advancement are translated; application and cursor disposal errors retain their types.
        /// </summary>
        public Boolean WrapAsyncApplicationExceptions { get; set; }

        /// <summary>
        /// The default behavior when using snapshot is to persist the stream heads in
        /// a background threads, but this way it can be hard to test if the heads and snapshots
        /// are computed an updated correctly after a commit.
        /// This setting is here mainly to help testing.
        /// </summary>
        public Boolean PersistStreamHeadsOnBackgroundThread { get; set; } = true;

        /// <summary>
        /// Creates an instance of the NEventStore MongoDB persistence configuration class.
        /// </summary>
        /// <param name="configureClientSettingsAction">
        /// Allows to customize Driver's specific client connection settings.
        /// The function should be static and thread safe, so it will
        /// allow for a correct caching of the generated <see cref="IMongoClient"/> instance.
        /// </param>
        /// <param name="mongoClient">
        /// The <see cref="IMongoClient"/> to use to connect to MongoDB database.
        /// If specified <paramref name="configureClientSettingsAction"/> will be ignored.
        /// </param>
        public MongoPersistenceOptions(
            Action<MongoClientSettings>? configureClientSettingsAction = null,
            IMongoClient? mongoClient = null
            )
        {
            ConfigureClientSettingsAction = configureClientSettingsAction;
            MongoClient = mongoClient;
            SystemBucketName = "system";
            ConcurrencyStrategy = ConcurrencyExceptionStrategy.Continue;
        }
    }

    /// <summary>
    /// The strategy to use when a concurrency exception is detected.
    /// </summary>
    public enum ConcurrencyExceptionStrategy
    {
        /// <summary>
        /// When a <see cref="ConcurrencyException"/> is thrown, simply continue
        /// and ask to <see cref="ICheckpointGenerator"/> implementation new id.
        /// </summary>
        Continue = 0,

        /// <summary>
        /// When a <see cref="ConcurrencyException"/> is thrown, generate an empty
        /// commit with current Checkpoint, then ask to
        /// <see cref="ICheckpointGenerator"/> implementation new id.
        /// </summary>
        FillHole = 1,
    }
}