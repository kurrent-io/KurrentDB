// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using DotNext.Threading;
using DotNext.Threading.Leases;

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Represents the consumer of the distributed lease managed by the Kontrol Plane.
/// </summary>
/// <remarks>
/// The lease must be created by <see cref="ILeaseProvider.TryAddAsync"/> before it can be acquired.
/// Every instance of the consumer represents a unique owner of the lease.
/// </remarks>
public sealed class KontrolPlaneLeaseConsumer : LeaseConsumer {
	private readonly ILeaseProvider _client;

	// The metadata is accessed atomically, because the acquisition and the update can run concurrently with the getter
	private Atomic<ReadOnlyMemory<byte>> _metadata;

	/// <summary>
	/// Initializes a new consumer of the lease.
	/// </summary>
	/// <param name="client">The lease client.</param>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="provider">The time provider.</param>
	internal KontrolPlaneLeaseConsumer(ILeaseProvider client, string leaseId, TimeProvider? provider = null)
		: base(provider) {
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(leaseId);

		_client = client;
		LeaseId = leaseId;
		OwnerId = Guid.NewGuid();
	}

	/// <summary>
	/// Gets the identifier of the lease.
	/// </summary>
	public string LeaseId { get; }

	/// <summary>
	/// Gets the identifier of the owner represented by this consumer.
	/// </summary>
	public Guid OwnerId { get; }

	/// <summary>
	/// Gets the metadata of the lease.
	/// </summary>
	/// <remarks>
	/// The metadata is obtained on the last successful acquisition, or set by the last successful
	/// <see cref="TryUpdateMetadataAsync"/>.
	/// </remarks>
	public ReadOnlyMemory<byte> Metadata => _metadata.Value;

	/// <summary>
	/// Tries to replace the metadata of the lease held by this consumer.
	/// </summary>
	/// <remarks>
	/// The update is made within the current ownership epoch identified by <see cref="LeaseConsumer.Version"/>.
	/// It doesn't change the version and doesn't renew the lease. The update can be repeated safely if it fails
	/// because of the lost response.
	/// </remarks>
	/// <param name="metadata">The new metadata. The consumer keeps the reference to it, so it must not be modified in-place.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> if the metadata is replaced; <see langword="false"/> if the lease is not held by this consumer,
	/// or it's expired.
	/// </returns>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	public async ValueTask<bool> TryUpdateMetadataAsync(ReadOnlyMemory<byte> metadata, CancellationToken token = default) {
		if (!await _client.TryUpdateMetadataAsync(LeaseId, OwnerId, Version, metadata, token))
			return false;

		_metadata.Value = metadata;
		return true;
	}

	/// <inheritdoc/>
	protected override async ValueTask<AcquisitionResult?> TryAcquireCoreAsync(CancellationToken token = default) {
		if (await _client.TryAcquireAsync(LeaseId, OwnerId, token) is not { } result)
			return null;

		_metadata.Value = result.Metadata;
		return ToAcquisitionResult(result.LeaseInfo);
	}

	/// <inheritdoc/>
	protected override async ValueTask<AcquisitionResult?> TryRenewCoreAsync(CancellationToken token) {
		var info = await _client.TryRenewAsync(LeaseId, OwnerId, token).ConfigureAwait(false);
		return info.HasValue
			? ToAcquisitionResult(in Nullable.GetValueRefOrDefaultRef(in info))
			: null;
	}

	/// <inheritdoc/>
	protected override async ValueTask<long?> ReleaseCoreAsync(CancellationToken token) {
		// The successful release means that the lease was held by this owner at the last known version,
		// because only the owner can change the version of the held lease. The release increments the version by one.
		// If the response is lost, the client repeats the request that reports false, so the version is not guessed.
		var currentVersion = Version;
		return await _client.TryReleaseAsync(LeaseId, OwnerId, token)
			? currentVersion + 1L
			: null;
	}

	// The remaining time is measured by the consumer from the moment the request has been sent
	private static AcquisitionResult ToAcquisitionResult(in LeaseInfo info) => new() {
		Version = info.Version,
		TimeToLive = info.RemainingTime,
	};
}
