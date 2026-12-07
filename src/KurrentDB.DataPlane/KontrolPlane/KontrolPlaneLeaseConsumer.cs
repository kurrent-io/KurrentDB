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

	// The metadata is accessed atomically, because the renewal can run concurrently with the setter, e.g., by ExecuteAsync
	private Atomic<MetadataState> _metadata;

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
	/// Gets a value indicating that <see cref="Metadata"/> cannot be updated by this consumer.
	/// </summary>
	public bool IsMetadataReadOnly {
		get;
		init;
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
	/// Gets or sets the metadata of the lease.
	/// </summary>
	/// <remarks>
	/// The getter returns the metadata obtained on the last successful acquisition, or the value assigned by the setter.
	/// The assigned value is written by the next renewal, which increments <see cref="LeaseConsumer.Version"/>.
	/// If the renewal fails, the value is written by the subsequent renewal. The value that is not yet written
	/// is discarded by the acquisition, because the metadata may have been changed by another owner.
	/// The setter doesn't copy the value. The caller must not modify the assigned memory in-place until it's written
	/// by the successful renewal, i.e., until <see cref="LeaseConsumer.Version"/> is incremented. Otherwise,
	/// the modification may be lost, or the partially modified value may be written.
	/// </remarks>
	/// <exception cref="NotSupportedException">The setter is called, but <see cref="IsMetadataReadOnly"/> is <see langword="true"/>.</exception>
	public ReadOnlyMemory<byte> Metadata {
		get => _metadata.Value.Value;
		set => _metadata.Write(IsMetadataReadOnly
			? throw new NotSupportedException("The metadata is read-only")
			: new(value, IsPending: true));
	}

	/// <inheritdoc/>
	protected override async ValueTask<AcquisitionResult?> TryAcquireCoreAsync(CancellationToken token = default) {
		if (await _client.TryAcquireAsync(LeaseId, OwnerId, token) is not { } result)
			return null;

		// The metadata that is not yet written is discarded
		_metadata.Value = new(result.Metadata, IsPending: false);

		return ToAcquisitionResult(result.LeaseInfo);
	}

	/// <inheritdoc/>
	protected override async ValueTask<AcquisitionResult?> TryRenewCoreAsync(CancellationToken token) {
		LeaseInfo? info;
		_metadata.Read(out var state);
		if (!state.IsPending) {
			info = await _client.TryRenewAsync(LeaseId, OwnerId, token);
		} else if ((info = await _client.TryRenewAsync(LeaseId, OwnerId, state.Value, token)).HasValue) {
			// The metadata remains pending until it's written. If it's replaced by the setter with a different payload
			// in the meantime, the new value is written by the next renewal. The payload is compared rather than
			// the buffer, so the reassignment of the same payload doesn't cause the redundant write
			_metadata.CompareAndSet(expected: state, update: state with { IsPending = false });
		}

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

	// The equality compares the payload rather than the buffer
	private readonly record struct MetadataState(ReadOnlyMemory<byte> Value, bool IsPending) {
		public bool Equals(MetadataState other)
			=> IsPending == other.IsPending && Value.Span.SequenceEqual(other.Value.Span);

		public override int GetHashCode() {
			var hash = new HashCode();
			hash.Add(IsPending);
			hash.AddBytes(Value.Span);
			return hash.ToHashCode();
		}
	}
}
