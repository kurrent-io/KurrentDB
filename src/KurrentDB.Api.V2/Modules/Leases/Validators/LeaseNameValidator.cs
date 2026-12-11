// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using FluentValidation;
using KurrentDB.Api.Infrastructure.FluentValidation;
using KurrentDB.KontrolPlane;

namespace KurrentDB.Api.Modules.Leases.Validators;

class LeaseNameValidator : ValidatorBase<LeaseNameValidator, string?> {
	public LeaseNameValidator() =>
		RuleFor(x => x)
			.NotEmpty()
			.MaximumLength(ILeaseProvider.MaxLeaseIdLength)
			.WithName("Name");
}
