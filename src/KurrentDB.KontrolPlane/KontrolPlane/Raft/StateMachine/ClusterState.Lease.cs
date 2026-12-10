// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Runtime.InteropServices;
using DotNext;
using Kurrent.Quack;

namespace KurrentDB.KontrolPlane.Raft.StateMachine;

using static Queries.Leases.PersistentLease;

using LogEntries;

// Persistent storage for DotNext.Threading.Leases.LeaseState<TMetadata>.
// RenewalStamp is not persisted: according to its contract, the stamp can be kept in memory by the lease provider.
partial class ClusterState {
	// Creates the released lease. The version is taken from the global lease sequence.
	// Returns false if the lease already exists.
	public bool Update(CreateLease command, in CommandInfo info) {
		bool result;
		if (IsValidTimeToLive(command.TimeToLiveTicks)) {
			result = Update<CreateLeaseStmt, bool>(new(command), info);
		} else {
			AdvanceStateMachine(info);
			result = false;
		}

		return result;
	}

	// Returns false if the lease doesn't exist
	public bool Update(DeleteLease command, in CommandInfo info)
		=> Update<DeleteLeaseStmt, bool>(new(command), info);

	// Compare-and-set: returns false if the version of the lease doesn't match to the expected one.
	// The version is allowed to remain the same to support durable renewal by the same owner
	public bool Update(AcquireLease command, in CommandInfo info) {
		bool result;
		if (command.Version >= command.ExpectedVersion
		    && command.CreatedAtUnixMs != ReleasedLeaseTimestamp
		    && command.OwnerId.ToUInt128() != UInt128.Zero) {
			result = Update<AcquireLeaseStmt, bool>(new(command), info);
		} else {
			AdvanceStateMachine(info);
			result = false;
		}

		return result;
	}

	// Compare-and-set: returns false if the version of the lease doesn't match to the expected one.
	// Release always increments the version
	public bool Update(ReleaseLease command, in CommandInfo info) {
		bool result;
		if (command.Version > command.ExpectedVersion) {
			result = Update<ReleaseLeaseStmt, bool>(new(command), info);
		} else {
			AdvanceStateMachine(info);
			result = false;
		}

		return result;
	}

	// Compare-and-set: returns false if the lease is not held by the owner at the expected version.
	// Only the metadata is replaced, so the update doesn't change the version and doesn't renew the lease
	public bool Update(UpdateLeaseMetadata command, in CommandInfo info) {
		bool result;
		if (command.OwnerId.ToUInt128() != UInt128.Zero) {
			result = Update<UpdateLeaseMetadataStmt, bool>(new(command), info);
		} else {
			AdvanceStateMachine(info);
			result = false;
		}

		return result;
	}
}

[StructLayout(LayoutKind.Auto)]
file readonly struct CreateLeaseStmt(CreateLease command)
	: IPreparedStatement<(string LeaseId, long CreatedAt, long TimeToLive, ReadOnlyMemory<byte> Metadata)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	public static ReadOnlySpan<byte> CommandText => """
	                                                INSERT OR IGNORE INTO lease (id, version, created_at, owner_id, time_to_live, metadata)
	                                                SELECT $1, next_version, $2, 0, $3, $4 FROM lease_sequence;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long CreatedAt, long TimeToLive, ReadOnlyMemory<byte> Metadata) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.CreatedAt,
		args.TimeToLive,
		{ args.Metadata.Span, BlobType.Raw },
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, long, ReadOnlyMemory<byte>), CreateLeaseStmt>(new(
			command.LeaseId,
			ReleasedLeaseTimestamp,
			command.TimeToLiveTicks,
			command.Metadata.Memory)) > 0L;
}

[StructLayout(LayoutKind.Auto)]
file readonly struct AdvanceLeaseSequenceStmt : IPreparedStatement<ValueTuple<string>> {
	// The version of the re-created lease must be greater than any version of the deleted lease
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease_sequence
	                                                SET next_version = greatest(next_version, l.version + 1)
	                                                FROM lease l
	                                                WHERE l.id = $1;
	                                                """u8;

	public static StatementBindingResult Bind(in ValueTuple<string> args, PreparedStatement source) => new(source) {
		args.Item1,
	};
}

[StructLayout(LayoutKind.Auto)]
file readonly struct DeleteLeaseStmt(DeleteLease command)
	: IPreparedStatement<ValueTuple<string>>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	public static ReadOnlySpan<byte> CommandText => "DELETE FROM lease WHERE id = $1;"u8;

	public static StatementBindingResult Bind(in ValueTuple<string> args, PreparedStatement source) => new(source) {
		args.Item1,
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection) {
		connection.ExecuteNonQuery<ValueTuple<string>, AdvanceLeaseSequenceStmt>(new(command.LeaseId));
		return connection.ExecuteNonQuery<ValueTuple<string>, DeleteLeaseStmt>(new(command.LeaseId)) > 0L;
	}
}

[StructLayout(LayoutKind.Auto)]
file readonly struct AcquireLeaseStmt(AcquireLease command)
	: IPreparedStatement<(string LeaseId, long ExpectedVersion, long Version, UInt128 OwnerId, long CreatedAt, ReadOnlyMemory<byte> Metadata)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET version = $3, owner_id = $4, created_at = $5, metadata = $6
	                                                WHERE id = $1 AND version = $2;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long ExpectedVersion, long Version, UInt128 OwnerId, long CreatedAt, ReadOnlyMemory<byte> Metadata) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.ExpectedVersion,
		args.Version,
		args.OwnerId,
		args.CreatedAt,
		{ args.Metadata.Span, BlobType.Raw },
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, long, UInt128, long, ReadOnlyMemory<byte>), AcquireLeaseStmt>(new(
			command.LeaseId,
			command.ExpectedVersion,
			command.Version,
			command.OwnerId.ToUInt128(),
			command.CreatedAtUnixMs,
			command.Metadata.Memory)) > 0L;
}

[StructLayout(LayoutKind.Auto)]
file readonly struct ReleaseLeaseStmt(ReleaseLease command)
	: IPreparedStatement<(string LeaseId, long ExpectedVersion, long Version, long CreatedAt, ReadOnlyMemory<byte> Metadata)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET version = $3, owner_id = 0, created_at = $4, metadata = $5
	                                                WHERE id = $1 AND version = $2;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long ExpectedVersion, long Version, long CreatedAt, ReadOnlyMemory<byte> Metadata) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.ExpectedVersion,
		args.Version,
		args.CreatedAt,
		{ args.Metadata.Span, BlobType.Raw },
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, long, long, ReadOnlyMemory<byte>), ReleaseLeaseStmt>(new(
			command.LeaseId,
			command.ExpectedVersion,
			command.Version,
			ReleasedLeaseTimestamp,
			command.Metadata.Memory)) > 0L;
}

[StructLayout(LayoutKind.Auto)]
file readonly struct UpdateLeaseMetadataStmt(UpdateLeaseMetadata command)
	: IPreparedStatement<(string LeaseId, long Version, UInt128 OwnerId, ReadOnlyMemory<byte> Metadata)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	// The released lease has the empty owner, so it never matches
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET metadata = $4
	                                                WHERE id = $1 AND version = $2 AND owner_id = $3;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long Version, UInt128 OwnerId, ReadOnlyMemory<byte> Metadata) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.Version,
		args.OwnerId,
		{ args.Metadata.Span, BlobType.Raw },
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, UInt128, ReadOnlyMemory<byte>), UpdateLeaseMetadataStmt>(new(
			command.LeaseId,
			command.Version,
			command.OwnerId.ToUInt128(),
			command.Metadata.Memory)) > 0L;
}
