// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Indicates that the lease doesn't exist.
/// </summary>
/// <param name="leaseId">The identifier of the lease.</param>
public sealed class LeaseNotFoundException(string leaseId) : InvalidOperationException($"Lease '{leaseId}' doesn't exist") {
	/// <summary>
	/// Gets the identifier of the lease.
	/// </summary>
	public string LeaseId => leaseId;
}
