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
		var notFound = await Assert.ThrowsAsync<LeaseNotFoundException>(() => Leases.TryAcquireAsync(leaseId, owner1, TestToken).AsTask());
		Assert.Equal(leaseId, notFound.LeaseId);

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), metadata, TestToken));
		Assert.Null(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), metadata, TestToken));

		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		Assert.True(acquired.LeaseInfo.Version > 0L);
		Assert.True(acquired.LeaseInfo.RemainingTime > TimeSpan.Zero);
		Assert.Equal(metadata, acquired.Metadata.ToArray());

		// taken by another owner
		Assert.Null(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryReleaseAsync(leaseId, owner2, acquired.LeaseInfo.Version, TestToken));

		// renewal is performed in memory, the version remains the same
		var commitIndex = _kontroller.GetClusterInfo().LastCommittedEntryIndex;
		var renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);
		renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Equal(acquired.LeaseInfo.Version, renewed.Version);
		Assert.Equal(commitIndex, _kontroller.GetClusterInfo().LastCommittedEntryIndex);

		// metadata update is replicated, but it doesn't change the version, it increments the metadata revision
		byte[] newMetadata = [4, 5];
		var version = acquired.LeaseInfo.Version;
		Assert.Equal(0L, acquired.MetadataRevision);
		Assert.Equal(1L, await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, 0L, newMetadata, TestToken));
		Assert.True(_kontroller.GetClusterInfo().LastCommittedEntryIndex > commitIndex);
		renewed = Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Equal(version, renewed.Version);

		// the repeated update succeeds with the same revision, the update by another owner or with another version fails
		Assert.Equal(1L, await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, 0L, newMetadata, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner2, version, 1L, metadata, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version - 1L, 1L, metadata, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version + 1L, 1L, metadata, TestToken));

		// the release increments the version
		Assert.Equal(version + 1L, await Leases.TryReleaseAsync(leaseId, owner1, version, TestToken));
		Assert.Null(await Leases.TryReleaseAsync(leaseId, owner1, version, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, 1L, metadata, TestToken));

		// released lease can be acquired immediately, metadata and its revision are preserved
		acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.True(acquired.LeaseInfo.Version > version);
		Assert.Equal(newMetadata, acquired.Metadata.ToArray());
		Assert.Equal(1L, acquired.MetadataRevision);

		// the update made within the previous ownership epoch of the same owner is rejected
		Assert.NotNull(await Leases.TryReleaseAsync(leaseId, owner2, acquired.LeaseInfo.Version, TestToken));
		var reacquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner2, acquired.LeaseInfo.Version, 1L, metadata, TestToken));
		Assert.Equal(2L, await Leases.TryUpdateMetadataAsync(leaseId, owner2, reacquired.LeaseInfo.Version, reacquired.MetadataRevision,
			metadata, TestToken));

		Assert.True(await Leases.RemoveAsync(leaseId, null, TestToken));
		Assert.False(await Leases.RemoveAsync(leaseId, null, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner2, TestToken));
	}

	[Fact]
	public async Task RemoveLeaseThatWasNeverAcquired() {
		const string leaseId = "lease";

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.True(await Leases.RemoveAsync(leaseId, null, TestToken));
		Assert.False(await Leases.RemoveAsync(leaseId, null, TestToken));
	}

	[Fact]
	public async Task RecreatedLeaseHasGreaterVersion() {
		const string leaseId = "lease";
		var owner = Guid.NewGuid();

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));
		Assert.True(await Leases.RemoveAsync(leaseId, null, TestToken));

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var reacquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));
		Assert.True(reacquired.LeaseInfo.Version > acquired.LeaseInfo.Version);
	}

	[Fact]
	public async Task ExpiredLeaseCanBeTakenOver() {
		const string leaseId = "lease";
		var ttl = TimeSpan.FromMilliseconds(500); // must not be less than the heartbeat period + ConnectTimeout (150ms by default)
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();

		Assert.NotNull(await Leases.TryAddAsync(leaseId, ttl, ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		Assert.Null(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));

		await Task.Delay(ttl * 2, TestToken);

		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Null(await Leases.TryRenewAsync(leaseId, owner1, TestToken));
	}

	[Fact]
	public async Task MetadataUpdateDoesNotRenewLease() {
		const string leaseId = "lease";
		var ttl = TimeSpan.FromMilliseconds(500); // must not be less than the heartbeat period + ConnectTimeout (150ms by default)
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();
		byte[] metadata = [1];

		Assert.NotNull(await Leases.TryAddAsync(leaseId, ttl, ReadOnlyMemory<byte>.Empty, TestToken));
		var (info, _, revision) = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		var version = info.Version;

		// the updates take longer than TTL in total, but none of them extends the lease
		var deadline = DateTime.UtcNow + ttl * 2;
		while (DateTime.UtcNow < deadline
		       && await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision, metadata, TestToken) is { } newRevision) {
			revision = newRevision;
			await Task.Delay(ttl / 5, TestToken);
		}

		// the expired lease cannot be updated, and it can be taken over
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision, metadata, TestToken));
		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Equal(metadata, acquired.Metadata.ToArray());
	}

	[Fact]
	public async Task DeletionIsBoundToIncarnation() {
		const string leaseId = "lease";
		var owner = Guid.NewGuid();

		var incarnation1 = Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));
		Assert.False(await Leases.RemoveAsync(leaseId, incarnation1 + 1L, TestToken));
		Assert.True(await Leases.RemoveAsync(leaseId, incarnation1, TestToken));

		// the repeated deletion of the first incarnation cannot delete the re-created lease
		var incarnation2 = Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		Assert.True(incarnation2 > incarnation1);
		Assert.False(await Leases.RemoveAsync(leaseId, incarnation1, TestToken));
		Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken));

		await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Leases.RemoveAsync(leaseId, -1L, TestToken).AsTask());
		Assert.True(await Leases.RemoveAsync(leaseId, incarnation2, TestToken));
	}

	[Fact]
	public async Task ReleaseIsBoundToVersion() {
		const string leaseId = "lease";
		var owner = Guid.NewGuid();

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var version1 = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken)).LeaseInfo.Version;
		Assert.Null(await Leases.TryReleaseAsync(leaseId, owner, version1 + 1L, TestToken));
		Assert.Null(await Leases.TryReleaseAsync(leaseId, owner, version1 - 1L, TestToken));
		Assert.Equal(version1 + 1L, await Leases.TryReleaseAsync(leaseId, owner, version1, TestToken));

		// the repeated release of the first epoch cannot release the lease acquired again by the same owner
		var version2 = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner, TestToken)).LeaseInfo.Version;
		Assert.Null(await Leases.TryReleaseAsync(leaseId, owner, version1, TestToken));
		Assert.Equal(version2, Assert.NotNull(await Leases.TryRenewAsync(leaseId, owner, TestToken)).Version);

		await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
			() => Leases.TryReleaseAsync(leaseId, owner, -1L, TestToken).AsTask());
		Assert.Equal(version2 + 1L, await Leases.TryReleaseAsync(leaseId, owner, version2, TestToken));
	}

	[Fact]
	public async Task StaleMetadataUpdateIsRejected() {
		const string leaseId = "lease";
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();
		byte[] metadata1 = [1], metadata2 = [2];

		Assert.NotNull(await Leases.TryAddAsync(leaseId, TimeSpan.FromMinutes(1), ReadOnlyMemory<byte>.Empty, TestToken));
		var (info, _, revision) = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner1, TestToken));
		var version = info.Version;

		var revision1 = Assert.NotNull(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision, metadata1, TestToken));
		var revision2 = Assert.NotNull(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision1, metadata2, TestToken));
		Assert.Equal(revision + 2L, revision2);

		// the delayed attempt of the first update cannot overwrite the newer metadata
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision, metadata1, TestToken));

		// the repeated second update succeeds with the same revision, another update at the same revision is rejected
		Assert.Equal(revision2, await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision1, metadata2, TestToken));
		Assert.Null(await Leases.TryUpdateMetadataAsync(leaseId, owner1, version, revision1, metadata1, TestToken));

		await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
			() => Leases.TryUpdateMetadataAsync(leaseId, owner1, version, -1L, metadata1, TestToken).AsTask());

		// the next owner observes the newest metadata
		Assert.NotNull(await Leases.TryReleaseAsync(leaseId, owner1, version, TestToken));
		var acquired = Assert.NotNull(await Leases.TryAcquireAsync(leaseId, owner2, TestToken));
		Assert.Equal(metadata2, acquired.Metadata.ToArray());
		Assert.Equal(revision2, acquired.MetadataRevision);
	}

	[Fact]
	public async Task NewLeaderTracksHeldLeases() {
		const string leaseId = "lease";
		var ttl = TimeSpan.FromMilliseconds(500);
		Guid owner1 = Guid.NewGuid(), owner2 = Guid.NewGuid();

		Assert.NotNull(await Leases.TryAddAsync(leaseId, ttl, ReadOnlyMemory<byte>.Empty, TestToken));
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
