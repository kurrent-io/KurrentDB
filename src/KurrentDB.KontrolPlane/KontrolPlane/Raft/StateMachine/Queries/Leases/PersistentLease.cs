// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane.Raft.StateMachine.Queries.Leases;

using static DotNext.Threading.Timeout;

/// <summary>
/// Persistent representation of <see cref="DotNext.Threading.Leases.LeaseState{TMetadata}"/>, except the renewal stamp.
/// </summary>
internal readonly record struct PersistentLease(
	long Version,
	DateTimeOffset CreatedAt,
	Guid OwnerId,
	TimeSpan TimeToLive,
	ReadOnlyMemory<byte> Metadata,
	long MetadataRevision,
	long Incarnation) {

	/// <summary>
	/// Unix timestamp (in milliseconds) of <c>default(DateTimeOffset)</c> that indicates the released lease.
	/// </summary>
	internal static readonly long ReleasedLeaseTimestamp = default(DateTimeOffset).ToUnixTimeMilliseconds();

	internal static bool IsValidTimeToLive(long ticks) => ticks is > 0L and <= MaxTimeoutParameterTicks;
}
