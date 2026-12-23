// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Net;
using DotNext;
using DotNext.Threading.Leases;

namespace KurrentDB.KontrolPlane.Raft;

// Leases provided by a real 3-node Kontrol Plane and consumed by the Data Plane over gRPC
partial class KPlaneDataPlaneIntegrationTest {
	[Fact(Timeout = 60_000)]
	public async Task LeaseLifecycle_when_client_knows_only_a_follower() {
		var raftPorts = new[] { 23501, 23502, 23503 };

		var kplane = await StartKPlaneClusterAsync(raftPorts, TimeSpan.FromSeconds(1));
		try {
			// the client is seeded with a follower, so every request must be redirected to the leader
			var leaderAddress = await kplane[0].Kontroller.WaitForLeaderAsync(TestToken);
			var follower = kplane.First(n => !Equals(n.GrpcAddress, leaderAddress));
			using var client = new RealGrpcKontrolPlaneClient { KontrolPlaneNodes = new HashSet<EndPoint> { follower.GrpcAddress } };
			var leases = client.As<IKontrolPlane>().LeaseProvider;

			const string leaseId = "lease";
			byte[] metadata = [1, 2, 3];
			var incarnation = await leases.AddAsync(leaseId, TimeSpan.FromSeconds(5), metadata, TestToken);
			var exists = await Assert.ThrowsAsync<LeaseAlreadyExistsException>(
				() => leases.AddAsync(leaseId, TimeSpan.FromSeconds(5), metadata, TestToken).AsTask());
			Assert.Equal(incarnation, exists.Incarnation);

			Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();
			var acquired = Assert.NotNull(await leases.TryAcquireAsync(leaseId, owner1, TestToken));
			Assert.Equal(metadata, acquired.Metadata.ToArray());
			Assert.Null(await leases.TryAcquireAsync(leaseId, owner2, TestToken));

			// neither renewal nor metadata update changes the version
			var renewed = Assert.NotNull(await leases.TryRenewAsync(leaseId, owner1, TestToken));
			Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);
			Assert.Equal(acquired.MetadataRevision + 1L,
				await leases.TryUpdateMetadataAsync(leaseId, owner1, renewed.Version, acquired.MetadataRevision, new byte[] { 4, 5 }, TestToken));
			Assert.Null(await leases.TryUpdateMetadataAsync(leaseId, owner2, renewed.Version, acquired.MetadataRevision + 1L,
				new byte[] { 6 }, TestToken));
			renewed = Assert.NotNull(await leases.TryRenewAsync(leaseId, owner1, TestToken));
			Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);

			// the released lease can be acquired immediately, metadata is preserved
			Assert.Null(await leases.TryReleaseAsync(leaseId, owner2, renewed.Version, TestToken));
			Assert.Null(await leases.TryReleaseAsync(leaseId, owner1, renewed.Version + 1L, TestToken));
			Assert.NotNull(await leases.TryReleaseAsync(leaseId, owner1, renewed.Version, TestToken));
			acquired = Assert.NotNull(await leases.TryAcquireAsync(leaseId, owner2, TestToken));
			Assert.True(acquired.LeaseInfo.Version > renewed.Version);
			Assert.Equal(new byte[] { 4, 5 }, acquired.Metadata.ToArray());
			Assert.NotNull(await leases.TryReleaseAsync(leaseId, owner2, acquired.LeaseInfo.Version, TestToken));

