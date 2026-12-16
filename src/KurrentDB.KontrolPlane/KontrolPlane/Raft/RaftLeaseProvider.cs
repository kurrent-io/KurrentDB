// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Threading.Leases;

namespace KurrentDB.KontrolPlane.Raft;

using StateMachine;
using StateMachine.LogEntries;
using StateMachine.Queries.Leases;

/// <summary>
/// Represents lease provider on top of the replicated state machine.
/// </summary>
/// <remarks>
/// The state is read from the local copy of the state machine, while the transitions that change the version, the owner,
/// or the metadata are replicated through the Raft log using compare-and-set semantics. Thus, the stale read can only
/// cause the failed transition. The metadata is changed by <see cref="TryUpdateMetadataAsync"/> only. The acquisition
/// and the release don't replicate the metadata, so they cannot restore the stale one observed before the concurrent update.
/// <para>
/// <see cref="LeaseState{TMetadata}.RenewalStamp"/> is kept in memory by the Raft leader, so the renewal by the same owner
/// doesn't produce a log entry. The stamps are valid only within the leadership term they are created in.
/// When the local node becomes a leader, the first observation of the lease gets a new stamp. As a result, the new leader
/// waits for the full TTL before taking over the lease that was not released explicitly, because it cannot see in-memory
/// renewals granted by the previous leader.
/// </para>
/// <para>
/// The in-memory renewal is reported to the owner only after the next heartbeat round confirms the leadership of the local node
/// (see <see cref="IRaftCluster.EnsureLeadershipAsync"/>). The confirmation guarantees that no other leader could have been
/// elected before the renewal request was received, so the new leader starts waiting for the full TTL later than the owner
/// starts measuring its TTL. The deposed leader that is not yet aware of the new leader cannot confirm the renewal.
/// Many concurrent renewals share the same heartbeat round, so they produce no extra network traffic.
/// The other transitions are replicated.
/// </para>
/// </remarks>
internal sealed class RaftLeaseProvider(ClusterStateMachine state, IRaftCluster raft)
	: LeaseProvider<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal) {

	// The version of a non-existing lease. The persisted lease never has this version, so CAS always fails.
	// It's not possible to create the lease implicitly via acquisition.
	private const long AbsentLeaseVersion = -1L;

	private static readonly LeaseState<ReadOnlyMemory<byte>> AbsentLease = new() {
		Version = AbsentLeaseVersion,
		CreatedAt = default, // released
		OwnerId = Guid.Empty,
		TimeToLive = TimeSpan.FromTicks(1L), // TTL must be positive, it's not used for the released lease anyway
		Metadata = ReadOnlyMemory<byte>.Empty,
	};

	// The renewal stamp of the particular version of the lease, created within the leadership term
	private readonly ConcurrentDictionary<string, RenewalStamp> _stamps = new(StringComparer.Ordinal);

	protected override async ValueTask<LeaseState<ReadOnlyMemory<byte>>> GetStateAsync(string leaseId, CancellationToken token) {
		// The state must be observed by the leader only. Otherwise, the stale state of the follower can be reported
		// to the caller (e.g., the lease that is not yet applied is reported as absent). Moreover, if the state is observed
		// before the leadership is confirmed, and the transition is attempted after that, the renewal fails
		// spuriously, because the stamp doesn't belong to the term.
		if (raft.LeadershipTicket is not { } ticket)
			throw new NotLeaderException();

		if (await ReadStateAsync(leaseId, token) is { } current
		    && TryGetRenewalStamp(leaseId, current.Version, ticket.Term, out var renewalStamp))
			return current with { RenewalStamp = renewalStamp };

		// The lease is absent, it's observed for the first time within the current term, or the outcome of its last
		// transition is unknown. Make sure that the entries committed by the previous leaders are applied, so the state
		// is not stale. Otherwise, the lease that is not yet applied is reported as absent. The weak barrier waits for
		// the write barrier (the first entry of the term) to be applied, which implies that all the entries of the previous
		// terms are applied. The entries of the current term are not reported to their callers until applied, so observing
		// the state before them is linearizable, unless the outcome of the transition is unknown (see ReplicateAsync).
		// Then the strong barrier is applied, which waits for all the entries appended to the log, including the entry
		// of that transition. The barrier throws NotLeaderException if the leadership is lost.
		for (RenewalStamp? resolved = null;;) {
			await raft.ApplyReadBarrierAsync(ticket, resolved.HasValue ? ReadBarrierType.Strong : ReadBarrierType.Weak, token);
			if (await ReadStateAsync(leaseId, token) is not { } actual) {
				// Deleted lease
				await RemoveStampOfDeletedLeaseAsync(leaseId, token);
				return AbsentLease;
			}

			if (GetOrCreateRenewalStamp(leaseId, actual.Version, ticket.Term, resolved, out var indeterminate) is { } stamp)
				return actual with { RenewalStamp = stamp };

			resolved = indeterminate;
		}
	}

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
		   && await raft.UpdateLeaseMetadataAsync(leaseId, ownerId, version, expectedRevision, metadata, token)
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

	// Drops the tracking information of the deleted lease. If the operation that has observed the lease
	// before the deletion adds the tracking information back, it's replaced on the next observation, because the re-created
	// lease always has a greater version, or removed on the next observation of the absent lease.
	internal async ValueTask DropAsync(string leaseId, CancellationToken token) {
		await RemoveStampOfDeletedLeaseAsync(leaseId, token);
		Forget(leaseId);
	}

	// Removes the stamp only if the lease is absent after the stamp has been read. Then the stamp belongs to the deleted
	// incarnation, and its transition cannot take effect anymore, even if its outcome is unknown: the entry of the transition
	// is either applied before the deletion, or rejected, because the re-created lease always has a greater version.
	// The entry is removed as a whole, so the stamp of the re-created lease (e.g., the indeterminate one) is never removed
	// by the stale cleanup.
	private async ValueTask RemoveStampOfDeletedLeaseAsync(string leaseId, CancellationToken token) {
		while (_stamps.TryGetValue(leaseId, out var entry)
		       && await ReadLeaseAsync(leaseId, token) is null
		       && !_stamps.TryRemove(new(leaseId, entry))) {
			// The entry has been replaced concurrently, check the new one
		}
	}

	private bool TryGetRenewalStamp(string leaseId, long version, long term, out Guid stamp) {
		if (_stamps.TryGetValue(leaseId, out var entry))
			return entry.TryGetStamp(version, term, out stamp);

		stamp = Guid.Empty;
		return false;
	}

	// Returns null if the outcome of the last transition is unknown, and the strong barrier has not been applied after
	// the transition has failed. The caller must apply the strong barrier, observe the state again, and pass the returned
	// entry as resolved. Only that entry can be replaced, because the newer one can be created by another transition
	// failed after the barrier.
	private Guid? GetOrCreateRenewalStamp(string leaseId, long version, long term, RenewalStamp? resolved, out RenewalStamp indeterminate) {
		indeterminate = default;
		for (var newEntry = new RenewalStamp(version, Guid.NewGuid(), term);;) {
			// The entry must be checked and replaced as a whole. Otherwise, the stamp created concurrently
			// for the newer version or within the newer term can be replaced by the stale observation.
			if (!_stamps.TryGetValue(leaseId, out var entry)) {
				if (_stamps.TryAdd(leaseId, newEntry))
					return newEntry.Stamp;
			} else if (entry is { Status: StampStatus.Indeterminate } && entry.Term == term && entry != resolved) {
				// The entries of the previous terms are applied by the weak barrier, so the indeterminate entry
				// within the older term can be replaced
				indeterminate = entry;
				return null;
			} else if (entry.TryGetStamp(version, term, out var stamp)) {
				return stamp;
			} else if (_stamps.TryUpdate(leaseId, newEntry, entry)) {
				// The stamp is created for the older version, within the older term, or after the resolution
				return newEntry.Stamp;
			}
		}
	}

	// Returns null if the lease doesn't exist
	private async ValueTask<LeaseState<ReadOnlyMemory<byte>>?> ReadStateAsync(string leaseId, CancellationToken token)
		=> await ReadLeaseAsync(leaseId, token) is { } lease
			? new LeaseState<ReadOnlyMemory<byte>> {
				Version = lease.Version,
				CreatedAt = lease.CreatedAt,
				OwnerId = lease.OwnerId,
				TimeToLive = lease.TimeToLive,
				Metadata = lease.Metadata,
			}
			: null;

	private async ValueTask<PersistentLease?> ReadLeaseAsync(string leaseId, CancellationToken token) {
		var snapshot = await state.CaptureCurrentStateAsync(token);
		try {
			using (snapshot.RentConnection(out var connection)) {
				return connection.GetLease(leaseId).FirstOrDefault().TryGet(out var lease)
					? lease
					: null;
			}
		} finally {
			snapshot.Release();
		}
	}

	protected override ValueTask<bool> TryUpdateStateAsync(string leaseId,
		LeaseState<ReadOnlyMemory<byte>> expected,
		LeaseState<ReadOnlyMemory<byte>> update,
		CancellationToken token) {
		if (expected.Version is AbsentLeaseVersion)
			return ValueTask.FromResult(false);

		// The ticket must be captured before the in-memory renewal, so the confirmation round starts after it
		if (raft.LeadershipTicket is not { } ticket)
			return ValueTask.FromException<bool>(new NotLeaderException());

		var expectedStamp = new RenewalStamp(expected.Version, expected.RenewalStamp, ticket.Term);

		// The metadata is changed by TryUpdateMetadataAsync only, so the transitions don't replicate it
		Debug.Assert(update.Metadata.Span.SequenceEqual(expected.Metadata.Span));

		// Renewal by the same owner changes the stamp only, so it can be done in memory.
		// Any other transition (acquisition, release) increments the version
		return IsRenewal(in expected, in update)
			? RenewAsync(leaseId, expectedStamp, update.RenewalStamp, ticket, token)
			: ReplicateAsync(leaseId, expectedStamp, update, token);

		static bool IsRenewal(in LeaseState<ReadOnlyMemory<byte>> expected, in LeaseState<ReadOnlyMemory<byte>> update) {
			if (update.Version != expected.Version)
				return false;

			Debug.Assert(update.OwnerId == expected.OwnerId);
			Debug.Assert(update.CreatedAt != default); // not released
			return true;
		}
	}

	private async ValueTask<bool> RenewAsync(string leaseId,
		RenewalStamp expected,
		Guid newStamp,
		LeadershipTicket ticket,
		CancellationToken token) {
		if (!_stamps.TryUpdate(leaseId, expected with { Stamp = newStamp }, expected))
			return false;

		// The renewal is visible to the local observers immediately, but it's reported to the owner only if the leadership
		// is confirmed by the round started after the ticket has been captured. If the confirmation fails, the stamp
		// remains in memory. It's safe, because it belongs to the term of the deposed leader and is never observed
		// by the new leader. If the confirmation is canceled, the owner doesn't rely on the renewal, but the lease is
		// still held by the same owner, so the takeover is delayed only.
		await raft.EnsureLeadershipAsync(ticket, token);
		return true;
	}

	private async ValueTask<bool> ReplicateAsync(string leaseId,
		RenewalStamp expected,
		LeaseState<ReadOnlyMemory<byte>> update,
		CancellationToken token) {
		// Mark the stamp as replicating to prevent concurrent transitions. The observers never get the stamp
		// of the replicating entry (see RenewalStamp.TryGetStamp), and the replicating entry never matches the expected
		// stamp of the renewal, so the lease cannot be renewed in memory while its transition is in flight.
		var replicating = expected with { Status = StampStatus.Replicating };
		if (!_stamps.TryUpdate(leaseId, replicating, expected))
			return false;

		// The state machine increments the version of the lease on every replicated transition
		Debug.Assert(update.Version == expected.Version + 1L);

		bool result;
		try {
			result = update.CreatedAt == default // released lease has default CreatedAt
				? await raft.ReleaseLeaseAsync(leaseId, expected.Version, token)
				: await raft.AcquireLeaseAsync(leaseId, expected.Version, update.OwnerId, update.CreatedAt, token);
		} catch {
			// The outcome is unknown (e.g., the replication is canceled): the entry can be in the log already and committed
			// later. The marker is replaced atomically, so the old version cannot get a new stamp until the next observation
			// applies the strong barrier. Otherwise, the old owner can be renewed right before the transition
			// (e.g., the acquisition by another owner) takes effect.
			_stamps.TryUpdate(leaseId, replicating with { Status = StampStatus.Indeterminate }, replicating);
			throw;
		}

		// The entry is applied by ReplicateAsync, so the stamp for the new version is visible after the state.
		// If the transition is rejected by the state machine, the marker is removed, so the next observation gets
		// a new stamp, which restarts the expiration tracking. That's safe, because it delays the takeover only.
		if (result)
			_stamps.TryUpdate(leaseId, new(update.Version, update.RenewalStamp, expected.Term), replicating);
		else
			_stamps.TryRemove(new(leaseId, replicating));

		return result;
	}

	private enum StampStatus {
		// The stamp is valid for its version
		Valid = 0,

		// The transition of the lease is in flight. The stamp is not valid until the transition ends
		Replicating,

		// The outcome of the transition is unknown. The new stamp can be created after the strong barrier only
		Indeterminate,
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly record struct RenewalStamp(long Version, Guid Stamp, long Term) {
		public StampStatus Status { get; init; }

		public bool TryGetStamp(long expectedVersion, long expectedTerm, out Guid stamp) {

			switch (CompareTo(expectedVersion, expectedTerm)) {
				case 0:
					stamp = Stamp;
					return true;
				case > 0:
					// The state is stale, or its transition is in flight. The transition attempt must fail
					stamp = Guid.NewGuid();
					return true;
				default:
					stamp = Guid.Empty;
					return false;
			}
		}

		private int CompareTo(long expectedVersion, long expectedTerm) {
			var termComparison = Term.CompareTo(expectedTerm);
			if (termComparison is not 0)
				return termComparison;

			return Status switch {
				StampStatus.Replicating => 1,
				StampStatus.Indeterminate => -1, // the new stamp is required
				_ => Version.CompareTo(expectedVersion),
			};
		}
	}
}
