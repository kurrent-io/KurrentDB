// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using EventStore.Plugins.Authorization;
using FluentValidation;
using FluentValidation.Results;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using KurrentDB.Api.Errors;
using KurrentDB.Api.Infrastructure.Authorization;
using KurrentDB.Api.Modules.Leases.Validators;
using KurrentDB.DataPlane;
using KurrentDB.KontrolPlane;
using KurrentDB.Protocol.V2.Leases;
using static KurrentDB.Protocol.V2.Leases.LeasesService;
using LeaseInfo = KurrentDB.Protocol.V2.Leases.LeaseInfo;
using LeaseInfoEntity = KurrentDB.KontrolPlane.LeaseInfo;

namespace KurrentDB.Api.Modules.Leases;

/// <summary>
/// Exposes the distributed leases provided by the Kontrol Plane.
/// </summary>
/// <remarks>
/// The service is always registered, but the leases are available on the Data Plane node only.
/// Otherwise, e.g., if the cluster uses the legacy elections mechanism, every call fails with
/// <see cref="ApiErrors.LeasesNotSupported"/>.
/// </remarks>
/// <param name="authz">The authorization provider.</param>
/// <param name="manager">The database manager; or <see langword="null"/> if the node is not a Data Plane node.</param>
public class LeasesService(IAuthorizationProvider authz, DatabaseManager? manager = null) : LeasesServiceBase {
	static readonly Operation CreateOperation = new(Operations.Leases.Create);
	static readonly Operation DeleteOperation = new(Operations.Leases.Delete);
	static readonly Operation AcquireOperation = new(Operations.Leases.Acquire);

	private readonly ILeaseProvider? _leases = manager?.KontrolPlane.LeaseProvider;

	public override async Task<CreateLeaseResponse> Create(CreateLeaseRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, CreateLeaseValidator.Instance, CreateOperation, context);

		bool created;
		try {
			created = await provider.TryAddAsync(request.Name, request.TimeToLive.ToTimeSpan(), request.Metadata.Memory, context.CancellationToken);
		} catch (ArgumentException e) {
			// The provider rejects the metadata that exceeds its size limit,
			// or the time-to-live that is less than the minimum allowed value
			throw InvalidRequest<CreateLeaseRequest>(
				e.ParamName is "metadata" ? nameof(request.Metadata) : nameof(request.TimeToLive),
				e.Message);
		}

		return created ? new() : throw ApiErrors.LeaseAlreadyExists(request.Name);
	}

	public override async Task<DeleteLeaseResponse> Delete(DeleteLeaseRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, DeleteLeaseValidator.Instance, DeleteOperation, context);

		return await provider.RemoveAsync(request.Name, context.CancellationToken)
			? new()
			: throw ApiErrors.LeaseNotFound(request.Name);
	}

	public override async Task<AcquireLeaseResponse> Acquire(AcquireLeaseRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, AcquireLeaseValidator.Instance, AcquireOperation, context);

		return await provider.TryAcquireAsync(request.Name, Guid.Parse(request.OwnerId), context.CancellationToken) is { } result
			? new() {
				Lease = ToLeaseInfo(result.LeaseInfo),
				Metadata = UnsafeByteOperations.UnsafeWrap(result.Metadata),
			}
			: throw ApiErrors.LeaseUnavailable(request.Name);
	}

	public override async Task<RenewLeaseResponse> Renew(RenewLeaseRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, RenewLeaseValidator.Instance, AcquireOperation, context);

		return await provider.TryRenewAsync(request.Name, Guid.Parse(request.OwnerId), context.CancellationToken) is { } info
			? new() { Lease = ToLeaseInfo(info) }
			: throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	public override async Task<UpdateLeaseMetadataResponse> UpdateMetadata(UpdateLeaseMetadataRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, UpdateLeaseMetadataValidator.Instance, AcquireOperation, context);

		bool updated;
		try {
			updated = await provider.TryUpdateMetadataAsync(request.Name,
				Guid.Parse(request.OwnerId),
				request.FencingToken,
				request.Metadata.Memory,
				context.CancellationToken);
		} catch (ArgumentException e) when (e.ParamName is "metadata") {
			// The provider rejects the metadata that exceeds its size limit
			throw InvalidRequest<UpdateLeaseMetadataRequest>(nameof(request.Metadata), e.Message);
		}

		return updated ? new() : throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	public override async Task<ReleaseLeaseResponse> Release(ReleaseLeaseRequest request, ServerCallContext context) {
		var provider = await PrepareAsync(request, ReleaseLeaseValidator.Instance, AcquireOperation, context);

		return await provider.TryReleaseAsync(request.Name, Guid.Parse(request.OwnerId), context.CancellationToken) is not null
			? new()
			: throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	// The support is checked first, so the client gets the same error regardless of the request
	async ValueTask<ILeaseProvider> PrepareAsync<TRequest>(
		TRequest request,
		IValidator<TRequest> validator,
		Operation operation,
		ServerCallContext context)
		where TRequest : IMessage {

		if (_leases is null)
			throw ApiErrors.LeasesNotSupported();

		await authz.AuthorizeOperation(operation, context);

		var validationResult = await validator.ValidateAsync(request, context.CancellationToken);
		if (!validationResult.IsValid)
			throw ApiErrors.InvalidRequest<TRequest>(validationResult);

		return _leases;
	}

	static RpcException InvalidRequest<TRequest>(string propertyName, string message) where TRequest : IMessage
		=> ApiErrors.InvalidRequest(typeof(TRequest), [new ValidationFailure(propertyName, message)]);

	static LeaseInfo ToLeaseInfo(in LeaseInfoEntity info) => new() {
		FencingToken = info.Version,
		RemainingTime = Duration.FromTimeSpan(info.RemainingTime),
	};
}
