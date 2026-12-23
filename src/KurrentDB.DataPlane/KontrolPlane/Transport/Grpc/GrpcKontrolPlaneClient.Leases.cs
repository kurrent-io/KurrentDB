// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;
using Grpc.Core;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

// The client of the leases provided by the Kontrol Plane:
// - All the methods automatically discover the Kontrol Plane leader and retry the request on it, so they never throw
//   network-related exceptions. As a consequence, the request can be executed more than once if the response is lost.
// - InvalidArgument and ResourceExhausted (the message exceeds the size limit) statuses are not retried,
//   they're reported as ArgumentException. The oversized message is reported as the invalid metadata.
// - The remaining time of the lease must be measured from the moment the method was called, because the request
//   can be retried several times.
partial class GrpcKontrolPlaneClient : ILeaseProvider {
	/// <inheritdoc cref="IKontrolPlane.LeaseProvider"/>
	public ILeaseProvider LeaseProvider => this;

	async ValueTask<long> ILeaseProvider.AddAsync(string leaseId,
		TimeSpan timeToLive,
		ReadOnlyMemory<byte> metadata,
		CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(leaseId.Length, ILeaseProvider.MaxLeaseIdLength, nameof(leaseId));

		try {
			var response = await InvokeOnLeaderAsync(
				new AddLeaseRequest { LeaseId = leaseId, TimeToLive = timeToLive.Ticks, Metadata = UnsafeByteOperations.UnsafeWrap(metadata) },
				static (client, request, token) => client.AddLeaseAsync(request, cancellationToken: token),
				token);

			return response.LeaseExists
				? throw new LeaseAlreadyExistsException(leaseId, response.Incarnation)
				: response.Incarnation;
		} catch (ArgumentException e) when (IsMessageTooLarge(e)) {
			throw MetadataTooLarge(e);
		}
	}

	async ValueTask<bool> ILeaseProvider.RemoveAsync(string leaseId, long? incarnation, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var request = new RemoveLeaseRequest { LeaseId = leaseId };
		if (incarnation.HasValue) {
			ArgumentOutOfRangeException.ThrowIfNegative(incarnation.GetValueOrDefault(), nameof(incarnation));
			request.Incarnation = incarnation.GetValueOrDefault();
		}

		// The incarnation binds the repeated request to the original lease, so the retry cannot delete the re-created one
		var response = await InvokeOnLeaderAsync(
			request,
			static (client, request, token) => client.RemoveLeaseAsync(request, cancellationToken: token),
			token);

		return response.Success;
	}

	async ValueTask<LeaseInfoWithMetadata?> ILeaseProvider.TryAcquireAsync(string leaseId, Guid ownerId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new AcquireLeaseRequest { LeaseId = leaseId, OwnerId = ownerId.ToByteString() },
			static (client, request, token) => client.AcquireLeaseAsync(request, cancellationToken: token),
			token);

		return response.LeaseNotFound
			? throw new LeaseNotFoundException(leaseId)
			: response.ToEntity();
	}

	async ValueTask<KontrolPlane.LeaseInfo?> ILeaseProvider.TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new RenewLeaseRequest { LeaseId = leaseId, OwnerId = ownerId.ToByteString() },
			static (client, request, token) => client.RenewLeaseAsync(request, cancellationToken: token),
			token);

		return response.Lease?.ToEntity();
	}

	async ValueTask<long?> ILeaseProvider.TryUpdateMetadataAsync(string leaseId,
		Guid ownerId,
		long version,
		long expectedRevision,
		ReadOnlyMemory<byte> metadata,
		CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(leaseId.Length, ILeaseProvider.MaxLeaseIdLength, nameof(leaseId));
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);

		try {
			var response = await InvokeOnLeaderAsync(
				new UpdateLeaseMetadataRequest {
					LeaseId = leaseId,
					OwnerId = ownerId.ToByteString(),
					Version = version,
					Metadata = ByteString.CopyFrom(metadata.Span),
					ExpectedMetadataRevision = expectedRevision,
				},
				static (client, request, token) => client.UpdateLeaseMetadataAsync(request, cancellationToken: token),
				token);

			return response.HasMetadataRevision ? response.MetadataRevision : null;
		} catch (ArgumentException e) when (IsMessageTooLarge(e)) {
			throw MetadataTooLarge(e);
		}
	}

	// The lease identifier is checked against ILeaseProvider.MaxLeaseIdLength before sending, so the metadata
	// is the only part of the request which size is not limited, and it's the cause of the oversized message
	private static bool IsMessageTooLarge(ArgumentException e)
		=> e.InnerException is RpcException { StatusCode: StatusCode.ResourceExhausted };

	private static ArgumentException MetadataTooLarge(ArgumentException e)
		=> new(e.Message, "metadata", e.InnerException);

	async ValueTask<long?> ILeaseProvider.TryReleaseAsync(string leaseId, Guid ownerId, long version, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);
		ArgumentOutOfRangeException.ThrowIfNegative(version);

		// The version binds the repeated request to the original ownership epoch, so the retry cannot release the next one
		var response = await InvokeOnLeaderAsync(
			new ReleaseLeaseRequest { LeaseId = leaseId, OwnerId = ownerId.ToByteString(), Version = version },
			static (client, request, token) => client.ReleaseLeaseAsync(request, cancellationToken: token),
			token);

		return response.HasVersion ? response.Version : null;
	}
}
