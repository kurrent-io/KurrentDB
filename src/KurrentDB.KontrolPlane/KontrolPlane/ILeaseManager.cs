// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Represents distributed lease manager.
/// </summary>
/// <remarks>
/// The lease must be created explicitly by <see cref="TryAddAsync"/> before it can be acquired.
/// At most one owner holds the lease at a time. The owner is identified by <see cref="Guid"/> that must be unique
/// across all the consumers of the lease. Acquisition, renewal, and release don't require the actual version of the lease,
/// so these operations can be retried safely by the same owner if the response is lost.
/// <para>
/// <see cref="LeaseInfo.Version"/> is incremented by every acquisition, release, and renewal with the metadata update,
/// so it can be used as a fencing token. The renewal without the metadata update doesn't change the version.
/// </para>
/// <para>
/// <see cref="LeaseInfo.RemainingTime"/> is the time-to-live remaining at the moment the operation completes.
/// The owner should measure it from the moment it has sent the request, so the owner's view of the expiration
/// is never later than the view of the lease manager. The owner must renew the lease well before the remaining time elapses,
/// because the renewal is not immediate: it waits for the confirmation of the leadership by the cluster.
/// </para>
/// <para>
/// The lease that is not released explicitly can be taken over by another owner only after its time-to-live elapses.
/// When the Kontrol Plane leader changes, the new leader tracks the time-to-live from its own observation of the lease,
/// so the takeover can be delayed by up to the full time-to-live.
/// </para>
/// <para>
/// All the methods must be called on the Kontrol Plane leader; otherwise, they throw <see cref="LeadershipRequiredException"/>.
/// The methods prefixed with <c>Try</c> return <see langword="null"/> or <see langword="false"/> if the transition is not
/// possible, including the case when the lease has been changed concurrently. The caller can retry such an operation.
/// </para>
/// </remarks>
public interface ILeaseManager {
	/// <summary>
	/// Creates a new lease.
	/// </summary>
	/// <remarks>
	/// The created lease is released, so it can be acquired immediately. The version of the re-created lease
	/// is always greater than the version of the deleted one.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="timeToLive">
	/// The time-to-live of the lease. It must be large enough to give the owner time to renew the lease;
	/// the minimum value depends on the Raft heartbeat period. To keep the lease when the Kontrol Plane leader changes,
	/// it should be several times larger than the Raft election timeout.
	/// </param>
	/// <param name="metadata">The metadata associated with the lease.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns><see langword="true"/> if the lease is created; <see langword="false"/> if the lease already exists.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="timeToLive"/> is less than the minimum allowed value.</exception>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<bool> TryAddAsync(string leaseId, TimeSpan timeToLive, ReadOnlyMemory<byte> metadata, CancellationToken token = default);

	/// <summary>
	/// Deletes the lease.
	/// </summary>
	/// <remarks>
	/// The lease is deleted regardless of its owner. The current owner is not notified: its renewal fails.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns><see langword="true"/> if the lease is deleted; <see langword="false"/> if the lease doesn't exist.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<bool> RemoveAsync(string leaseId, CancellationToken token = default);

	/// <summary>
	/// Tries to acquire the lease.
	/// </summary>
	/// <remarks>
	/// The lease can be acquired if it's released, expired, or already held by the same owner.
	/// Every successful acquisition increments the version of the lease, even if the lease is already held by the same owner.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The acquired lease with its metadata; or <see langword="null"/> if the lease doesn't exist, it's held by another owner,
	/// or it has been changed concurrently.
	/// </returns>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<LeaseInfoWithMetadata?> TryAcquireAsync(string leaseId, Guid ownerId, CancellationToken token = default);

	/// <summary>
	/// Tries to renew the lease held by the specified owner.
	/// </summary>
	/// <remarks>
	/// The renewal doesn't change the version of the lease, and it's not written to the Raft log. It completes
	/// when the next Raft heartbeat round confirms the leadership of the local node, which can take up to the heartbeat period
	/// plus the duration of the round.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The renewed lease; or <see langword="null"/> if the lease doesn't exist, it's not held by <paramref name="ownerId"/>,
	/// it's expired, or it has been changed concurrently. The expired lease must be acquired again.
	/// </returns>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader, or it has lost its leadership.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<LeaseInfo?> TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token = default);

	/// <summary>
	/// Tries to renew the lease held by the specified owner and replace its metadata.
	/// </summary>
	/// <remarks>
	/// Unlike <see cref="TryRenewAsync(string, Guid, CancellationToken)"/>, the renewal increments the version of the lease,
	/// even if the new metadata is the same as the current one, and it's written to the Raft log.
	/// The owner must use the returned version as a new fencing token.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="metadata">The new metadata associated with the lease.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The renewed lease; or <see langword="null"/> if the lease doesn't exist, it's not held by <paramref name="ownerId"/>,
	/// it's expired, or it has been changed concurrently. The expired lease must be acquired again.
	/// </returns>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<LeaseInfo?> TryRenewAsync(string leaseId, Guid ownerId, ReadOnlyMemory<byte> metadata, CancellationToken token = default);

	/// <summary>
	/// Tries to release the lease held by the specified owner.
	/// </summary>
	/// <remarks>
	/// The released lease can be acquired by another owner immediately, without waiting for its time-to-live.
	/// The expired lease can be released by its last owner if it's not yet acquired by another owner.
	/// The release increments the version of the lease and preserves its metadata.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> if the lease is released; <see langword="false"/> if the lease doesn't exist,
	/// it's not held by <paramref name="ownerId"/>, or it has been changed concurrently.
	/// </returns>
	/// <exception cref="LeadershipRequiredException">The local node is not the Kontrol Plane leader.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The lease manager has been disposed.</exception>
	ValueTask<bool> TryReleaseAsync(string leaseId, Guid ownerId, CancellationToken token = default);
}
