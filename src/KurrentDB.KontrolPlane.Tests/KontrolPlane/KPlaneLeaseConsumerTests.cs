// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.KontrolPlane;

public class KPlaneLeaseConsumerTests {
	private static CancellationToken TestToken => TestContext.Current.CancellationToken;

	[Fact]
	public async Task delayed_metadata_update_does_not_overwrite_metadata_of_newer_acquisition() {
		var provider = new FakeLeaseProvider();
		await using var consumer = provider.GetLease("lease");

		provider.Acquisition = new(new(Version: 1L, TimeSpan.FromMinutes(1)), new byte[] { 1 }, MetadataRevision: 0L);
		Assert.True(await consumer.TryAcquireAsync(TestToken));

		// the update is applied, but its response is delayed until the lease is acquired again
		var updateTask = consumer.TryUpdateMetadataAsync(new byte[] { 2 }, TestToken).AsTask();
		Assert.Equal((1L, 0L), await provider.UpdateRequest.Task.WaitAsync(TestToken));

		// another owner has written the metadata in the meantime
		provider.Acquisition = new(new(Version: 3L, TimeSpan.FromMinutes(1)), new byte[] { 3 }, MetadataRevision: 5L);
		Assert.True(await consumer.TryAcquireAsync(TestToken));

		provider.UpdateResponse.SetResult(1L);
		Assert.False(await updateTask);
		Assert.Equal(new byte[] { 3 }, consumer.Metadata.ToArray());
		Assert.Equal(5L, consumer.MetadataRevision);
	}

	private sealed class FakeLeaseProvider : ILeaseProvider {
		public LeaseInfoWithMetadata Acquisition;
		public readonly TaskCompletionSource<(long Version, long Revision)> UpdateRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public readonly TaskCompletionSource<long?> UpdateResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public ValueTask<LeaseInfoWithMetadata?> TryAcquireAsync(string leaseId, Guid ownerId, CancellationToken token)
			=> ValueTask.FromResult<LeaseInfoWithMetadata?>(Acquisition);

		public async ValueTask<long?> TryUpdateMetadataAsync(string leaseId, Guid ownerId, long version, long expectedRevision,
			ReadOnlyMemory<byte> metadata, CancellationToken token) {
			UpdateRequest.SetResult((version, expectedRevision));
			return await UpdateResponse.Task.WaitAsync(token);
		}

		public ValueTask<long?> TryReleaseAsync(string leaseId, Guid ownerId, long version, CancellationToken token)
			=> ValueTask.FromResult<long?>(version + 1L);

		public ValueTask<long?> TryAddAsync(string leaseId, TimeSpan timeToLive, ReadOnlyMemory<byte> metadata, CancellationToken token)
			=> throw new NotSupportedException();

		public ValueTask<bool> RemoveAsync(string leaseId, long? incarnation, CancellationToken token)
			=> throw new NotSupportedException();

		public ValueTask<LeaseInfo?> TryRenewAsync(string leaseId, Guid ownerId, CancellationToken token)
			=> throw new NotSupportedException();
	}
}
