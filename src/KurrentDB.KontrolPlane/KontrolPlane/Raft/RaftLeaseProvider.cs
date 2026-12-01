// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNext;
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
/// cause the failed transition.
/// <para>
/// <see cref="LeaseState{TMetadata}.RenewalStamp"/> is kept in memory by the Raft leader, so the renewal by the same owner
/// doesn't produce a log entry. The stamps are valid only within the leadership term they are created in.
/// When the local node becomes a leader, the first observation of the lease gets a new stamp. As a result, the new leader
/// waits for the full TTL before taking over the lease that was not released explicitly, because it cannot see in-memory
/// renewals granted by the previous leader.
/// </para>
/// <para>
/// The in-memory renewal is reported to the owner only after the next heartbeat round confirms the leadership of the local node
/// (see <see cref="IRaftCluster.ConfirmLeadershipAsync"/>). The confirmation guarantees that no other leader could have been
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
		if (raft.LeadershipTicket is not { Term: var term })
			throw new NotLeaderException();

		if (await ReadStateAsync(leaseId, token) is not { } current) {
			// Deleted lease
			_stamps.TryRemove(leaseId, out _);
			return AbsentLease;
		}

		if (TryGetRenewalStamp(leaseId, current.Version, term, out var renewalStamp))
			return current with { RenewalStamp = renewalStamp };

		// The lease is observed for the first time within the current term. Make sure that the entries committed
		// by the previous leaders are applied, so the state is not stale.
		await raft.AuditTrail.WaitForApplyAsync(raft.AuditTrail.LastCommittedEntryIndex, token);
		if (await ReadStateAsync(leaseId, token) is not { } actual) {
			_stamps.TryRemove(leaseId, out _);
			return AbsentLease;
		}

		current = actual;

		return current with { RenewalStamp = GetOrCreateRenewalStamp(leaseId, current.Version, term) };
	}

	// Drops the tracking information of the deleted lease. If the operation that has observed the lease
	// before the deletion adds the tracking information back, it's replaced on the next observation, because the re-created
	// lease always has a greater version.
	internal void Drop(string leaseId) {
		_stamps.TryRemove(leaseId, out _);
		Forget(leaseId);
	}

	private bool TryGetRenewalStamp(string leaseId, long version, long term, out Guid stamp) {
		if (_stamps.TryGetValue(leaseId, out var entry) && entry.Term == term) {
			if (entry.Version == version) {
				stamp = entry.Stamp;
				return true;
			}

			if (entry.Version > version) {
				// The state is stale, the transition attempt must fail
				stamp = Guid.NewGuid();
				return true;
			}
		}

		stamp = Guid.Empty;
		return false;
	}

	private Guid GetOrCreateRenewalStamp(string leaseId, long version, long term) {
		for (var newEntry = new RenewalStamp(version, Guid.NewGuid(), term);;) {
			if (TryGetRenewalStamp(leaseId, version, term, out var stamp))
				return stamp;

			// The stamp is absent, or created for the older version or within another term
			if (_stamps.TryGetValue(leaseId, out var entry)
				    ? _stamps.TryUpdate(leaseId, newEntry, entry)
				    : _stamps.TryAdd(leaseId, newEntry))
				return newEntry.Stamp;
		}
	}

	// Returns null if the lease doesn't exist
	private async ValueTask<LeaseState<ReadOnlyMemory<byte>>?> ReadStateAsync(string leaseId, CancellationToken token) {
		var snapshot = await state.CaptureCurrentStateAsync(token);
		try {
			using (snapshot.RentConnection(out var connection)) {
				return connection.GetLease(leaseId).FirstOrDefault().TryGet(out var lease)
					? new LeaseState<ReadOnlyMemory<byte>> {
						Version = lease.Version,
						CreatedAt = lease.CreatedAt,
						OwnerId = lease.OwnerId,
						TimeToLive = lease.TimeToLive,
						Metadata = lease.Metadata,
					}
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

		// Renewal by the same owner changes the stamp only, so it can be done in memory.
		// Any other transition (acquisition, release, renewal with the metadata update) increments the version
		return IsRenewal(in expected, in update)
			? RenewAsync(leaseId, expectedStamp, update.RenewalStamp, ticket, token)
			: ReplicateAsync(leaseId, expectedStamp, update, token);

		static bool IsRenewal(in LeaseState<ReadOnlyMemory<byte>> expected, in LeaseState<ReadOnlyMemory<byte>> update) {
			if (update.Version != expected.Version)
				return false;

			Debug.Assert(update.OwnerId == expected.OwnerId);
			Debug.Assert(update.CreatedAt != default); // not released
			Debug.Assert(update.Metadata.Span.SequenceEqual(expected.Metadata.Span));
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
		await raft.ConfirmLeadershipAsync(ticket, token);
		return true;
	}

	private async ValueTask<bool> ReplicateAsync(string leaseId,
		RenewalStamp expected,
		LeaseState<ReadOnlyMemory<byte>> update,
		CancellationToken token) {
		// Invalidate the expected stamp before replication to prevent concurrent in-memory renewals.
		// If the replication is not completed successfully, the next observation gets the pending stamp, which restarts
		// the expiration tracking. That's safe, because it delays the takeover only.
		var pending = expected with { Stamp = Guid.NewGuid() };
		if (!_stamps.TryUpdate(leaseId, pending, expected))
			return false;

		var result = update.CreatedAt == default // released lease has default CreatedAt
			? await raft.ReleaseLeaseAsync(leaseId, expected.Version, update.Version, update.Metadata, token)
			: await raft.AcquireLeaseAsync(leaseId, expected.Version, update.Version, update.OwnerId, update.CreatedAt, update.Metadata, token);

		// The entry is applied by ReplicateAsync, so the stamp for the new version is visible after the state
		if (result)
			_stamps.TryUpdate(leaseId, pending with { Version = update.Version, Stamp = update.RenewalStamp }, pending);

		return result;
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly record struct RenewalStamp(long Version, Guid Stamp, long Term);
}
