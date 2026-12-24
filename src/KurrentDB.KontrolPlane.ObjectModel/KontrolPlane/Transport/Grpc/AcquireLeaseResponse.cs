// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane.Transport.Grpc;

partial class AcquireLeaseResponse : IRedirectableResponse {
	public LeaseInfoWithMetadata ToEntity(string leaseId) => Lease?.ToEntity() is { } leaseInfo
		? new(leaseInfo, Metadata.Memory, MetadataRevision)
		: throw (LeaseNotFound
			? new LeaseNotFoundException(leaseId)
			: new LeaseUnavailableException(leaseId, TimeSpan.FromTicks(TimeToLive)));
}
