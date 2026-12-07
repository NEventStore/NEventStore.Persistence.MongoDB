#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CA2254 // Template should be a static expression

using System.Globalization;
using System.Runtime.ExceptionServices;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;

namespace NEventStore.Persistence.MongoDB
{
    public partial class MongoPersistenceEngine : IPersistStreams
    {
        /// <inheritdoc/>
        public Task GetFromAsync(string bucketId, string streamId, int minRevision, int maxRevision, IAsyncObserver<ICommit> observer, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsBetween(Logger, streamId, bucketId, minRevision, maxRevision);

            return ObserveMongoAsync(legacy =>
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

                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingStreamRevisionFrom)
                    .ToCursorAsync(cancellationToken),
                    doc => observer.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            observer, cancellationToken);
        }

        /// <inheritdoc/>
        /// <exception cref="NotSupportedException">The configuration or bucket does not support safe polling.</exception>
        public Task ReadForPollingAsync(long afterCheckpoint, string? bucketId, IAsyncObserver<ICommit> observer,
            CancellationToken cancellationToken = default)
        {
            var topology = RequireSafePolling(bucketId);

            return ObserveMongoAsync(async legacy =>
            {
                // Only replica sets need a shared session to keep the tip and cursor causally ordered.
                using var session = topology == ClusterType.ReplicaSet
                    ? await OpenPollingSessionAsync(legacy, cancellationToken).ConfigureAwait(false)
                    : null;
                long upperCheckpoint = legacy
                    ? await GetLastCommittedCheckPointNumberAsync(cancellationToken, session).ConfigureAwait(false)
                    : await TryMongoAsync(() => GetLastCommittedCheckPointNumberAsync(cancellationToken, session), cancellationToken)
                        .ConfigureAwait(false);
                if (upperCheckpoint <= afterCheckpoint)
                    return;

                await EnumerateMongoAsync(
                    () => FindPollingWindow(afterCheckpoint, upperCheckpoint, bucketId, session).ToCursorAsync(cancellationToken),
                    doc => observer.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken).ConfigureAwait(false);
            }, observer, cancellationToken);
        }

        /// <summary>Opens the replica-set polling session within the selected driver error boundary.</summary>
        /// <param name="legacy">Whether the surrounding read already wraps driver errors.</param>
        /// <param name="cancellationToken">The token used to request cancellation.</param>
        /// <returns>A task that returns the causally consistent polling session.</returns>
        private Task<IClientSessionHandle> OpenPollingSessionAsync(bool legacy, CancellationToken cancellationToken)
        {
            Task<IClientSessionHandle> Open() => PersistedCommits.Database.Client.StartSessionAsync(
                new ClientSessionOptions { CausalConsistency = true }, cancellationToken);
            return legacy ? Open() : TryMongoAsync(Open, cancellationToken);
        }

