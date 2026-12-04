// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

// The client of the leases provided by the Kontrol Plane:
// - All the methods automatically discover the Kontrol Plane leader and retry the request on it, so they never throw
//   network-related exceptions. As a consequence, the request can be executed more than once if the response is lost.
// - InvalidArgument status is not retried, it's reported as ArgumentException.
// - The remaining time of the lease must be measured from the moment the method was called, because the request
//   can be retried several times.
partial class GrpcKontrolPlaneClient : ILeaseProvider {
	/// <inheritdoc cref="IKontrolPlane.LeaseProvider"/>
	public ILeaseProvider LeaseProvider => this;

	async ValueTask<bool> ILeaseProvider.TryAddAsync(string leaseId,
		TimeSpan timeToLive,
		ReadOnlyMemory<byte> metadata,
		CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new AddLeaseRequest { LeaseId = leaseId, TimeToLive = timeToLive.Ticks, Metadata = UnsafeByteOperations.UnsafeWrap(metadata) },
			static (client, request, token) => client.AddLeaseAsync(request, cancellationToken: token),
			static response => response.KontrollerLeader,
			token);

		return response.Success;
	}

	async ValueTask<bool> ILeaseProvider.RemoveAsync(string leaseId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new RemoveLeaseRequest { LeaseId = leaseId },
			static (client, request, token) => client.RemoveLeaseAsync(request, cancellationToken: token),
			static response => response.KontrollerLeader,
			token);

		return response.Success;
	}

	async ValueTask<LeaseInfoWithMetadata?> ILeaseProvider.TryAcquireAsync(string leaseId, Guid ownerId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new AcquireLeaseRequest { LeaseId = leaseId, OwnerId = ownerId.ToByteString() },
			static (client, request, token) => client.AcquireLeaseAsync(request, cancellationToken: token),
			static response => response.KontrollerLeader,
			token);

		return response.ToEntity();
	}

	ValueTask<KontrolPlane.LeaseInfo?> ILeaseProvider.TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token)
		=> RenewAsync(new() { LeaseId = leaseId, OwnerId = ownerId.ToByteString() }, token);

	ValueTask<KontrolPlane.LeaseInfo?> ILeaseProvider.TryRenewAsync(string leaseId, Guid ownerId, ReadOnlyMemory<byte> metadata, CancellationToken token)
		=> RenewAsync(new() { LeaseId = leaseId, OwnerId = ownerId.ToByteString(), Metadata = ByteString.CopyFrom(metadata.Span) }, token);

	private async ValueTask<KontrolPlane.LeaseInfo?> RenewAsync(RenewLeaseRequest request, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(request.LeaseId);

		var response = await InvokeOnLeaderAsync(
			request,
			static (client, request, token) => client.RenewLeaseAsync(request, cancellationToken: token),
			static response => response.KontrollerLeader,
			token);

		return response.Lease?.ToEntity();
	}

	async ValueTask<bool> ILeaseProvider.TryReleaseAsync(string leaseId, Guid ownerId, CancellationToken token) {
		ArgumentNullException.ThrowIfNull(leaseId);

		var response = await InvokeOnLeaderAsync(
			new ReleaseLeaseRequest { LeaseId = leaseId, OwnerId = ownerId.ToByteString() },
			static (client, request, token) => client.ReleaseLeaseAsync(request, cancellationToken: token),
			static response => response.KontrollerLeader,
			token);

		return response.Success;
	}
}
