// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Runtime.InteropServices;
using DotNext;
using DotNext.Buffers;
using DotNext.Buffers.Text;
using Kurrent.Quack;

namespace KurrentDB.KontrolPlane.Raft.StateMachine;

partial class ClusterState {
	private static readonly string LatestSchema = $"""
	                                                      CREATE TABLE metadata (
	                                                       version INTEGER NOT NULL,
	                                                       index BIGINT NOT NULL,
	                                                       term BIGINT NOT NULL,
	                                                      );

	                                                      CREATE TABLE database (
	                                                        id VARCHAR PRIMARY KEY,
	                                                        description VARCHAR NOT NULL DEFAULT '',
	                                                        epoch UBIGINT NOT NULL DEFAULT 0,
	                                                      );

	                                                      CREATE TABLE node (
	                                                        address BLOB NOT NULL,
	                                                        database_id VARCHAR NOT NULL,
	                                                        role INTEGER NOT NULL,
	                                                        is_leader BOOL NOT NULL DEFAULT FALSE,
	                                                        version VARCHAR NOT NULL DEFAULT '',
	                                                        client_api_addr BLOB NOT NULL DEFAULT '',
	                                                        client_tcp_port INTEGER NOT NULL DEFAULT 0,
	                                                        client_tcp_is_secure BOOL NOT NULL DEFAULT FALSE,
	                                                        replication_addr BLOB NOT NULL,
	                                                        instance_id UHUGEINT NOT NULL DEFAULT 0,
	                                                        FOREIGN KEY (database_id) REFERENCES database (id)
	                                                      );

	                                                      CREATE UNIQUE INDEX node_id ON node (database_id, address);
	                                                      CREATE INDEX node_database ON node (database_id);

	                                                      {LeaseSchema}

	                                                      INSERT INTO database (id) VALUES ('{Database.MainDatabaseId}');
	                                                      INSERT INTO metadata VALUES ({LatestVersion}, 0, 0);
	                                               """;

	// Introduced in version 1.
	// lease.created_at is a Unix timestamp in milliseconds (UTC). The released lease has created_at equal to
	// the Unix timestamp of default(DateTimeOffset), because LeaseState<TMetadata>.CreatedAt is default for the released lease.
	// lease.time_to_live is TimeSpan.Ticks.
	// lease.incarnation is the version assigned on creation. It never changes, and it's unique across the re-creations
	// of the lease with the same name, so the deletion can be bound to the specific incarnation.
	// lease.metadata_revision is incremented by every metadata update, so the stale update of the same owner within the same
	// ownership epoch cannot overwrite the newer one. It's not changed by the acquisition and the release.
	// lease_sequence has exactly one row with the lower bound of the version for a newly created lease. The value never decreases,
	// so the re-created lease never reuses the versions of the deleted one.
	private const string LeaseSchema = """
	                                   CREATE TABLE lease (
	                                     id VARCHAR PRIMARY KEY,
	                                     version BIGINT NOT NULL,
	                                     incarnation BIGINT NOT NULL,
	                                     created_at BIGINT NOT NULL,
	                                     owner_id UHUGEINT NOT NULL,
	                                     time_to_live BIGINT NOT NULL,
	                                     metadata BLOB NOT NULL,
	                                     metadata_revision BIGINT NOT NULL DEFAULT 0,
	                                   );

	                                   CREATE TABLE lease_sequence (
	                                     next_version BIGINT NOT NULL,
	                                   );

	                                   INSERT INTO lease_sequence VALUES (0);
	                                   """;

	// Tables in the order of FK dependencies, with the schema version where the table is introduced
	private static readonly (string Name, int SinceVersion)[] Tables = [
		("metadata", 0),
		("database", 0),
		("node", 0),
		("lease", 1),
		("lease_sequence", 1),
	];

	private static string CopyRows(string sourceCatalog, string destinationCatalog, int sourceVersion) {
		var builder = new BufferWriterSlim<char>(initialCapacity: 10 * 1024);
		try {
			builder.WriteLine($"COPY FROM DATABASE {sourceCatalog} TO {destinationCatalog} (SCHEMA);");
			builder.WriteLine("BEGIN;");

			foreach (var (table, sinceVersion) in Tables) {
				// The source catalog with the older schema doesn't have the tables introduced later.
				// They will be created by the migration.
				if (sinceVersion <= sourceVersion)
					builder.WriteLine($"INSERT INTO {destinationCatalog}.{table} SELECT * FROM {sourceCatalog}.{table};");
			}

			builder.Write("COMMIT;");
			return builder.ToString();
		} finally {
			builder.Dispose();
		}
	}