        /// <inheritdoc/>
        public Task GetFromAsync(string bucketId, long checkpointToken, IAsyncObserver<ICommit> asyncObserver, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFromBucketAndCheckpoint(Logger, bucketId, checkpointToken);

            return ObserveMongoAsync(legacy =>
            {
                var query = GetCommitBucketFilter(bucketId);
                if (checkpointToken > 0)
                {
                    query = Builders<BsonDocument>.Filter.And(
                        query,
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, checkpointToken)
                    );
                }
                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber)
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver,
            cancellationToken);
        }

        /// <inheritdoc/>
        public Task GetFromToAsync(string bucketId, long fromCheckpointToken, long toCheckpointToken, IAsyncObserver<ICommit> asyncObserver, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.GettingCommitsFromBucketAndFromToCheckpoint(Logger, bucketId, fromCheckpointToken, toCheckpointToken);

            return ObserveMongoAsync(legacy =>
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
                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber)
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver,
            cancellationToken);
        }

        /// <inheritdoc/>
        public Task GetFromAsync(long checkpointToken, IAsyncObserver<ICommit> asyncObserver, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.GettingAllCommitsFromCheckpoint(Logger, checkpointToken);

            return ObserveMongoAsync(legacy =>
            {
                var query = Builders<BsonDocument>.Filter.Ne(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin);
                if (checkpointToken > 0)
                {
                    query = Builders<BsonDocument>.Filter.And(
                        query,
                        Builders<BsonDocument>.Filter.Gt(MongoCommitFields.CheckpointNumber, checkpointToken)
                    );
                }
                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber)
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver,
            cancellationToken);
        }

        /// <inheritdoc/>
        public Task GetFromToAsync(long fromCheckpointToken, long toCheckpointToken, IAsyncObserver<ICommit> asyncObserver, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.GettingCommitsFromToCheckpoint(Logger, fromCheckpointToken, toCheckpointToken);

            return ObserveMongoAsync(legacy =>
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

                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(query)
                    .Sort(SortByAscendingCheckpointNumber)
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver,
            cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<ICommit?> CommitAsync(CommitAttempt attempt, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.AttemptingToCommit(Logger, attempt.Events.Count, attempt.StreamId, attempt.CommitSequence);

            // async/await was used to avoid Task<ICommit> to Task<ICommit?> conversion issues
            return await TryMongoAsync(async () =>
            {
                Int64 checkpointId = await _checkpointGenerator!.NextAsync(cancellationToken).ConfigureAwait(false);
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
                        await PersistedCommits.InsertOneAsync(commitDoc, options: null, cancellationToken).ConfigureAwait(false);

                        retry = false;
                        if (!_options.DisableSnapshotSupport)
                        {
                            UpdateStreamHeadInBackgroundThread(attempt.BucketId, attempt.StreamId, attempt.StreamRevision, attempt.Events.Count, cancellationToken);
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
                            await _checkpointGenerator.SignalDuplicateIdAsync(checkpointId, cancellationToken);
                            checkpointId = await _checkpointGenerator.NextAsync(cancellationToken).ConfigureAwait(false);
                            commitDoc[MongoCommitFields.CheckpointNumber] = checkpointId;
                        }
                        else
                        {
                            if (_options.ConcurrencyStrategy == ConcurrencyExceptionStrategy.FillHole)
                            {
                                await FillHoleAsync(attempt, checkpointId, cancellationToken).ConfigureAwait(false);
                            }

                            if (duplicate == DuplicateKeyKind.Commit)
                            {
                                var msg = string.Format(CultureInfo.InvariantCulture, MongoPersistenceEngineLogMessages.DuplicatedCommitErrorTemplate, attempt.CommitId, checkpointId, attempt.BucketId, attempt.StreamId);
                                MongoPersistenceEngineLogMessages.Information(Logger, msg);
                                throw new DuplicateCommitException(msg);
                            }

                            ICommit? savedCommit = null;
                            using var asyncCursor = await PersistedCommits
                                .FindAsync(attempt.ToMongoCommitIdQuery(), cancellationToken: cancellationToken)
                                .ConfigureAwait(false);
                            var bsonSavedCommit = await asyncCursor
                                .FirstOrDefaultAsync(cancellationToken)
                                .ConfigureAwait(false);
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
            }, cancellationToken).ConfigureAwait(false);
        }

        private async Task FillHoleAsync(CommitAttempt attempt, Int64 checkpointId, CancellationToken cancellationToken)
        {
            try
            {
                var holeFillDoc = attempt.ToEmptyCommit(
                   checkpointId,
                   _systemBucketName
                );
                await PersistedCommits.InsertOneAsync(holeFillDoc, options: null, cancellationToken).ConfigureAwait(false);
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
        public Task GetStreamsToSnapshotAsync(string bucketId, int maxThreshold, IAsyncObserver<IStreamHead> asyncObserver, CancellationToken cancellationToken = default)
        {
            CheckIfSnapshotEnabled();

            MongoPersistenceEngineLogMessages.GettingStreamsToSnapshot(Logger);

            return ObserveMongoAsync(legacy =>
            {
                var query = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.FullQualifiedBucketId, bucketId),
                    Builders<BsonDocument>.Filter.Gte(MongoStreamHeadFields.Unsnapshotted, maxThreshold)
                );
                return EnumerateMongoAsync(
                    () => PersistedStreamHeads
                    .Find(query)
                    .Sort(Builders<BsonDocument>.Sort.Descending(MongoStreamHeadFields.Unsnapshotted))
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToStreamHead(), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<ISnapshot?> GetSnapshotAsync(string bucketId, string streamId, int maxRevision, CancellationToken cancellationToken = default)
        {
            // Callers replay from the beginning when there is no snapshot. Ignore stored snapshots
            // when disabled, without accessing MongoDB or changing the snapshot write contract.
            if (_options.DisableSnapshotSupport)
            {
                return Task.FromResult<ISnapshot?>(null);
            }


            MongoPersistenceEngineLogMessages.GettingRevision(Logger, streamId, maxRevision);

            return TryMongoAsync(async () =>
            {
                var query = ExtensionMethods.GetSnapshotQuery(bucketId, streamId, maxRevision);

                using var cursor = await PersistedSnapshots
                    .Find(query)
                    .Sort(SortByDescendingSnapshotRevision)
                    .Limit(1)
                    .ToCursorAsync(cancellationToken)
                    .ConfigureAwait(false);

                var snapshot = await cursor.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                return snapshot?.ToSnapshot(_serializer) as ISnapshot;
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<bool> AddSnapshotAsync(ISnapshot snapshot, CancellationToken cancellationToken = default)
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
                await PersistedSnapshots.UpdateOneAsync(query, update, UpsertUpdateOptions, cancellationToken).ConfigureAwait(false);

                // Retain validation of missing/invalid heads, but calculate the update from current server-side values.
                BsonDocument streamHeadId = GetStreamHeadId(snapshot.BucketId, snapshot.StreamId);

                using var cursor = await PersistedStreamHeads
                    .FindAsync(Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, streamHeadId), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                _ = (await cursor.FirstAsync(cancellationToken).ConfigureAwait(false))
                    .ToStreamHead();

                await PersistedStreamHeads.UpdateOneAsync(
                    Builders<BsonDocument>.Filter
                        .Eq(MongoStreamHeadFields.Id, streamHeadId),
                    CreateSnapshotMetadataUpdate(snapshot.StreamRevision),
                    cancellationToken: cancellationToken
                );

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                MongoPersistenceEngineLogMessages.AddingSnapshotError(Logger, snapshot.StreamId, snapshot.BucketId, snapshot.StreamRevision, e);
                return false;
            }
        }

        /// <inheritdoc/>
        public Task PurgeAsync(CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.PurgingStorage(Logger);

            return TryMongoAsync<object>(async () =>
            {
                await PersistedCommits.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty, cancellationToken).ConfigureAwait(false);
                await PersistedStreamHeads.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty, cancellationToken).ConfigureAwait(false);
                await PersistedSnapshots.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
        }

        /// <inheritdoc/>
        public Task PurgeAsync(string bucketId, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.PurgingBucket(Logger, bucketId);

            return TryMongoAsync<object>(async () =>
            {
                await PersistedStreamHeads.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.FullQualifiedBucketId, bucketId), cancellationToken).ConfigureAwait(false);
                await PersistedSnapshots.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedBucketId, bucketId), cancellationToken).ConfigureAwait(false);
                await PersistedCommits.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, bucketId), cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
        }

        /// <inheritdoc/>
        public Task DeleteStreamAsync(string bucketId, string streamId, CancellationToken cancellationToken = default)
        {
            MongoPersistenceEngineLogMessages.DeletingStream(Logger, streamId, bucketId);

            return TryMongoAsync<object>(async () =>
            {
                // Recycle acknowledged commits before removing reconstructible metadata.
                // UpdateMany is not atomic across documents; partial failures still require retry.
                await PersistedCommits.UpdateManyAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq(MongoCommitFields.BucketId, bucketId),
                        Builders<BsonDocument>.Filter.Eq(MongoCommitFields.StreamId, streamId)
                    ),
                    Builders<BsonDocument>.Update
                        .Set(MongoCommitFields.BucketId, MongoSystemBuckets.RecycleBin)
                        .Set(MongoCommitFields.OriginalBucketId, bucketId)
                        .Set(MongoCommitFields.OriginalStreamId, streamId)
                        .Set(MongoCommitFields.StreamId, Guid.NewGuid().ToString("N")),
                    cancellationToken: cancellationToken
                ).ConfigureAwait(false);

                await PersistedStreamHeads.DeleteOneAsync(
                    Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, new BsonDocument{
                        {MongoStreamHeadFields.BucketId, bucketId},
                        {MongoStreamHeadFields.StreamId, streamId}
                    }),
                    cancellationToken
                ).ConfigureAwait(false);

                await PersistedSnapshots.DeleteManyAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedBucketId, bucketId),
                        Builders<BsonDocument>.Filter.Eq(MongoSnapshotFields.FullQualifiedStreamId, streamId)
                    ),
                    cancellationToken
                ).ConfigureAwait(false);
            },
            cancellationToken);
        }

        private void UpdateStreamHeadInBackgroundThread(string bucketId, string streamId, int streamRevision, int eventsCount, CancellationToken cancellationToken)
        {
            StartBackgroundThread(async () =>
            {
                try
                {
                    BsonDocument streamHeadId = GetStreamHeadId(bucketId, streamId);
                    await PersistedStreamHeads.UpdateOneAsync(
                        Builders<BsonDocument>.Filter.Eq(MongoStreamHeadFields.Id, streamHeadId),
                        Builders<BsonDocument>.Update
                            // Completion order can differ from commit order; every write still adds its events.
                            .Max(MongoStreamHeadFields.HeadRevision, streamRevision)
                            .Inc(MongoStreamHeadFields.SnapshotRevision, 0)
                            .Inc(MongoStreamHeadFields.Unsnapshotted, eventsCount),
                        UpsertUpdateOptions,
                        cancellationToken
                    ).ConfigureAwait(false);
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

        /// <summary>
        /// Executes the callback within a try/catch block to handle exceptions.
        /// </summary>
        protected virtual async Task<T> TryMongoAsync<T>(Func<Task<T>> callbackAsync)
        {
            T? results = default;
#pragma warning disable RCS1021 // Simplify lambda expression.
            await TryMongoAsync<T>(
                async () => { results = await callbackAsync().ConfigureAwait(false); },
                CancellationToken.None,
                asyncObserver: null
                ).ConfigureAwait(false); // do not remove the { } or you'll get recursive calls!
#pragma warning restore RCS1021 // Simplify lambda expression.
            return results!;
        }

        /// <summary>
        /// Executes the callback within a try/catch block to handle exceptions.
        /// If an observer is provided, it will be notified of any exceptions that occur during the operation.
        /// OperationCanceledException completes the observer through an awaited OnCompletedAsync only when the request token is canceled.
        /// Cancellation exceptions while the request token is active, and other operation errors, are delivered to OnErrorAsync.
        /// If no observer is provided, exceptions (including cancellation) will be raised.
        /// Exceptions from terminal observer callbacks propagate to the caller without another notification.
        /// </summary>
        /// <param name="callbackAsync">Callback to execute</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="asyncObserver">
        /// If an observer is provided, it will be notified of any exceptions that occur during the operation.
        /// If no observer is provided, exceptions will be raised
        /// </param>
        /// <exception cref="ObjectDisposedException"></exception>
        /// <exception cref="StorageUnavailableException"></exception>
        /// <exception cref="StorageException"></exception>
        protected virtual async Task TryMongoAsync<T>(Func<Task> callbackAsync, CancellationToken cancellationToken, IAsyncObserver<T>? asyncObserver = null)
        {
            ExceptionDispatchInfo? exception = null;
            if (IsDisposed)
            {
                throw new ObjectDisposedException("Attempt to use storage after it has been disposed.");
            }
            try
            {
                await callbackAsync().ConfigureAwait(false);
            }
            catch (MongoConnectionException e)
            {
                MongoPersistenceEngineLogMessages.StorageUnavailable(Logger, e);
                exception = ExceptionDispatchInfo.Capture(new StorageUnavailableException(e.Message, e));
            }
            catch (MongoException e)
            {
                MongoPersistenceEngineLogMessages.StorageThrewException(Logger, e);
                exception = ExceptionDispatchInfo.Capture(new StorageException(e.Message, e));
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // TaskCanceledException derives from OperationCanceledException, so no separate catch is needed.
                // This filter handles both only when the request token is canceled; otherwise the general catch below handles them.
                MongoPersistenceEngineLogMessages.TaskWasCancelled(Logger, ex);
                if (asyncObserver == null)
                {
                    throw;
                }
                await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                MongoPersistenceEngineLogMessages.StorageThrewException(Logger, e);
                exception = ExceptionDispatchInfo.Capture(e);
            }
            if (exception != null)
            {
                if (asyncObserver != null)
                {
                    await asyncObserver.OnErrorAsync(exception.SourceException, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    exception.Throw();
                }
            }
        }

        // Like EnumerateMongo, only driver acquisition and advancement are translated.
        // Plain using deliberately gives cursor disposal the same semantics as sync reads.
        private async Task EnumerateMongoAsync(Func<Task<IAsyncCursor<BsonDocument>>> acquireCursorAsync,
            Func<BsonDocument, Task<bool>> onDocumentAsync, bool legacy, CancellationToken cancellationToken)
        {
            using var cursor = legacy
                ? await acquireCursorAsync().ConfigureAwait(false)
                : await TryMongoAsync(acquireCursorAsync, cancellationToken).ConfigureAwait(false);
            Func<Task<bool>> moveNextAsync = () => MoveNextWhileActiveAsync(cursor, cancellationToken);
            while (legacy
                ? await moveNextAsync().ConfigureAwait(false)
                : await TryMongoAsync(moveNextAsync, cancellationToken).ConfigureAwait(false))
            {
                foreach (var document in cursor.Current)
                {
                    if (!await onDocumentAsync(document).ConfigureAwait(false))
                        return;
                }
            }
        }

        // Check before advancing, not within a fetched batch; in-flight work is not canceled.
        private Task<bool> MoveNextWhileActiveAsync(IAsyncCursor<BsonDocument> cursor, CancellationToken cancellationToken)
        {
            if (IsDisposed)
                throw new ObjectDisposedException("Attempt to use storage after it has been disposed.");
            return cursor.MoveNextAsync(cancellationToken);
        }

        // Preserve the existing protected guard for driver operations, with the request token.
        private async Task<T> TryMongoAsync<T>(Func<Task<T>> callbackAsync, CancellationToken cancellationToken)
        {
            T? result = default;
            await TryMongoAsync<T>(async () => { result = await callbackAsync().ConfigureAwait(false); },
                cancellationToken, asyncObserver: null).ConfigureAwait(false);
            return result!;
        }

        // Notification is separate from translation. Terminal callbacks are outside the
        // read's catch so their exceptions escape without a second notification.
        private async Task ObserveMongoAsync<T>(Func<bool, Task> callbackAsync, IAsyncObserver<T> asyncObserver, CancellationToken cancellationToken)
        {
            if (_options.WrapAsyncApplicationExceptions)
            {
                bool completed = false;
                await TryMongoAsync<T>(async () =>
                {
                    await callbackAsync(true).ConfigureAwait(false);
                    completed = true;
                }, cancellationToken, asyncObserver).ConfigureAwait(false);
                if (completed)
                    await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsDisposed)
                throw new ObjectDisposedException("Attempt to use storage after it has been disposed.");

            Exception? failure = null;
            try
            {
                await callbackAsync(false).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                MongoPersistenceEngineLogMessages.TaskWasCancelled(Logger, ex);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (failure != null)
                await asyncObserver.OnErrorAsync(failure, cancellationToken).ConfigureAwait(false);
            else
                await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Reads the greatest visible checkpoint, including retained recycle-bin markers.</summary>
        /// <param name="cancellationToken">The token used to request cancellation.</param>
        /// <param name="session">The polling session, or <see langword="null"/> for a regular read.</param>
        /// <returns>A task that returns the checkpoint, or zero when no checkpoints exist.</returns>
        private async Task<Int64> GetLastCommittedCheckPointNumberAsync(CancellationToken cancellationToken,
            IClientSessionHandle? session = null)
        {
            var filter = Builders<BsonDocument>.Filter.Empty;
            var findOptions = new FindOptions<BsonDocument, BsonDocument>()
            {
                Limit = 1,
                Projection = Builders<BsonDocument>.Projection.Include(MongoCommitFields.CheckpointNumber),
                Sort = Builders<BsonDocument>.Sort.Descending(MongoCommitFields.CheckpointNumber)
            };

            // The replica-set tip and cursor must share the same causal history.
            var cursor = await (session is null
                ? PersistedCommits.FindAsync(filter, findOptions, cancellationToken)
                : PersistedCommits.FindAsync(session, filter, findOptions, cancellationToken)).ConfigureAwait(false);
            // FirstOrDefaultAsync owns and disposes the cursor, including on cancellation.
            var max = await cursor.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            return max?[MongoCommitFields.CheckpointNumber].AsInt64 ?? 0L;
        }

        /// <summary>
        /// Removes eligible recycled payloads while retaining their checkpoint reservations.
        /// </summary>
        public async Task EmptyRecycleBinAsync(CancellationToken cancellationToken)
        {
            await TryMongoAsync<object>(async () =>
            {
                var lastCheckpointNumber = await GetLastCommittedCheckPointNumberAsync(cancellationToken).ConfigureAwait(false);
                await PersistedCommits.UpdateManyAsync(
                    RecycledCommitFilter & Builders<BsonDocument>.Filter.Lt(MongoCommitFields.CheckpointNumber, lastCheckpointNumber),
                    RetireCheckpoint(), cancellationToken: cancellationToken).ConfigureAwait(false);
            },
            cancellationToken,
            asyncObserver: null);
        }

        /// <summary>
        /// Gets the commits that have been marked as deleted.
        /// </summary>
        public Task GetDeletedCommitsAsync(IAsyncObserver<ICommit> asyncObserver, CancellationToken cancellationToken)
        {
            return ObserveMongoAsync(legacy =>
            {
                return EnumerateMongoAsync(
                    () => PersistedCommits
                    .Find(RecycledCommitFilter)
                    .Sort(SortByAscendingCheckpointNumber)
                    .ToCursorAsync(cancellationToken),
                    doc => asyncObserver.OnNextAsync(doc.ToCommit(_serializer), cancellationToken),
                    legacy, cancellationToken);
            },
            asyncObserver,
            cancellationToken);
        }
    }
}

#pragma warning restore CA2254 // Template should be a static expression
#pragma warning restore IDE0079 // Remove unnecessary suppression
