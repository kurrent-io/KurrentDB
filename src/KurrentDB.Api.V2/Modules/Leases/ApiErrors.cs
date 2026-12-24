// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using KurrentDB.Api.Infrastructure.Errors;
using KurrentDB.Api.Infrastructure.Protobuf;
using KurrentDB.Protocol.V2.Leases.Errors;

namespace KurrentDB.Api.Errors;

public static partial class ApiErrors {
	public static RpcException LeaseNotFound(string leaseName) => RpcExceptions.FromError<LeasesError, ErrorEnums>(
		error: LeasesError.LeaseNotFound,
		message: $"Lease '{leaseName}' does not exist",
		details: new LeaseNotFoundErrorDetails { Name = leaseName });

	public static RpcException LeaseAlreadyExists(string leaseName, long incarnation) => RpcExceptions.FromError<LeasesError, ErrorEnums>(
		error: LeasesError.LeaseAlreadyExists,
		message: $"Lease '{leaseName}' already exists",
		details: new LeaseAlreadyExistsErrorDetails { Name = leaseName, Incarnation = incarnation });

	public static RpcException LeaseNotHeld(string leaseName, string ownerId) => RpcExceptions.FromError<LeasesError, ErrorEnums>(
		error: LeasesError.LeaseNotHeld,
		message: $"Lease '{leaseName}' is not held by the owner '{ownerId}'",
		details: new LeaseNotHeldErrorDetails { Name = leaseName, OwnerId = ownerId });

	public static RpcException LeaseUnavailable(string leaseName, TimeSpan retryAfter) => RpcExceptions.FromError<LeasesError, ErrorEnums>(
		error: LeasesError.LeaseUnavailable,
		message: $"Lease '{leaseName}' cannot be acquired",
		details: new LeaseUnavailableErrorDetails { Name = leaseName, RetryAfter = Duration.FromTimeSpan(retryAfter) });

	public static RpcException LeasesNotSupported() => RpcExceptions.FromError<LeasesError, ErrorEnums>(
		error: LeasesError.LeasesNotSupported,
		message: "Leases are supported by the Data Plane node of the cluster that uses the Kontrol Plane only");
}