	/// <summary>
	/// Initializes the databases with the default schema.
	/// </summary>
	public void Initialize() {
		using (_pool.Rent(out var connection)) {
			using var transaction = connection.BeginTransaction();
			connection.ExecuteAdHocNonQuery(LatestSchema, multipleStatements: true);
			transaction.CommitOnDispose();
		}
	}

	private static void PerformMigration(DuckDBAdvancedConnection connection,
		int baseVersion,
		int targetVersion,
		IReadOnlyDictionary<int, Action<DuckDBAdvancedConnection>> actions) {

		// Use transaction for each transition to avoid growth of DuckDB WAL
		for (baseVersion += 1; baseVersion <= targetVersion; baseVersion++) {
			DoUpgrade(connection, actions, baseVersion);
		}

		static void DoUpgrade(
			DuckDBAdvancedConnection connection,
			IReadOnlyDictionary<int, Action<DuckDBAdvancedConnection>> actions,
			int targetVersion) {
			using var transaction = connection.BeginTransaction();
			if (actions.TryGetValue(targetVersion, out var action)) {
				action.Invoke(connection);
			}

			// update version
			connection.ExecuteNonQuery<int, UpdateVersionQuery>(targetVersion);
			transaction.CommitOnDispose();
		}
	}

	private static Metadata LoadMetadata(DuckDBAdvancedConnection connection)
		=> connection
			.ExecuteQuery<Metadata, MetadataQuery>()
			.FirstOrDefault()
			.ValueOrDefault;

	// This method MUST NOT be executed concurrently
	private void Update<TCommand>(TCommand command, in CommandInfo info)
		where TCommand : struct, IConsumer<DuckDBAdvancedConnection>, allows ref struct {
		using (var transaction = _writeConnection.BeginTransaction()) {
			command.Invoke(_writeConnection);

			_writeConnection.ExecuteNonQuery<CommandInfo, UpdateIndexAndTermQuery>(info);
			transaction.CommitOnDispose();
		}

		_lastCommandInfo = info;
	}

	// This method MUST NOT be executed concurrently
	private TResult Update<TCommand, TResult>(TCommand command, in CommandInfo info)
		where TCommand : struct, ISupplier<DuckDBAdvancedConnection, TResult>, allows ref struct {
		TResult result;
		using (var transaction = _writeConnection.BeginTransaction()) {
			result = command.Invoke(_writeConnection);

			_writeConnection.ExecuteNonQuery<CommandInfo, UpdateIndexAndTermQuery>(info);
			transaction.CommitOnDispose();
		}

		_lastCommandInfo = info;
		return result;
	}

	private void AdvanceStateMachine(in CommandInfo info) {
		using (var transaction = _writeConnection.BeginTransaction()) {
			_writeConnection.ExecuteNonQuery<CommandInfo, UpdateIndexAndTermQuery>(info);
			transaction.CommitOnDispose();
		}

		_lastCommandInfo = info;
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly record struct Metadata(int Version, long LastAppliedIndex, long Term) {
		public static implicit operator CommandInfo(in Metadata metadata) => new() {
			Index = metadata.LastAppliedIndex,
			Term = metadata.Term,
		};
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly struct MetadataQuery : IQuery<Metadata> {
		public static ReadOnlySpan<byte> CommandText => "SELECT * FROM metadata;"u8;

		public static Metadata Parse(ref DataChunk.Row row)
			=> new() { Version = row.ReadInt32(), LastAppliedIndex = row.ReadInt64(), Term = row.ReadInt64() };
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly struct SnapshotVersionQuery : IQuery<int> {
		public static ReadOnlySpan<byte> CommandText => "SELECT version FROM snapshot.metadata;"u8;

		public static int Parse(ref DataChunk.Row row) => row.ReadInt32();
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly struct UpdateVersionQuery : IPreparedStatement<int> {
		public static ReadOnlySpan<byte> CommandText => "UPDATE metadata SET version=?;"u8;

		public static StatementBindingResult Bind(in int version, PreparedStatement source) => new(source) {
			version,
		};
	}

	[StructLayout(LayoutKind.Auto)]
	private readonly struct UpdateIndexAndTermQuery : IPreparedStatement<CommandInfo> {
		public static ReadOnlySpan<byte> CommandText => "UPDATE metadata SET index = $1, term = $2;"u8;

		public static StatementBindingResult Bind(in CommandInfo args, PreparedStatement source) => new(source) {
			args.Index,
			args.Term
		};
	}
}
