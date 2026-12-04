// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Represents distributed lease manager.
/// </summary>
/// <remarks>
/// All the methods must be called on the Kontrol Plane leader; otherwise, they throw <see cref="LeadershipRequiredException"/>.
/// The methods prefixed with <c>Try</c> return <see langword="null"/> or <see langword="false"/> if the transition is not
/// possible, including the case when the lease has been changed concurrently. The caller can retry such an operation.
/// </remarks>
public interface ILeaseManager : ILeaseProvider {
	// We could have more methods on Kontrol Plane side for leases, such as an administrative actions,
	// so we need to add it here, not to ILeaseProvider
}
