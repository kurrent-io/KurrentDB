// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Net;
using System.Runtime.CompilerServices;
using DotNext;
using DotNext.Diagnostics;
using Google.Protobuf;
using Grpc.Core;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

/// <summary>
/// Provides access to the Kontrol Plane via gRPC protocol.
/// </summary>
public abstract partial class GrpcKontrolPlaneClient : Disposable, IKontrolPlane {
	/// <summary>
	/// Sets a statically known list of Kontroller nodes.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The set is empty.</exception>
	public required IReadOnlySet<EndPoint> KontrolPlaneNodes {
		init => _kontrollerNodes = value.Count > 0 ? [.. value] : throw new ArgumentOutOfRangeException(nameof(value));
	}

	/// <summary>
	/// Creates gRPC communication channel.
	/// </summary>
	/// <param name="address">The address of the gRPC service.</param>
	/// <param name="invoker">The call invoker.</param>
	/// <returns>The network channel that encapsulates the socket.</returns>
	protected abstract IDisposable CreateChannel(EndPoint address, out CallInvoker invoker);

	/// <inheritdoc cref="IKontrolPlane.AnnounceNodeAsync"/>
	public async IAsyncEnumerable<KontrolPlane.DatabaseCluster> AnnounceNodeAsync(KontrolPlane.DatabaseNode node, [EnumeratorCancellation] CancellationToken token = default) {
		for (var currentAddress = _kontrollerNodes[0];; token.ThrowIfCancellationRequested()) {
			var start = new Timestamp();
			var entry = CreateClient(currentAddress);

			var call = entry.Client.AnnounceDatabaseNode(new() { NodeInfo = new(node) }, cancellationToken: token);
			var redirected = false;
			try {
				// Outer loop for reconnections
				// Inner loop for enumerating database cluster changes
				for (;; token.ThrowIfCancellationRequested()) {
					try {
						if (!await call.ResponseStream.MoveNext())
							break;
					} catch (RpcException) {
						currentAddress = NextAddress(currentAddress);
						break;
					}

					// we have a result, update list of KPlane nodes
					var response = call.ResponseStream.Current;

					// KPlane informed us about a new KPlane leader, switch to it
					if (response.KontrollerLeader is { IsEmpty: false } address) {
						currentAddress = address.ToEndPoint();
						redirected = true;
					}

					_kontrollerNodes = GetKontrollerNodes(currentAddress, response.KontrollerNodes);
					if (redirected)
						break;

					yield return response.Cluster.ToEntity();
				}
			} finally {
				call.Dispose();
				entry.Release();
			}

			// the loop normally takes at least connection timeout between iterations, but when connecting
			// locally the OS bypasses the connection timeout so we have a small delay here as a baseline.
			if (!redirected && start.ElapsedMilliseconds < 10)
				await Task.Delay(50, token);
		}

		// sort kontroller nodes in a way where the address at index 0 is KPlane leader
		static IReadOnlyList<EndPoint> GetKontrollerNodes(EndPoint kplaneLeader, IReadOnlyList<ByteString> addresses) {
			var result = new List<EndPoint>(addresses.Count) { kplaneLeader };

			for (var i = 0; i < addresses.Count; i++) {
				var address = addresses[i].ToEndPoint();
				if (!address.Equals(kplaneLeader))
					result.Add(address);
			}

			return result;
		}
	}

	/// <inheritdoc cref="IKontrolPlane.RenewLeaderAppointmentAsync"/>
	public async Task<bool> RenewLeaderAppointmentAsync(string databaseId, EndPoint nodeAddress, ulong nodeEpoch, Guid instanceId, CancellationToken token = default) {
		var response = await InvokeOnLeaderAsync(
			new RenewLeaderAppointmentRequest {
				DatabaseId = databaseId,
				Epoch = nodeEpoch,
				Address = nodeAddress.ToByteString(),
				InstanceId = instanceId.ToByteString(),
			},
			static (client, request, token) => client.RenewLeaderAppointmentAsync(request, cancellationToken: token),
			token);

		return response.Success;
	}

	public async Task<bool> ResignLeaderAsync(string databaseId, ulong? epoch, CancellationToken token = default) {
		var request = new ResignRequest { DatabaseId = databaseId };
		if (epoch.HasValue) {
			request.Epoch = epoch.GetValueOrDefault();
		} else {
			request.ClearEpoch();
		}

		var response = await InvokeOnLeaderAsync(
			request,
			static (client, request, token) => client.ResignLeaderAsync(request, cancellationToken: token),
			token);

		return response.Successful;
	}

	// Sends the request to the KPlane leader. If the current node is not the leader, it redirects the request to the leader
	// reported in the response. If the node is unavailable, tries the next known node.
	private async ValueTask<TResponse> InvokeOnLeaderAsync<TRequest, TResponse>(TRequest request,
		Func<Kontroller.KontrollerClient, TRequest, CancellationToken, AsyncUnaryCall<TResponse>> call,
		CancellationToken token)
		where TResponse : class, IRedirectableResponse {
		for (var currentAddress = CurrentAddress;; token.ThrowIfCancellationRequested()) {
			var entry = GetOrCreateClient(currentAddress);

			try {
				var response = await call(entry.Client, request, token);

				// We've got a response from the leader
				if (response.KontrollerLeader is not { IsEmpty: false } address)
					return response;

				// Otherwise, change the address and try again
				currentAddress = MarkAsUnavailable(currentAddress, address.ToEndPoint());
			} catch (RpcException e) when (e.StatusCode is StatusCode.InvalidArgument or StatusCode.ResourceExhausted) {
				// retry doesn't help. ResourceExhausted is reported by gRPC when the message exceeds the size limit,
				// e.g., the lease metadata is too large
				throw new ArgumentException(e.Status.Detail, e);
			} catch (RpcException) {
				currentAddress = MarkAsUnavailable(currentAddress, newAddress: null);
			} finally {
				entry.Release();
			}
		}
	}
}
