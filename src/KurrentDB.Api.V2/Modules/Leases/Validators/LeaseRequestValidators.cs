// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using FluentValidation;
using KurrentDB.Api.Infrastructure.Grpc.Validation;
using KurrentDB.Protocol.V2.Leases;

namespace KurrentDB.Api.Modules.Leases.Validators;

class CreateLeaseValidator : RequestValidator<CreateLeaseRequest> {
	public static readonly CreateLeaseValidator Instance = new();

	private CreateLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		// The minimum value is validated by the lease provider
		RuleFor(x => x.TimeToLive)
			.Must(ttl => ttl is not null && ttl.ToTimeSpan() > TimeSpan.Zero)
			.WithMessage("{PropertyName} must be positive.")
			.WithName("Time to live");
	}
}

class DeleteLeaseValidator : RequestValidator<DeleteLeaseRequest> {
	public static readonly DeleteLeaseValidator Instance = new();

	private DeleteLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);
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

class ReleaseLeaseValidator : RequestValidator<ReleaseLeaseRequest> {
	public static readonly ReleaseLeaseValidator Instance = new();

	private ReleaseLeaseValidator() {
		RuleFor(x => x.Name)
			.SetValidator(LeaseNameValidator.Instance);

		RuleFor(x => x.OwnerId)
			.SetValidator(OwnerIdValidator.Instance);
	}
}
