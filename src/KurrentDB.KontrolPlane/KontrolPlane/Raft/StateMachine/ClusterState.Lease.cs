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
	// Acquisition always increments the version. The renewal by the same owner keeps the version,
	// so it's never replicated (see RaftLeaseProvider)
	public bool Update(AcquireLease command, in CommandInfo info) {
		bool result;
		if (command.CreatedAtUnixMs != ReleasedLeaseTimestamp && command.OwnerId.ToUInt128() != UInt128.Zero) {
			result = Update<AcquireLeaseStmt, bool>(new(command), info);
		} else {
			AdvanceStateMachine(info);
			result = false;
		}

		return result;
	}

	// Compare-and-set: returns false if the version of the lease doesn't match to the expected one.
	// Release always increments the version
	public bool Update(ReleaseLease command, in CommandInfo info)
		=> Update<ReleaseLeaseStmt, bool>(new(command), info);

	// Compare-and-set: returns false if the lease is not held by the owner at the expected version, or the metadata revision
	// doesn't match the expected one. Only the metadata and its revision are changed, so the update doesn't change the version
	// and doesn't renew the lease
	public bool Update(UpdateLeaseMetadata command, in CommandInfo info) {
		bool result;
		// The stored revision is never negative, and the expected revision must be incrementable without overflow
		if (command.OwnerId.ToUInt128() != UInt128.Zero && command.ExpectedMetadataRevision is >= 0L and < long.MaxValue) {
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
	: IPreparedStatement<(string LeaseId, long ExpectedVersion, UInt128 OwnerId, long CreatedAt)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	// The metadata is changed by UpdateLeaseMetadataStmt only, so the acquisition cannot restore the stale metadata
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET version = version + 1, owner_id = $3, created_at = $4
	                                                WHERE id = $1 AND version = $2;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long ExpectedVersion, UInt128 OwnerId, long CreatedAt) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.ExpectedVersion,
		args.OwnerId,
		args.CreatedAt,
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, UInt128, long), AcquireLeaseStmt>(new(
			command.LeaseId,
			command.ExpectedVersion,
			command.OwnerId.ToUInt128(),
			command.CreatedAtUnixMs)) > 0L;
}

[StructLayout(LayoutKind.Auto)]
file readonly struct ReleaseLeaseStmt(ReleaseLease command)
	: IPreparedStatement<(string LeaseId, long ExpectedVersion, long CreatedAt)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	// The metadata is changed by UpdateLeaseMetadataStmt only, so the release cannot restore the stale metadata
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET version = version + 1, owner_id = 0, created_at = $3
	                                                WHERE id = $1 AND version = $2;
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long ExpectedVersion, long CreatedAt) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.ExpectedVersion,
		args.CreatedAt,
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, long), ReleaseLeaseStmt>(new(
			command.LeaseId,
			command.ExpectedVersion,
			ReleasedLeaseTimestamp)) > 0L;
}

[StructLayout(LayoutKind.Auto)]
file readonly struct UpdateLeaseMetadataStmt(UpdateLeaseMetadata command)
	: IPreparedStatement<(string LeaseId, long Version, UInt128 OwnerId, ReadOnlyMemory<byte> Metadata, long ExpectedRevision)>,
		ISupplier<DuckDBAdvancedConnection, bool> {
	// The released lease has the empty owner, so it never matches.
	// The update is applied only at the expected metadata revision, so the stale update (e.g., the delayed attempt of
	// the request that has been completed already) cannot overwrite the newer one made by the same owner within the same epoch.
	// If the revision is already incremented by the same update (the repeated request after the lost response),
	// the update succeeds without changes, so the owner can retry it safely.
	public static ReadOnlySpan<byte> CommandText => """
	                                                UPDATE lease
	                                                SET metadata = $4, metadata_revision = $5 + 1
	                                                WHERE id = $1 AND version = $2 AND owner_id = $3
	                                                  AND (metadata_revision = $5 OR (metadata_revision = $5 + 1 AND metadata = $4));
	                                                """u8;

	public static StatementBindingResult Bind(
		in (string LeaseId, long Version, UInt128 OwnerId, ReadOnlyMemory<byte> Metadata, long ExpectedRevision) args,
		PreparedStatement source) => new(source) {
		args.LeaseId,
		args.Version,
		args.OwnerId,
		{ args.Metadata.Span, BlobType.Raw },
		args.ExpectedRevision,
	};

	bool ISupplier<DuckDBAdvancedConnection, bool>.Invoke(DuckDBAdvancedConnection connection)
		=> connection.ExecuteNonQuery<(string, long, UInt128, ReadOnlyMemory<byte>, long), UpdateLeaseMetadataStmt>(new(
			command.LeaseId,
			command.Version,
			command.OwnerId.ToUInt128(),
			command.Metadata.Memory,
			command.ExpectedMetadataRevision)) > 0L;
}
