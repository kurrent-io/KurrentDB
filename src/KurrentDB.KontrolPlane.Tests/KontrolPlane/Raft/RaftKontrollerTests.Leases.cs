// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using DotNext;

namespace KurrentDB.KontrolPlane.Raft;

partial class RaftKontrollerTests {
	private ILeaseManager Leases => _kontroller.As<IKontroller>().LeaseManager;

	[Fact]
	public async Task LeaseLifecycle() {
		const string leaseId = "lease";
		byte[] metadata = [1, 2, 3];
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();

		// absent lease cannot be acquired
		Assert.Null(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));

		Assert.True(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), metadata, TestToken));
		Assert.False(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), metadata, TestToken));

		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		Assert.True(acquired.LeaseInfo.Version > 0L);
		Assert.True(acquired.LeaseInfo.RemainingTime > TimeSpan.Zero);
		Assert.Equal(metadata, acquired.Metadata.ToArray());

		// taken by another owner
		Assert.Null(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner2, TestToken));
		Assert.False(await Leases.TryReleaseAsync(leaseId, owner2, TestToken));

		// renewal is performed in memory, the version remains the same
		var commitIndex = _kontroller.GetClusterInfo().LastCommittedEntryIndex;
		var renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);
		renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);
		Assert.Equal(commitIndex, _kontroller.GetClusterInfo().LastCommittedEntryIndex);

		// renewal with the new metadata is replicated and increments the version
		byte[] newMetadata = [4, 5];
		renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, newMetadata, TestToken));
		Assert.True(renewed.Version > acquired.LeaseInfo.Version);
		Assert.True(_kontroller.GetClusterInfo().LastCommittedEntryIndex > commitIndex);

		Assert.True(await Leases.TryReleaseAsync(leaseId, owner1, TestToken));
		Assert.False(await Leases.TryReleaseAsync(leaseId, owner1, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));

		// released lease can be acquired immediately, metadata is preserved
		acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.True(acquired.LeaseInfo.Version > renewed.Version);
		Assert.Equal(newMetadata, acquired.Metadata.ToArray());

		Assert.True(await Leases.RemoveAsync(leaseId, TestToken));
		Assert.False(await Leases.RemoveAsync(leaseId, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner2, TestToken));
	}

	[Fact]
	public async Task RemoveLeaseThatWasNeverAcquired() {
		const string leaseId = "lease";

		Assert.True(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.True(await Leases.RemoveAsync(leaseId, TestToken));
		Assert.False(await Leases.RemoveAsync(leaseId, TestToken));
	}

	[Fact]
	public async Task RecreatedLeaseHasGreaterVersion() {
		const string leaseId = "lease";
		var owner = Guid.NewGuid();

		Assert.True(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));
		Assert.True(await Leases.RemoveAsync(leaseId, TestToken));

		Assert.True(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var reacquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));
		Assert.True(reacquired.LeaseInfo.Version > acquired.LeaseInfo.Version);
	}

	[Fact]
	public async Task ExpiredLeaseCanBeTakenOver() {
		const string leaseId = "lease";
		var ttl = TimeSpan.FromMilliseconds(500); // must not be less than the heartbeat period + ConnectTimeout (150ms by default)
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();

		Assert.True(await Leases.TryAddAsync(leaseId, ttl, ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		Assert.Null(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));

		await Task.Delay(ttl * 2, TestToken);

		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
	}

	[Fact]
	public async Task NewLeaderTracksHeldLeases() {
		const string leaseId = "lease";
		var ttl = TimeSpan.FromMilliseconds(500);
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();

		Assert.True(await Leases.TryAddAsync(leaseId, ttl, ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));

		// restart the node, so it becomes the leader in the new term
		await _kontroller.StopAsync(TestToken);
		await _kontroller.DisposeAsync();
		_kontroller = CreateKontroller();
		await _kontroller.StartAsync(TestToken);
		await _kontroller.WaitForLeaderAsync(TestToken);

		// The held lease is observed on the leadership, so it can be taken over after TTL without prior access.
		// Otherwise, the first access starts the tracking, and the lease cannot be acquired.
		await Task.Delay(ttl * 2, TestToken);
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
	}

	[Fact]
	public async Task InvalidTimeToLive() {
		await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
			await Leases.TryAddAsync("lease", TimeSpan.Zero, ReadOnlyMemory<byte>.Empty, TestToken));
	}
}
