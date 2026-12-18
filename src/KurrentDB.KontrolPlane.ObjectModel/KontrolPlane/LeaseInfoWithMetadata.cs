// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Describes a lease and its metadata.
/// </summary>
/// <param name="LeaseInfo">The information about the lease.</param>
/// <param name="Metadata">The metadata associated with the lease.</param>
/// <param name="MetadataRevision">
/// The revision of the metadata. It's expected by <see cref="ILeaseProvider.TryUpdateMetadataAsync"/>.
/// </param>
public readonly record struct LeaseInfoWithMetadata(LeaseInfo LeaseInfo, ReadOnlyMemory<byte> Metadata, long MetadataRevision)
	: IModelEntity;
