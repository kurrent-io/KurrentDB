// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Kurrent.Quack;

namespace KurrentDB.KontrolPlane.Raft.StateMachine.Queries.Leases;

internal static class QueryHelpers {
	extension(DuckDBAdvancedConnection connection) {
		public QueryResult<ValueTuple<string>, PersistentLease, LeaseQuery> GetLease(string leaseId)
			=> connection.ExecuteQuery<ValueTuple<string>, PersistentLease, LeaseQuery>(new(leaseId));

		/// <summary>
		/// Gets the version for a newly created lease, or the version of the released state of the lease that doesn't exist.
		/// </summary>
		public long GetNextLeaseVersion()
			=> connection.ExecuteQuery<long, NextLeaseVersionQuery>().FirstOrDefault().ValueOrDefault;
	}
}