			// the consumer updates the metadata within its ownership epoch
			await using (var consumer = leases.GetLease(leaseId)) {
				Assert.True(await consumer.TryAcquireAsync(TestToken));
				Assert.Equal(new byte[] { 4, 5 }, consumer.Metadata.ToArray());
				var version = consumer.Version;

				Assert.True(await consumer.TryUpdateMetadataAsync(new byte[] { 6 }, TestToken));
				Assert.Equal(new byte[] { 6 }, consumer.Metadata.ToArray());
				Assert.Equal(version, consumer.Version);

				Assert.True(await consumer.TryRenewAsync(TestToken));
				Assert.Equal(version, consumer.Version);

				// the repeated acquisition by the same owner is not observed by the consumer (e.g., its response is lost),
				// so the known version is stale. The release is bound to the known epoch, so it cannot release the newer one
				var reacquired = Assert.NotNull(await leases.TryAcquireAsync(leaseId, consumer.OwnerId, TestToken));
				Assert.True(reacquired.LeaseInfo.Version > version);
				Assert.False(await consumer.ReleaseAsync(TestToken));
				Assert.Equal(reacquired.LeaseInfo.Version, Assert.NotNull(await leases.TryRenewAsync(leaseId, consumer.OwnerId, TestToken)).Version);
				Assert.Equal(reacquired.LeaseInfo.Version + 1L,
					await leases.TryReleaseAsync(leaseId, consumer.OwnerId, reacquired.LeaseInfo.Version, TestToken));
			}

			acquired = Assert.NotNull(await leases.TryAcquireAsync(leaseId, owner1, TestToken));
			Assert.Equal(new byte[] { 6 }, acquired.Metadata.ToArray());

			Assert.True(await leases.RemoveAsync(leaseId, null, TestToken));
			Assert.False(await leases.RemoveAsync(leaseId, null, TestToken));
			Assert.Null(await leases.TryRenewAsync(leaseId, owner2, TestToken));

			// invalid arguments are reported instead of retrying
			await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
				await leases.AddAsync(leaseId, TimeSpan.FromTicks(1L), metadata, TestToken));
			await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
				await leases.TryAcquireAsync(leaseId, Guid.Empty, TestToken));
		} finally {
			await Disposable.DisposeAsync(kplane);
		}
	}

	[Fact(Timeout = 60_000)]
	public async Task LeaseSurvives_when_kplane_leader_changes() {
		var raftPorts = new[] { 23601, 23602, 23603 };
		var timeToLive = TimeSpan.FromSeconds(5);

		var kplane = await StartKPlaneClusterAsync(raftPorts, TimeSpan.FromSeconds(1));
		try {
			using var client = new RealGrpcKontrolPlaneClient {
				KontrolPlaneNodes = kplane.Select(static n => n.GrpcAddress).ToHashSet<EndPoint>(),
			};
			var leases = client.As<IKontrolPlane>().LeaseProvider;

			const string leaseId = "lease";
			await leases.AddAsync(leaseId, timeToLive, ReadOnlyMemory<byte>.Empty, TestToken);

			var consumer1 = leases.GetLease(leaseId);
			await using var consumer2 = leases.GetLease(leaseId);
			try {
				Assert.True(await consumer1.TryAcquireAsync(TestToken));
				var version = consumer1.Version;

				// stop the current KPlane (Raft) leader
				var leaderAddress = await kplane[0].Kontroller.WaitForLeaderAsync(TestToken);
				var leaderIndex = Array.FindIndex(kplane, n => Equals(n.GrpcAddress, leaderAddress));
				Assert.True(leaderIndex >= 0);
				await kplane[leaderIndex].DisposeAsync();

				// The owner renews the lease on the new leader. The renewal doesn't change the fencing token,
				// and the lease cannot be taken over by another owner
				Assert.True(await consumer1.TryRenewAsync(TestToken));
				Assert.Equal(version, consumer1.Version);
				Assert.False(consumer1.Token.IsCancellationRequested);
				Assert.False(await consumer2.TryAcquireAsync(TestToken));
			} finally {
				// the owner disappears without releasing the lease
				await consumer1.DisposeAsync();
			}

			// The lease can be taken over by another owner only after its TTL
			await Task.Delay(timeToLive, TestToken);
			await consumer2.AcquireAsync(TimeSpan.FromMilliseconds(200), token: TestToken);
			Assert.True(consumer2.Version > consumer1.Version);
		} finally {
			await Disposable.DisposeAsync(kplane);
		}
	}
}
