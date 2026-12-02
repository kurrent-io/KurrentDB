// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using FluentValidation;
using KurrentDB.Api.Infrastructure.FluentValidation;

namespace KurrentDB.Api.Modules.Leases.Validators;

class OwnerIdValidator : ValidatorBase<OwnerIdValidator, string?> {
	public OwnerIdValidator() =>
		RuleFor(x => x)
			.Must(value => Guid.TryParse(value, out var ownerId) && ownerId != Guid.Empty)
			.WithMessage("{PropertyName} must be a valid and non-empty UUID.")
			.WithName("Owner ID");
}
