// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Represents the provider of distributed leases.
/// </summary>
/// <remarks>
/// The lease must be created explicitly by <see cref="AddAsync"/> before it can be acquired.
/// At most one owner holds the lease at a time. The owner is identified by <see cref="Guid"/> that must be unique
/// across all the consumers of the lease. Acquisition and renewal don't require the actual version of the lease,
/// so these operations can be repeated safely by the same owner if the response is lost. The metadata update and the release
/// require the version returned by the acquisition, so their repeated requests cannot affect the next ownership epoch
/// of the same owner. The repeated creation, deletion, or release can report the failure if the first attempt has succeeded.
/// <para>
/// <see cref="LeaseInfo.Version"/> is incremented by every acquisition and release, so it identifies the ownership epoch
/// and can be used as a fencing token. The renewal and the metadata update don't change the version.
/// </para>
/// <para>
/// <see cref="LeaseInfo.RemainingTime"/> is the time-to-live remaining at the moment the operation completes.
/// The owner must measure it from the moment it has sent the request, so the owner's view of the expiration
/// is never later than the view of the provider. The owner must renew the lease well before the remaining time elapses,
/// because the latency of the renewal depends on the implementation.
/// </para>
/// <para>
/// The lease that is not released explicitly can be taken over by another owner only after its time-to-live elapses.
/// The provider never allows the takeover earlier, but it can delay the takeover by up to the full time-to-live,
/// e.g., when it fails over.
/// </para>
/// </remarks>
public interface ILeaseProvider {
	/// <summary>
	/// The maximum length of the lease identifier, in characters.
	/// </summary>
	/// <remarks>
	/// The identifier is small enough, so the size limit of the request can be exceeded by the metadata only.
	/// </remarks>
	public const int MaxLeaseIdLength = 1024;

	/// <summary>
	/// Creates a new lease.
	/// </summary>
	/// <remarks>
	/// The created lease is released, so it can be acquired immediately. The version of the re-created lease
	/// is always greater than the version of the deleted one.
	/// <para>
	/// The lease gets the incarnation that never changes during its lifetime, and it's unique across the re-creations
	/// of the lease with the same identifier. It can be passed to <see cref="RemoveAsync"/>, so the repeated deletion
	/// cannot delete the re-created lease.
	/// </para>
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="timeToLive">
	/// The time-to-live of the lease. It must be large enough to give the owner time to renew the lease;
	/// the minimum value is defined by the implementation.
	/// </param>
	/// <param name="metadata">The metadata associated with the lease.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>The incarnation of the created lease.</returns>
	/// <exception cref="LeaseAlreadyExistsException">The lease already exists.</exception>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// The length of <paramref name="leaseId"/> is greater than <see cref="MaxLeaseIdLength"/>.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// <paramref name="timeToLive"/> is less than the minimum allowed value;
	/// or <paramref name="metadata"/> exceeds the size limit of the implementation (<see cref="ArgumentException.ParamName"/>
	/// is <c>metadata</c>).
	/// </exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<long> AddAsync(string leaseId, TimeSpan timeToLive, ReadOnlyMemory<byte> metadata, CancellationToken token = default);

	/// <summary>
	/// Deletes the lease.
	/// </summary>
	/// <remarks>
	/// The lease is deleted regardless of its owner. The current owner is not notified: its renewal fails.
	/// <para>
	/// If <paramref name="incarnation"/> is specified, only that incarnation of the lease is deleted. Otherwise, the deletion
	/// is not safe to repeat: if the lease is re-created after the original deletion, the repeated one deletes
	/// the re-created lease.
	/// </para>
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="incarnation">
	/// The incarnation of the lease returned by <see cref="AddAsync"/> or reported by <see cref="LeaseAlreadyExistsException"/>;
	/// or <see langword="null"/> to delete the lease regardless of its incarnation.
	/// </param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> if the lease is deleted; <see langword="false"/> if the lease doesn't exist,
	/// or its incarnation doesn't match <paramref name="incarnation"/>.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="incarnation"/> is negative.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<bool> RemoveAsync(string leaseId, long? incarnation, CancellationToken token = default);

