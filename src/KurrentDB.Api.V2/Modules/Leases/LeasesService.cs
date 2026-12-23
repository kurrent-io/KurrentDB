// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Diagnostics.CodeAnalysis;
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
		await PrepareAsync(request, CreateLeaseValidator.Instance, CreateOperation, context);

		long incarnation;
		try {
			incarnation = await _leases.AddAsync(request.Name, request.TimeToLive.ToTimeSpan(), request.Metadata.Memory, context.CancellationToken);
		} catch (LeaseAlreadyExistsException e) {
			throw ApiErrors.LeaseAlreadyExists(request.Name, e.Incarnation);
		} catch (ArgumentException e) {
			// The provider rejects the metadata that exceeds its size limit,
			// or the time-to-live that is less than the minimum allowed value
			throw InvalidRequest<CreateLeaseRequest>(
				e.ParamName is "metadata" ? nameof(request.Metadata) : nameof(request.TimeToLive),
				e.Message);
		}

		return new() { Incarnation = incarnation };
	}

	public override async Task<DeleteLeaseResponse> Delete(DeleteLeaseRequest request, ServerCallContext context) {
		await PrepareAsync(request, DeleteLeaseValidator.Instance, DeleteOperation, context);

		return await _leases.RemoveAsync(request.Name, request.HasIncarnation ? request.Incarnation : null, context.CancellationToken)
			? new()
			: throw ApiErrors.LeaseNotFound(request.Name);
	}

	public override async Task<AcquireLeaseResponse> Acquire(AcquireLeaseRequest request, ServerCallContext context) {
		await PrepareAsync(request, AcquireLeaseValidator.Instance, AcquireOperation, context);

		LeaseInfoWithMetadata acquired;
		try {
			acquired = await _leases.AcquireAsync(request.Name, Guid.Parse(request.OwnerId), context.CancellationToken);
		} catch (LeaseNotFoundException) {
			// The client cannot acquire the absent lease by retrying, unlike the lease held by another owner
			throw ApiErrors.LeaseNotFound(request.Name);
		} catch (LeaseUnavailableException e) {
			throw ApiErrors.LeaseUnavailable(request.Name, GetRetryAfter(e.TimeToLive));
		}

		return new() {
			Lease = ToLeaseInfo(acquired.LeaseInfo),
			Metadata = UnsafeByteOperations.UnsafeWrap(acquired.Metadata),
			MetadataRevision = acquired.MetadataRevision,
		};
	}

	// The random delay in (0, TTL / 2] spreads the retries of the competing clients
	internal static TimeSpan GetRetryAfter(TimeSpan timeToLive)
		=> TimeSpan.FromTicks(Random.Shared.NextInt64(1L, long.Max(timeToLive.Ticks / 2L, 1L) + 1L));

	public override async Task<RenewLeaseResponse> Renew(RenewLeaseRequest request, ServerCallContext context) {
		await PrepareAsync(request, RenewLeaseValidator.Instance, AcquireOperation, context);

		return await _leases.TryRenewAsync(request.Name, Guid.Parse(request.OwnerId), context.CancellationToken) is { } info
			? new() { Lease = ToLeaseInfo(info) }
			: throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	public override async Task<UpdateLeaseMetadataResponse> UpdateMetadata(UpdateLeaseMetadataRequest request, ServerCallContext context) {
		await PrepareAsync(request, UpdateLeaseMetadataValidator.Instance, AcquireOperation, context);

		long? revision;
		try {
			revision = await _leases.TryUpdateMetadataAsync(request.Name,
				Guid.Parse(request.OwnerId),
				request.FencingToken,
				request.ExpectedMetadataRevision,
				request.Metadata.Memory,
				context.CancellationToken);
		} catch (ArgumentException e) when (e.ParamName is "metadata") {
			// The provider rejects the metadata that exceeds its size limit
			throw InvalidRequest<UpdateLeaseMetadataRequest>(nameof(request.Metadata), e.Message);
		}

		return revision is { } newRevision
			? new() { MetadataRevision = newRevision }
			: throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	public override async Task<ReleaseLeaseResponse> Release(ReleaseLeaseRequest request, ServerCallContext context) {
		await PrepareAsync(request, ReleaseLeaseValidator.Instance, AcquireOperation, context);

		return await _leases.TryReleaseAsync(request.Name, Guid.Parse(request.OwnerId), request.FencingToken, context.CancellationToken) is not null
			? new()
			: throw ApiErrors.LeaseNotHeld(request.Name, request.OwnerId);
	}

	// The support is checked first, so the client gets the same error regardless of the request
	[MemberNotNull(nameof(_leases))]
	private async ValueTask PrepareAsync<TRequest>(
		TRequest request,
		IValidator<TRequest> validator,
		Operation operation,
		ServerCallContext context)
		where TRequest : IMessage {

		if (_leases is null)
			throw ApiErrors.LeasesNotSupported();

		await authz.AuthorizeOperation(operation, context);
		if (await validator.ValidateAsync(request, context.CancellationToken) is { IsValid: false } validationResult)
			throw ApiErrors.InvalidRequest<TRequest>(validationResult);
	}

	private static RpcException InvalidRequest<TRequest>(string propertyName, string message) where TRequest : IMessage
		=> ApiErrors.InvalidRequest(typeof(TRequest), [new ValidationFailure(propertyName, message)]);

	private static LeaseInfo ToLeaseInfo(in LeaseInfoEntity info) => new() {
		FencingToken = info.Version,
		RemainingTime = Duration.FromTimeSpan(info.RemainingTime),
	};
}
