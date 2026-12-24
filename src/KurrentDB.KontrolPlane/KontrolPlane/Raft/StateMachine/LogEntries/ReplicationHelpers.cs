// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Net;
using System.Runtime.CompilerServices;
using DotNext.Net.Cluster.Consensus.Raft;
using Google.Protobuf;

namespace KurrentDB.KontrolPlane.Raft.StateMachine.LogEntries;

using static Queries.Leases.PersistentLease;

internal static class ReplicationHelpers {
	extension(IRaftCluster raft) {
		public ValueTask AddOrUpdateDatabaseAsync(string databaseId,
			string description,
			CancellationToken token)
			=> raft.ReplicateAsync(
				new ProtobufLogEntry<AddOrUpdateDatabase>(new() { DatabaseId = databaseId, Description = description })
					{ Term = raft.Term }, token);

		public async ValueTask<bool> RemoveDatabaseAsync(string databaseId,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<RemoveDatabase>(new() { DatabaseId = databaseId })
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public ValueTask AddOrUpdateDatabaseNodeAsync(DatabaseNode node,
			CancellationToken token)
			=> raft.ReplicateAsync(
				new ProtobufLogEntry<AddOrUpdateDatabaseNode>(new(node))
					{ Term = raft.Term }, token);

		public async ValueTask<bool> TryAddDatabaseNodeAsync(DatabaseNode node,
			CancellationToken token) {
			var box = new StrongBox<bool>();

			await raft.ReplicateAsync(
				new ProtobufLogEntry<AddOrIgnoreDatabaseNode>(new(node))
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> RemoveDatabaseNodeAsync(string databaseId,
			EndPoint address,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<RemoveDatabaseNode>(new()
						{ Address = address.ToByteString(), DatabaseId = databaseId })
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> AppointLeaderAsync(string databaseId,
			ulong epoch,
			EndPoint address,
			Guid instanceId,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<AppointLeader>(new() {
						Address = address.ToByteString(),
						DatabaseId = databaseId,
						Epoch = epoch,
						InstanceId = ByteString.CopyFrom(instanceId.ToByteArray()),
					})
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> BumpEpochAsync(string databaseId,
			ulong expectedEpoch,
			ulong newEpoch,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<BumpEpoch>(new()
						{ DatabaseId = databaseId, ExpectedEpoch = expectedEpoch, NewEpoch = newEpoch })
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> ResignLeaderAsync(string databaseId,
			ulong? epoch,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			var command = new ResignLeader { DatabaseId = databaseId };
			if (epoch.HasValue) {
				command.Epoch = epoch.GetValueOrDefault();
			} else {
				command.ClearEpoch();
			}

			await raft.ReplicateAsync(
				new ProtobufLogEntry<ResignLeader>(command) { Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		// Returns the incarnation of the created lease, or of the existing one if the lease already exists
		public async ValueTask<(long Incarnation, bool Created)> CreateLeaseAsync(string leaseId,
			TimeSpan timeToLive,
			ReadOnlyMemory<byte> metadata,
			CancellationToken token) {
			if (!IsValidTimeToLive(timeToLive.Ticks))
				throw new ArgumentOutOfRangeException(nameof(timeToLive));

			var box = new StrongBox<(long, bool)?>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<CreateLease>(new() {
						LeaseId = leaseId,
						TimeToLiveTicks = timeToLive.Ticks,
						Metadata = ByteString.CopyFrom(metadata.Span),
					})
					{ Term = raft.Term, Context = box }, token);

			// The state machine rejects the invalid time-to-live only, which is checked above
			return box.Value ?? throw new ArgumentOutOfRangeException(nameof(timeToLive));
		}

		public async ValueTask<bool> DeleteLeaseAsync(string leaseId,
			long? incarnation,
			CancellationToken token) {
			var command = new DeleteLease { LeaseId = leaseId };
			if (incarnation.HasValue)
				command.Incarnation = incarnation.GetValueOrDefault();

			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<DeleteLease>(command)
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> AcquireLeaseAsync(string leaseId,
			long expectedVersion,
			Guid ownerId,
			DateTimeOffset createdAt,
			long term,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<AcquireLease>(new() {
						LeaseId = leaseId,
						ExpectedVersion = expectedVersion,
						OwnerId = ByteString.CopyFrom(ownerId.ToByteArray()),
						CreatedAtUnixMs = createdAt.ToUnixTimeMilliseconds(),
					})
					{ Term = term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> ReleaseLeaseAsync(string leaseId,
			long expectedVersion,
			long term,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<ReleaseLease>(new() {
						LeaseId = leaseId,
						ExpectedVersion = expectedVersion,
					})
					{ Term = term, Context = box }, token);
			return box.Value;
		}

		public async ValueTask<bool> UpdateLeaseMetadataAsync(string leaseId,
			Guid ownerId,
			long version,
			long expectedMetadataRevision,
			ReadOnlyMemory<byte> metadata,
			CancellationToken token) {
			var box = new StrongBox<bool>();
			await raft.ReplicateAsync(
				new ProtobufLogEntry<UpdateLeaseMetadata>(new() {
						LeaseId = leaseId,
						OwnerId = ByteString.CopyFrom(ownerId.ToByteArray()),
						Version = version,
						Metadata = ByteString.CopyFrom(metadata.Span),
						ExpectedMetadataRevision = expectedMetadataRevision,
					})
					{ Term = raft.Term, Context = box }, token);
			return box.Value;
		}
	}
}