	/// <summary>
	/// Acquires the lease.
	/// </summary>
	/// <remarks>
	/// The lease can be acquired if it's released, expired, or already held by the same owner.
	/// Every successful acquisition increments the version of the lease, even if the lease is already held by the same owner.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>The acquired lease with its metadata and the metadata revision.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="ownerId"/> is <see cref="Guid.Empty"/>.</exception>
	/// <exception cref="LeaseNotFoundException">The lease doesn't exist.</exception>
	/// <exception cref="LeaseUnavailableException">
	/// The lease is held by another owner, or it has been changed concurrently. The caller can retry the acquisition later.
	/// </exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<LeaseInfoWithMetadata> AcquireAsync(string leaseId, Guid ownerId, CancellationToken token = default);

	/// <summary>
	/// Tries to renew the lease held by the specified owner.
	/// </summary>
	/// <remarks>
	/// The renewal doesn't change the version of the lease.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The renewed lease; or <see langword="null"/> if the lease doesn't exist, it's not held by <paramref name="ownerId"/>,
	/// it's expired, or it has been changed concurrently. The expired lease must be acquired again.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="ownerId"/> is <see cref="Guid.Empty"/>.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<LeaseInfo?> TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token = default);

	/// <summary>
	/// Tries to replace the metadata of the lease held by the specified owner.
	/// </summary>
	/// <remarks>
	/// The update doesn't change the version of the lease and doesn't renew it. It succeeds only if the lease is held
	/// by <paramref name="ownerId"/> at <paramref name="version"/>, so the update made within the previous ownership epoch
	/// of the same owner is rejected. Within the same epoch, the updates are ordered by the metadata revision:
	/// the update is applied only at <paramref name="expectedRevision"/>, and it increments the revision. So the stale update
	/// (e.g., the delayed attempt of the canceled request) cannot overwrite the newer one.
	/// <para>
	/// The update can be repeated with the same metadata and the same expected revision if its outcome is unknown
	/// (e.g., the response is lost, or the request is canceled). The repeated update succeeds and returns the same
	/// revision even if the original one has been applied. The owner must repeat the update with the unknown outcome
	/// before making the next one; otherwise, the next update can be rejected.
	/// </para>
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="version">The version of the lease obtained on the acquisition.</param>
	/// <param name="expectedRevision">
	/// The metadata revision obtained on the acquisition, or returned by the last successful update.
	/// </param>
	/// <param name="metadata">The new metadata associated with the lease.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The new metadata revision; or <see langword="null"/> if the lease doesn't exist,
	/// it's not held by <paramref name="ownerId"/> at <paramref name="version"/>, it's expired,
	/// or the metadata revision doesn't match <paramref name="expectedRevision"/>.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// The length of <paramref name="leaseId"/> is greater than <see cref="MaxLeaseIdLength"/>;
	/// or <paramref name="expectedRevision"/> is negative.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// <paramref name="ownerId"/> is <see cref="Guid.Empty"/>;
	/// or <paramref name="metadata"/> exceeds the size limit of the implementation (<see cref="ArgumentException.ParamName"/>
	/// is <c>metadata</c>).
	/// </exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<long?> TryUpdateMetadataAsync(string leaseId, Guid ownerId, long version, long expectedRevision,
		ReadOnlyMemory<byte> metadata, CancellationToken token = default);

	/// <summary>
	/// Tries to release the lease held by the specified owner.
	/// </summary>
	/// <remarks>
	/// The released lease can be acquired by another owner immediately, without waiting for its time-to-live.
	/// The expired lease can be released by its last owner if it's not yet acquired by another owner.
	/// The release increments the version of the lease and preserves its metadata.
	/// Only the ownership epoch identified by <paramref name="version"/> is released, so the repeated request
	/// (e.g., if the response is lost) cannot release the lease acquired again by the same owner after the original request.
	/// </remarks>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="ownerId">The identifier of the owner.</param>
	/// <param name="version">The version of the lease returned by the acquisition.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// The version of the released lease; or <see langword="null"/> if the lease doesn't exist,
	/// it's not held by <paramref name="ownerId"/> at <paramref name="version"/>, or it has been changed concurrently.
	/// </returns>
	/// <exception cref="ArgumentNullException"><paramref name="leaseId"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="ownerId"/> is <see cref="Guid.Empty"/>.</exception>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is negative.</exception>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	/// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
	ValueTask<long?> TryReleaseAsync(string leaseId, Guid ownerId, long version, CancellationToken token = default);
}
