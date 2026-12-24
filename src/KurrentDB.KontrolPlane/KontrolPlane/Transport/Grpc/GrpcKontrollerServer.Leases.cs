// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;
using Grpc.Core;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

partial class GrpcKontrollerServer {
	private ILeaseManager Leases => kontroller.LeaseManager;

	public override async Task<AddLeaseResponse> AddLease(AddLeaseRequest request, ServerCallContext context) {
		var response = new AddLeaseResponse { KontrollerLeader = ByteString.Empty };
		try {
			response.Incarnation = await Leases.AddAsync(request.LeaseId,
				TimeSpan.FromTicks(request.TimeToLive),
				request.Metadata.Memory,
				context.CancellationToken);
		} catch (LeaseAlreadyExistsException e) {
			response.Incarnation = e.Incarnation;
			response.LeaseExists = true;
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.ClearIncarnation();
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	public override async Task<RemoveLeaseResponse> RemoveLease(RemoveLeaseRequest request, ServerCallContext context) {
		var response = new RemoveLeaseResponse { KontrollerLeader = ByteString.Empty };
		try {
			response.Success = await Leases.RemoveAsync(request.LeaseId,
				request.HasIncarnation ? request.Incarnation : null,
				context.CancellationToken);
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.Success = false;
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	public override async Task<AcquireLeaseResponse> AcquireLease(AcquireLeaseRequest request, ServerCallContext context) {
		var response = new AcquireLeaseResponse { KontrollerLeader = ByteString.Empty, Metadata = ByteString.Empty };
		try {
			var result = await Leases.AcquireAsync(request.LeaseId, request.OwnerId.ToGuid(), context.CancellationToken);
			response.Lease = new(result.LeaseInfo);
			response.Metadata = ByteString.CopyFrom(result.Metadata.Span);
			response.MetadataRevision = result.MetadataRevision;
		} catch (LeaseNotFoundException) {
			response.LeaseNotFound = true;
		} catch (LeaseUnavailableException e) {
			response.TimeToLive = e.TimeToLive.Ticks;
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	public override async Task<RenewLeaseResponse> RenewLease(RenewLeaseRequest request, ServerCallContext context) {
		var response = new RenewLeaseResponse { KontrollerLeader = ByteString.Empty };
		try {
			if (await Leases.TryRenewAsync(request.LeaseId, request.OwnerId.ToGuid(), context.CancellationToken) is { } info)
				response.Lease = new(info);
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	public override async Task<UpdateLeaseMetadataResponse> UpdateLeaseMetadata(UpdateLeaseMetadataRequest request, ServerCallContext context) {
		var response = new UpdateLeaseMetadataResponse { KontrollerLeader = ByteString.Empty };
		try {
			if (await Leases.TryUpdateMetadataAsync(request.LeaseId,
				    request.OwnerId.ToGuid(),
				    request.Version,
				    request.ExpectedMetadataRevision,
				    request.Metadata.Memory,
				    context.CancellationToken) is { } revision)
				response.MetadataRevision = revision;
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.ClearMetadataRevision();
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	public override async Task<ReleaseLeaseResponse> ReleaseLease(ReleaseLeaseRequest request, ServerCallContext context) {
		var response = new ReleaseLeaseResponse { KontrollerLeader = ByteString.Empty };
		try {
			if (await Leases.TryReleaseAsync(request.LeaseId, request.OwnerId.ToGuid(), request.Version, context.CancellationToken) is { } version)
				response.Version = version;
		} catch (LeadershipRequiredException) {
			// the current node is not a leader
			response.ClearVersion();
			response.KontrollerLeader = await GetLeaderAsync(context);
		} catch (ArgumentException e) {
			throw InvalidArgument(e);
		}

		return response;
	}

	private async ValueTask<ByteString> GetLeaderAsync(ServerCallContext context)
		=> (await kontroller.WaitForLeaderAsync(context.CancellationToken)).ToByteString();

	private static RpcException InvalidArgument(ArgumentException e)
		=> new(new Status(StatusCode.InvalidArgument, e.Message, e));
}
