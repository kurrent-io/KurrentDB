// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Indicates that the lease cannot be acquired at the moment, because it's held by another owner,
/// or it has been changed concurrently. The acquisition can be retried later.
/// </summary>
/// <param name="leaseId">The identifier of the lease.</param>
/// <param name="timeToLive">The time-to-live of the lease.</param>
public sealed class LeaseUnavailableException(string leaseId, TimeSpan timeToLive)
	: InvalidOperationException($"Lease '{leaseId}' cannot be acquired") {
	/// <summary>
	/// Gets the identifier of the lease.
	/// </summary>
	public string LeaseId => leaseId;

	/// <summary>
	/// Gets the time-to-live of the lease.
	/// </summary>
	/// <remarks>
	/// The lease held by another owner can be taken over not earlier than the time-to-live elapses since its last renewal,
	/// so the caller can use it to choose the delay before the next attempt.
	/// </remarks>
	public TimeSpan TimeToLive => timeToLive;
}
