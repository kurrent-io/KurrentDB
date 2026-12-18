// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane.Transport.Grpc;

partial class LeaseInfo {
	public LeaseInfo(KontrolPlane.LeaseInfo info) {
		Version = info.Version;
		RemainingTime = info.RemainingTime.Ticks;
	}

	public KontrolPlane.LeaseInfo ToEntity() => new() {
		Version = Version,
		RemainingTime = new(RemainingTime),
	};
}
