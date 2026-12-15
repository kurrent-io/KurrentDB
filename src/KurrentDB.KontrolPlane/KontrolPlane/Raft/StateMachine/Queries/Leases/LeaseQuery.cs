// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kurrent.Quack;

namespace KurrentDB.KontrolPlane.Raft.StateMachine.Queries.Leases;

[StructLayout(LayoutKind.Auto)]
internal readonly struct LeaseQuery : IQuery<ValueTuple<string>, PersistentLease> {
	public static ReadOnlySpan<byte> CommandText => "SELECT version, created_at, owner_id, time_to_live, metadata, metadata_revision, incarnation FROM lease WHERE id = $1;"u8;

	public static StatementBindingResult Bind(in ValueTuple<string> args, PreparedStatement source) => new(source) {
		args.Item1,
	};

	public static PersistentLease Parse(ref DataChunk.Row row) => new() {
		Version = row.ReadInt64(),
		CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.ReadInt64()),
		OwnerId = Unsafe.BitCast<UInt128, Guid>(row.ReadUInt128()),
		TimeToLive = TimeSpan.FromTicks(row.ReadInt64()),
		Metadata = row.ReadBlob().Reference.AsSpan().ToArray(),
		MetadataRevision = row.ReadInt64(),
		Incarnation = row.ReadInt64(),
	};
}

// Gets the identifiers of the leases that are not released
[StructLayout(LayoutKind.Auto)]
internal readonly struct HeldLeasesQuery : IQuery<ValueTuple<long>, string> {
	public static ReadOnlySpan<byte> CommandText => "SELECT id FROM lease WHERE created_at <> $1;"u8;

	public static StatementBindingResult Bind(in ValueTuple<long> args, PreparedStatement source) => new(source) {
		args.Item1,
	};

	public static string Parse(ref DataChunk.Row row) => row.ReadString();
}
