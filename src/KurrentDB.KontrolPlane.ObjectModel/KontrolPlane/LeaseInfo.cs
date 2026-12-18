// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Runtime.InteropServices;

namespace KurrentDB.KontrolPlane;

/// <summary>
/// Describes a lease.
/// </summary>
/// <param name="Version">The version of the lease that can be used as a fencing token.</param>
/// <param name="RemainingTime">The remaining time-to-live for the lease.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct LeaseInfo(long Version, TimeSpan RemainingTime) : IModelEntity;
