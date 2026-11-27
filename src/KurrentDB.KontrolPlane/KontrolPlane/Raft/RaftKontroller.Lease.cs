// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Threading;
using DotNext.Threading.Leases;
using Timeout = DotNext.Threading.Timeout;

namespace KurrentDB.KontrolPlane.Raft;

using StateMachine.LogEntries;
using StateMachine.Queries.Leases;

partial class RaftKontroller : ILeaseManager {
	private readonly RaftLeaseProvider _leases;

	ILeaseManager IKontroller.LeaseManager => this;

	async ValueTask<bool> ILeaseManager.TryAddAsync(string leaseId, TimeSpan timeToLive, ReadOnlyMemory<byte> metadata, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		Timeout.Validate(timeToLive);

		if (timeToLive < _minLeaseTimeToLive)
			throw new ArgumentOutOfRangeException(nameof(timeToLive), timeToLive,
				$"Lease TTL must be at least {_minLeaseTimeToLive} to allow the renewal confirmed by the Raft heartbeat round");

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _raft.CreateLeaseAsync(leaseId, timeToLive, metadata, tokenSource.Token);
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

	async ValueTask<bool> ILeaseManager.RemoveAsync(string leaseId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			if (!await _raft.DeleteLeaseAsync(leaseId, tokenSource.Token))
				return false;

			// The provider keeps tracking info for the lease until it observes the lease released.
			// The deleted lease is observed as released, so the tracking info is dropped.
			await _leases.ObserveAsync(leaseId, tokenSource.Token);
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

	// Returns default value if the lease doesn't exist or taken by another owner
	async ValueTask<LeaseInfoWithMetadata?> ILeaseManager.TryAcquireAsync(string leaseId, Guid ownerId, CancellationToken token) {
		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.TryAcquireAsync(leaseId, ownerId, tokenSource.Token) is { } result
			       && result.TryGetLeaseInfo(out var info)
				? new(info, result.State.Metadata)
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

	async ValueTask<LeaseInfo?> ILeaseManager.TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token) {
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

	async ValueTask<LeaseInfo?> ILeaseManager.TryRenewAsync(string leaseId, Guid ownerId, ReadOnlyMemory<byte> metadata, CancellationToken token) {
		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.TryRenewAsync(leaseId, ownerId, reacquire: false, metadata, ReplaceMetadata, tokenSource.Token) is { } result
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

		static ValueTask<ReadOnlyMemory<byte>> ReplaceMetadata(ReadOnlyMemory<byte> newMetadata,
			ReadOnlyMemory<byte> oldMetadata,
			CancellationToken token)
			=> ValueTask.FromResult(newMetadata);
	}

	async ValueTask<bool> ILeaseManager.TryReleaseAsync(string leaseId, Guid ownerId, CancellationToken token) {
		var tokenSource = _multiplexer.Combine(token, _lifecycleToken);
		try {
			return await _leases.ReleaseAsync(leaseId, ownerId, tokenSource.Token) is not null;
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
