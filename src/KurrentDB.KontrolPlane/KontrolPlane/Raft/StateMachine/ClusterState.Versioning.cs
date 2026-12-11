// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Kurrent.Quack;

namespace KurrentDB.KontrolPlane.Raft.StateMachine;

partial class ClusterState {
	// Version history:
	// 0 - initial schema
	// 1 - leases
	private const int LatestVersion = 1;

	private static SortedDictionary<int, Action<DuckDBAdvancedConnection>> MigrationActions
		=> new() {
			[1] = static connection => connection.ExecuteAdHocNonQuery(LeaseSchema, multipleStatements: true),
		};
}
