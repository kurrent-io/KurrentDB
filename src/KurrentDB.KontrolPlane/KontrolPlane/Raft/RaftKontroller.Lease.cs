// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Threading;
using DotNext.Threading.Leases;
using Timeout = DotNext.Threading.Timeout;

namespace KurrentDB.KontrolPlane.Raft;

using StateMachine.LogEntries;
using StateMachine.Queries.Leases;

// Implementation of the leases on top of the Raft-replicated state machine:
// - All the methods must be called on the Raft leader; otherwise, they throw LeadershipRequiredException.
// - Creation, deletion, acquisition, release, and metadata update are written to the Raft log.
// - Renewal is not written to the Raft log. It's kept in memory by the leader (see RaftLeaseProvider),
//   and completes when the next Raft heartbeat round confirms the leadership of the local node. Thus, its latency is up to
//   the heartbeat period plus the duration of the round.
// - The minimum TTL is the heartbeat period plus the duration of the round (approximated by ConnectTimeout), otherwise the lease
//   cannot be renewed. To keep the lease when the Raft leader changes, TTL should be several times larger than the election timeout.
// - The new leader cannot see the in-memory renewals granted by the previous leader, so it tracks TTL from its own
//   observation of the lease. As a result, the takeover of the lease that is not released explicitly can be delayed
//   by up to the full TTL after the leader change.
partial class RaftKontroller : ILeaseManager {
	private readonly RaftLeaseProvider _leases;

	ILeaseManager IKontroller.LeaseManager => this;

	async ValueTask<long> ILeaseProvider.AddAsync(string leaseId, TimeSpan timeToLive, ReadOnlyMemory<byte> metadata, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(leaseId.Length, ILeaseProvider.MaxLeaseIdLength, nameof(leaseId));
		Timeout.Validate(timeToLive);

		if (timeToLive < _minLeaseTimeToLive)
			throw new ArgumentOutOfRangeException(nameof(timeToLive), timeToLive,
				$"Lease TTL must be at least {_minLeaseTimeToLive} to allow the renewal confirmed by the Raft heartbeat round");

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			var (incarnation, created) = await _raft.CreateLeaseAsync(leaseId, timeToLive, metadata, tokenSource.Token);
			return created ? incarnation : throw new LeaseAlreadyExistsException(leaseId, incarnation);
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	async ValueTask<bool> ILeaseProvider.RemoveAsync(string leaseId, long? incarnation, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		if (incarnation.HasValue)
			ArgumentOutOfRangeException.ThrowIfNegative(incarnation.GetValueOrDefault(), nameof(incarnation));

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			if (!await _raft.DeleteLeaseAsync(leaseId, incarnation, tokenSource.Token))
				return false;

			// The provider keeps tracking info for the lease until it observes the lease released.
			// The lease is deleted, so the tracking info can be dropped without the observation.
			// The result of the deletion doesn't depend on whether the lease was tracked by this node.
			// The lifecycle token is used, because the lease is already deleted, and the cancellation by the caller
			// must not report the outcome as unknown
			await _leases.DropAsync(leaseId, _lifecycleToken);
			return true;
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	// Returns default value if the lease is taken by another owner, or throws LeaseNotFoundException if the lease doesn't exist
	async ValueTask<LeaseInfoWithMetadata> ILeaseProvider.AcquireAsync(string leaseId, Guid ownerId, CancellationToken token) {
		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			// The observed metadata can be stale, see RaftLeaseProvider.TryReadMetadataAsync. If the lease has been changed
			// after the acquisition (released, deleted, or acquired again), the actual metadata of the acquired epoch is unknown.
			// The observed one cannot be reported instead: the caller doesn't know that the epoch is superseded until
			// its next renewal, so it can do work based on the metadata of another epoch, accepted by the resources
			// that haven't seen the newer fencing token. The epoch is over anyway, so the acquisition is reported as failed.
			if (await _leases.TryAcquireAsync(leaseId, ownerId, tokenSource.Token) is { } result
			    && result.TryGetLeaseInfo(out var info)
			    && await _leases.TryReadMetadataAsync(leaseId, info.Version, tokenSource.Token) is (var metadata, var revision))
				return new(info, metadata, revision);

			// The acquisition of the lease held by another owner can be retried later, while the absent lease cannot be acquired.
			// The lease provider doesn't distinguish these cases, so the existence is checked after the failure.
			// The time-to-live allows the caller to choose the delay before the next attempt
			throw await _leases.TryGetTimeToLiveAsync(leaseId, tokenSource.Token) is { } timeToLive
				? new LeaseUnavailableException(leaseId, timeToLive)
				: new LeaseNotFoundException(leaseId);
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	async ValueTask<LeaseInfo?> ILeaseProvider.TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token) {
		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.TryRenewAsync(leaseId, ownerId, reacquire: false, tokenSource.Token) is { } result
			       && result.TryGetLeaseInfo(out var info)
				? info
				: null;
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	async ValueTask<long?> ILeaseProvider.TryUpdateMetadataAsync(string leaseId,
		Guid ownerId,
		long version,
		long expectedRevision,
		ReadOnlyMemory<byte> metadata,
		CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
		if (ownerId == Guid.Empty)
			throw new ArgumentException("The owner identifier must not be empty", nameof(ownerId));

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.TryUpdateMetadataAsync(leaseId, ownerId, version, expectedRevision, metadata, tokenSource.Token);
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	async ValueTask<long?> ILeaseProvider.TryReleaseAsync(string leaseId, Guid ownerId, long version, CancellationToken token) {
		ArgumentOutOfRangeException.ThrowIfNegative(version);

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.ReleaseAsync(leaseId, ownerId, version, tokenSource.Token);
		} catch (NotLeaderException e) {
			throw new LeadershipRequiredException(e);
		} catch (OperationCanceledException e) when (e.CausedBy(tokenSource, _lifecycleToken)) {
			throw new ObjectDisposedException(e.Message, e);
		} catch (OperationCanceledException e) when (e.CancellationToken == tokenSource.Token) {
			throw new OperationCanceledException(e.Message, e, tokenSource.CancellationOrigin);
		} finally {
			await tokenSource.DisposeAsync();
		}
	}

	// The new leader cannot see the in-memory renewals granted by the previous leader, so it waits for the full TTL
	// from its first observation of the lease before the lease can be taken over. Observe all the held leases
	// as soon as the local node becomes the leader to start TTL tracking as early as possible.
	// The released leases are not observed, because they can be acquired immediately.
	private async ValueTask ObserveLeasesAsync(CancellationToken token) {
		var leases = new List<string>();
		var snapshot = await _state.CaptureCurrentStateAsync(token);
		try {
			using (snapshot.RentConnection(out var connection)) {
				foreach (var leaseId in connection.GetHeldLeases()) {
					leases.Add(leaseId);
				}
			}
		} finally {
			snapshot.Release();
		}

		foreach (var leaseId in leases) {
			await _leases.ObserveAsync(leaseId, token);
		}

		_logger.Debug("KPlane leader started tracking {Count} leases", leases.Count);
	}


}

file static class LeaseAcquisitionResultExtensions {
	public static bool TryGetLeaseInfo(this in LeaseAcquisitionResult<ReadOnlyMemory<byte>> result, out LeaseInfo info) {
		// The consumer measures TTL from the moment it has sent the request, so the remaining time is reported
		// instead of the original TTL
		if (result.Expiration.TryGetRemainingTime(out var remainingTime) && remainingTime > TimeSpan.Zero) {
			info = new(result.State.Version, remainingTime);
			return true;
		}

		info = default;
		return false;
	}
}
