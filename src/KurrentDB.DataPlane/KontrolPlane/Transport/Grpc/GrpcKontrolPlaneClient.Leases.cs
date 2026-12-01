// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;
using Grpc.Core;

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

	// Sends the request to the KPlane leader. If the current node is not the leader, it redirects the request to the leader
	// reported in the response. If the node is unavailable, tries the next known node.
	private async ValueTask<TResponse> InvokeOnLeaderAsync<TRequest, TResponse>(TRequest request,
		Func<Kontroller.KontrollerClient, TRequest, CancellationToken, AsyncUnaryCall<TResponse>> call,
		Func<TResponse, ByteString> leaderAddress,
		CancellationToken token) {
		for (var currentAddress = CurrentAddress;; token.ThrowIfCancellationRequested()) {
			var entry = GetOrCreateClient(currentAddress);

			try {
				var response = await call(entry.Client, request, token);

				// We've got a response from the leader
				if (leaderAddress(response) is { IsEmpty: false } address) {
					// Otherwise, change the address and try again
					currentAddress = MarkAsUnavailable(currentAddress, address.ToEndPoint());
				} else {
					return response;
				}
			} catch (RpcException e) when (e.StatusCode is StatusCode.InvalidArgument) {
				// retry doesn't help
				throw new ArgumentException(e.Status.Detail, e);
			} catch (RpcException) {
				currentAddress = MarkAsUnavailable(currentAddress, newAddress: null);
			} finally {
				entry.Release();
			}
		}
	}
}
