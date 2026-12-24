// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Indicates that the lease already exists.
/// </summary>
/// <param name="leaseId">The identifier of the lease.</param>
/// <param name="incarnation">The incarnation of the existing lease.</param>
public sealed class LeaseAlreadyExistsException(string leaseId, long incarnation) : InvalidOperationException($"Lease '{leaseId}' already exists") {
	/// <summary>
	/// Gets the identifier of the lease.
	/// </summary>
	public string LeaseId => leaseId;

	/// <summary>
	/// Gets the incarnation of the lease that existed at the moment of the creation attempt.
	/// </summary>
	/// <remarks>
	/// The lease can be deleted or re-created after the attempt, so the incarnation can be outdated.
	/// It identifies the existing lease, not the creator: if the response to the previous attempt was lost,
	/// it doesn't prove that the lease was created by that attempt.
	/// </remarks>
	public long Incarnation => incarnation;
}
