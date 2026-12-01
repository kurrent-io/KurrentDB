// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Extends <see cref="ILeaseProvider"/> interface.
/// </summary>
public static class LeaseProviderClientExtensions {
	extension(ILeaseProvider client) {
		/// <summary>
		/// Gets a lease client.
		/// </summary>
		/// <param name="leaseId">The identifier of the lease.</param>
		/// <param name="isReadOnlyMetadata">
		/// <see langword="true"/> indicates that lease metadata is read-only and cannot be modified;
		/// otherwise, <see langword="false"/>.
		/// </param>
		/// <param name="provider">The time provider.</param>
		/// <returns>A lease consumer.</returns>
		public KontrolPlaneLeaseConsumer GetLease(string leaseId, bool isReadOnlyMetadata = true, TimeProvider? provider = null)
			=> new(client, leaseId, provider) { IsMetadataReadOnly = isReadOnlyMetadata };
	}
}
