// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Diagnostics;
using DotNext;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.Leases;
using DotNext.Threading.Leases;

namespace KurrentDB.KontrolPlane.Raft;

using StateMachine;
using StateMachine.LogEntries;
using StateMachine.Queries.Leases;

/// <summary>
/// Represents lease provider on top of the replicated state machine.
/// </summary>
/// <remarks>
/// The state is read from the local copy of the state machine, while the transitions that change the version or the owner
/// are replicated through the Raft log using compare-and-set semantics (see <see cref="RaftLeaseProvider{TKey, TMetadata}"/>).
/// The renewal is kept in memory by the leader and confirmed by the next heartbeat round, so it doesn't produce a log entry.
/// The lease must be created explicitly, so it cannot be acquired before the creation or after the deletion.
/// <para>
/// The metadata is changed by <see cref="TryUpdateMetadataAsync"/> only. The acquisition and the release don't replicate
/// the metadata, so they cannot restore the stale one observed before the concurrent update.
/// </para>
/// </remarks>
internal sealed class RaftLeaseProvider(ClusterStateMachine state, IRaftCluster raft)
	: RaftLeaseProvider<string, ReadOnlyMemory<byte>>(raft, StringComparer.Ordinal) {
	// Replaces the metadata of the lease held by the owner at the specified version. The update is replicated, but it doesn't
	// change the version or the renewal stamp, so the expiration tracking is not affected and the lease is not renewed.
	// The expiration is checked by the observation on the leader, while the owner and the version are checked
	// by the state machine (compare-and-set). The lease can expire after the check, but before the update is applied.
	// That's harmless: if another owner acquires the lease in the meantime, the version changes and the update fails;
	// otherwise, the update is the same as the one made just before the expiration.
	// The update is applied at the expected metadata revision only, and it increments the revision, so the stale update
	// of the same owner within the same epoch is rejected. Returns the new revision; or null if the update is rejected.
	internal async ValueTask<long?> TryUpdateMetadataAsync(string leaseId,
		Guid ownerId,
		long version,
		long expectedRevision,
		ReadOnlyMemory<byte> metadata,
		CancellationToken token)
		=> await ObserveAsync(leaseId, token) // throws NotLeaderException if the local node is not the leader
		   && await LocalNode.UpdateLeaseMetadataAsync(leaseId, ownerId, version, expectedRevision, metadata, token)
			? expectedRevision + 1L
			: null;

	// Reads the actual metadata of the lease acquired at the specified version. The metadata observed by the acquisition
	// can be stale, because the update by the previous owner can be applied between the observation and the acquisition.
	// The acquisition entry is applied before the acquisition completes, and only the new owner can update the metadata
	// at the new version, so the metadata read after the acquisition is the actual one at the moment of the acquisition.
	// The metadata revision is read from the same row, so it matches the metadata.
	// Returns null if the lease is changed since then (e.g., released or deleted).
	internal async ValueTask<(ReadOnlyMemory<byte> Metadata, long Revision)?> TryReadMetadataAsync(string leaseId,
		long version,
		CancellationToken token)
		=> await ReadLeaseAsync(leaseId, token) is { } lease && lease.Version == version
			? (lease.Metadata, lease.MetadataRevision)
			: null;

	// Returns the time-to-live of the lease; or null if the lease doesn't exist
	internal async ValueTask<TimeSpan?> TryGetTimeToLiveAsync(string leaseId, CancellationToken token)
		=> (await ReadLeaseAsync(leaseId, token))?.TimeToLive;

	// Drops the tracking information of the deleted lease, unless the lease has been created again
	internal ValueTask<bool> DropAsync(string leaseId, CancellationToken token)
		=> ForgetAsync(leaseId, token);

	protected override async ValueTask<LeaseState<ReadOnlyMemory<byte>>?> ReadStateAsync<TOperation>(string leaseId,
		TOperation operation,
		CancellationToken token)
		=> await ReadLeaseAsync(leaseId, token) is { } lease
			? new LeaseState<ReadOnlyMemory<byte>> {
				Version = lease.Version,
				CreatedAt = lease.CreatedAt,
				OwnerId = lease.OwnerId,
				TimeToLive = lease.TimeToLive,
				Metadata = operation.IncludesMetadata ? lease.Metadata : ReadOnlyMemory<byte>.Empty,
			}
			: null;

	// The entry has the term of the observation, so it's rejected if the leadership has changed since then.
	// The state machine increments the version of the lease on every replicated transition.
	protected override ValueTask<bool> TryReplicateAsync<TOperation>(string leaseId,
		LeaseState<ReadOnlyMemory<byte>> expected,
		LeaseState<ReadOnlyMemory<byte>> update,
		TOperation operation,
		long term,
		CancellationToken token) {
		// The metadata is changed by TryUpdateMetadataAsync only, so the transitions don't replicate it
		Debug.Assert(!operation.IncludesMetadata);

		return TOperation.Kind switch {
			LeaseOperationKind.Acquisition
				=> LocalNode.AcquireLeaseAsync(leaseId, expected.Version, update.OwnerId, update.CreatedAt, term, token),
			LeaseOperationKind.Release
				=> LocalNode.ReleaseLeaseAsync(leaseId, expected.Version, term, token),

			// The renewal without the metadata update is done in memory by the base class
			_ => ValueTask.FromException<bool>(new UnreachableException()),
		};
	}

	private async ValueTask<PersistentLease?> ReadLeaseAsync(string leaseId, CancellationToken token) {
		var snapshot = await state.CaptureCurrentStateAsync(token);
		try {
			using (snapshot.RentConnection(out var connection)) {
				return connection.GetLease(leaseId).FirstOrDefault().OrNull();
			}
		} finally {
			snapshot.Release();
		}
	}
}
