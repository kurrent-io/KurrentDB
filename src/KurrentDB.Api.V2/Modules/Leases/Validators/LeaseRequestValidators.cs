// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using FluentValidation;
using Google.Protobuf.WellKnownTypes;
using KurrentDB.Api.Infrastructure.Grpc.Validation;
using KurrentDB.Protocol.V2.Leases;

namespace KurrentDB.Api.Modules.Leases.Validators;

class CreateLeaseValidator : RequestValidator<CreateLeaseRequest> {
	public static readonly CreateLeaseValidator Instance = new();

	private CreateLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		// The duration must be normalized, otherwise ToTimeSpan() throws. The positive normalized duration
		// has non-negative components within their bounds. The minimum value is validated by the lease provider.
		RuleFor(x => x.TimeToLive)
			.Must(ttl => ttl is { Seconds: >= 0 and <= Duration.MaxSeconds, Nanos: >= 0 and < Duration.NanosecondsPerSecond }
			             && (ttl.Seconds > 0 || ttl.Nanos > 0))
			.WithMessage("{PropertyName} must be a positive normalized duration.")
			.WithName("Time to live");
	}
}

class DeleteLeaseValidator : RequestValidator<DeleteLeaseRequest> {
	public static readonly DeleteLeaseValidator Instance = new();

	private DeleteLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.Incarnation)
			.GreaterThanOrEqualTo(0L)
			.When(x => x.HasIncarnation);
	}
}

class AcquireLeaseValidator : RequestValidator<AcquireLeaseRequest> {
	public static readonly AcquireLeaseValidator Instance = new();

	private AcquireLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.OwnerId)
			.SetValidator(OwnerIdValidator.Instance);
	}
}

class RenewLeaseValidator : RequestValidator<RenewLeaseRequest> {
	public static readonly RenewLeaseValidator Instance = new();

	private RenewLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.OwnerId)
			.SetValidator(OwnerIdValidator.Instance);
	}
}

class UpdateLeaseMetadataValidator : RequestValidator<UpdateLeaseMetadataRequest> {
	public static readonly UpdateLeaseMetadataValidator Instance = new();

	private UpdateLeaseMetadataValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.OwnerId)
			.SetValidator(OwnerIdValidator.Instance);

		RuleFor(x => x.FencingToken)
			.GreaterThanOrEqualTo(0L);

		RuleFor(x => x.ExpectedMetadataRevision)
			.GreaterThanOrEqualTo(0L);
	}
}

class ReleaseLeaseValidator : RequestValidator<ReleaseLeaseRequest> {
	public static readonly ReleaseLeaseValidator Instance = new();

	private ReleaseLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.OwnerId)
			.SetValidator(OwnerIdValidator.Instance);

		RuleFor(x => x.FencingToken)
			.GreaterThanOrEqualTo(0L);
	}
}
