// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Runtime.InteropServices;
using DotNext.Threading;
using DotNext.Threading.Leases;

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Represents the consumer of the distributed lease managed by the Kontrol Plane.
/// </summary>
/// <remarks>
/// The lease must be created by <see cref="ILeaseProvider.AddAsync"/> before it can be acquired.
/// Every instance of the consumer represents a unique owner of the lease.
/// </remarks>
public sealed class KPlaneLeaseConsumer : LeaseConsumer {
	private readonly ILeaseProvider _client;

	// The metadata, its revision, and the version of the acquisition that has obtained them are accessed atomically,
	// because the acquisition and the update can run concurrently with the getters and with each other
	private Atomic<MetadataWithRevision> _metadata;

	/// <summary>
	/// Initializes a new consumer of the lease.
	/// </summary>
	/// <param name="client">The lease client.</param>
	/// <param name="leaseId">The identifier of the lease.</param>
	/// <param name="provider">The time provider.</param>
	internal KPlaneLeaseConsumer(ILeaseProvider client, string leaseId, TimeProvider? provider = null)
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
	public ReadOnlyMemory<byte> Metadata => _metadata.Read<ReadOnlyMemory<byte>, MetadataWithRevision>();

	/// <summary>
	/// Gets the revision of the metadata.
	/// </summary>
	/// <remarks>
	/// The revision is obtained on the last successful acquisition, or returned by the last successful
	/// <see cref="TryUpdateMetadataAsync"/>. It's expected by the next update.
	/// </remarks>
	public long MetadataRevision => _metadata.Read<long, MetadataWithRevision>();

	/// <summary>
	/// Tries to replace the metadata of the lease held by this consumer.
	/// </summary>
	/// <remarks>
	/// The update is made within the current ownership epoch identified by <see cref="LeaseConsumer.Version"/>,
	/// at <see cref="MetadataRevision"/>. It doesn't change the version and doesn't renew the lease.
	/// The updates must not run concurrently. If the outcome of the update is unknown (e.g., it's canceled),
	/// the same update must be repeated before the next one; otherwise, the next update can be rejected.
	/// </remarks>
	/// <param name="metadata">The new metadata. The consumer keeps the reference to it, so it must not be modified in-place.</param>
	/// <param name="token">The token that can be used to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> if the metadata is replaced; <see langword="false"/> if the lease is not held by this consumer,
	/// it's expired, the metadata revision has been changed by another update, or the lease has been acquired again
	/// while the update was in flight. In the last case, the update can be applied, but its ownership epoch has ended,
	/// so <see cref="Metadata"/> and <see cref="MetadataRevision"/> keep the values obtained by the newer acquisition.
	/// </returns>
	/// <exception cref="OperationCanceledException">The operation has been canceled.</exception>
	public async ValueTask<bool> TryUpdateMetadataAsync(ReadOnlyMemory<byte> metadata, CancellationToken token = default) {
		// The version and the revision are taken from the same snapshot, so they always refer to the same acquisition
		var expected = _metadata.Value;
		if (await _client.TryUpdateMetadataAsync(LeaseId, OwnerId, expected.FencingToken, expected.Revision, metadata, token)
		    is not { } revision)
			return false;

		// The response can be delayed until the lease is taken over and acquired again by this consumer. Then the cached
		// metadata is newer than the update (e.g., written by another owner in the meantime), so it must not be replaced
		unsafe {
			return _metadata.CompareAndSet(&AreSame,
				expected,
				new(metadata, revision, expected.FencingToken));
		}

		// The version and the revision identify the metadata, because the revision is unique within the ownership epoch
		static bool AreSame(in MetadataWithRevision x, in MetadataWithRevision y)
			=> x.FencingToken == y.FencingToken && x.Revision == y.Revision;
	}

	/// <inheritdoc/>
	protected override async ValueTask<AcquisitionResult?> TryAcquireCoreAsync(CancellationToken token = default) {
		LeaseInfoWithMetadata result;
		try {
			result = await _client.AcquireAsync(LeaseId, OwnerId, token);
		} catch (LeaseUnavailableException) {
			return null;
		}

		_metadata.Value = new(result.Metadata, result.MetadataRevision, result.LeaseInfo.Version);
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
	// Only the known ownership epoch is released, so the repeated request cannot release the next epoch of the same owner.
	// The known version can be stale, e.g., if the repeated acquisition has succeeded, but its response is not received
	// because of the cancellation. Then the release fails, and the lease is taken over after its time-to-live elapses.
	protected override ValueTask<long?> ReleaseCoreAsync(CancellationToken token)
		=> _client.TryReleaseAsync(LeaseId, OwnerId, Version, token);

	// The remaining time is measured by the consumer from the moment the request has been sent
	private static AcquisitionResult ToAcquisitionResult(in LeaseInfo info) => new() {
		Version = info.Version,
		TimeToLive = info.RemainingTime,
	};

	[StructLayout(LayoutKind.Auto)]
	private readonly struct MetadataWithRevision(in ReadOnlyMemory<byte> value, long revision, long fencingToken)
		: Atomic<MetadataWithRevision>.IFieldReference<long>,
			Atomic<MetadataWithRevision>.IFieldReference<ReadOnlyMemory<byte>> {
		public readonly ReadOnlyMemory<byte> Value = value;
		public readonly long Revision = revision;
		public readonly long FencingToken = fencingToken; // the version of the acquisition that has obtained the metadata

		static ref readonly long Atomic<MetadataWithRevision>.IFieldReference<long>.GetReference(
			in MetadataWithRevision value)
			=> ref value.Revision;

		static ref readonly ReadOnlyMemory<byte> Atomic<MetadataWithRevision>.IFieldReference<ReadOnlyMemory<byte>>.
			GetReference(
				in MetadataWithRevision value)
			=> ref value.Value;
	}
}
