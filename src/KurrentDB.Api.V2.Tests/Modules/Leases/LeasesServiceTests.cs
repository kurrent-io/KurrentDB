// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;
using KurrentDB.Protocol.V2.Leases;
using KurrentDB.Protocol.V2.Leases.Errors;

namespace KurrentDB.Api.Tests.Modules.Leases;

// The leases are supported when the cluster uses the Kontrol Plane
public class LeasesServiceTests {
	[ClassDataSource<KurrentContext>(Shared = SharedType.PerTestSession)]
	public required KurrentContext KurrentContext { get; init; }

	LeasesService.LeasesServiceClient LeasesClient => KurrentContext.LeasesClient;

	static readonly Duration TimeToLive = Duration.FromTimeSpan(TimeSpan.FromSeconds(30));

	[Before(Test)]
	public void SkipIfLegacyElections() =>
		Skip.Unless(KurrentContext.NodeShim.NodeShimOptions.ClusterIsUsingKontrolPlane, "The cluster uses the legacy elections mechanism");

	[Test]
	public async ValueTask lease_lifecycle(CancellationToken ct) {
		var name = NewLeaseName();
		var owner1 = NewOwnerId();
		var owner2 = NewOwnerId();

		var created = await LeasesClient.CreateAsync(new() {
			Name = name,
			TimeToLive = TimeToLive,
			Metadata = ByteString.CopyFrom(1, 2),
		}, cancellationToken: ct);

		// acquisition returns the metadata, its revision, and the fencing token
		var acquired = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct);
		await Assert.That(acquired.Metadata).IsEqualTo(ByteString.CopyFrom(1, 2));
		await Assert.That(acquired.MetadataRevision).IsEqualTo(0L);
		await Assert.That(acquired.Lease.RemainingTime.ToTimeSpan()).IsGreaterThan(TimeSpan.Zero);
		var token = acquired.Lease.FencingToken;

		// neither renewal nor metadata update changes the fencing token
		var renewed = await LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct);
		await Assert.That(renewed.Lease.FencingToken).IsEqualTo(token);
		var update = new UpdateLeaseMetadataRequest {
			Name = name,
			OwnerId = owner1,
			FencingToken = token,
			ExpectedMetadataRevision = acquired.MetadataRevision,
			Metadata = ByteString.CopyFrom(3),
		};
		var updated = await LeasesClient.UpdateMetadataAsync(update, cancellationToken: ct);
		await Assert.That(updated.MetadataRevision).IsEqualTo(1L);
		renewed = await LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct);
		await Assert.That(renewed.Lease.FencingToken).IsEqualTo(token);

		// the repeated update succeeds with the same revision, another update at the stale revision fails
		updated = await LeasesClient.UpdateMetadataAsync(update, cancellationToken: ct);
		await Assert.That(updated.MetadataRevision).IsEqualTo(1L);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.UpdateMetadataAsync(new(update) { Metadata = ByteString.CopyFrom(4) }, cancellationToken: ct).ResponseAsync);

		// the metadata can be updated by the owner with the current fencing token only
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.UpdateMetadataAsync(new() { Name = name, OwnerId = owner2, FencingToken = token, ExpectedMetadataRevision = 1L },
				cancellationToken: ct).ResponseAsync);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.UpdateMetadataAsync(new() { Name = name, OwnerId = owner1, FencingToken = token + 1, ExpectedMetadataRevision = 1L },
				cancellationToken: ct).ResponseAsync);

		// the lease is held, so another owner cannot acquire it
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner2 }, cancellationToken: ct).ResponseAsync);

		// the released lease can be acquired by another owner immediately, with the updated metadata
		var release = new ReleaseLeaseRequest { Name = name, OwnerId = owner1, FencingToken = token };
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.ReleaseAsync(new(release) { FencingToken = token + 1 }, cancellationToken: ct).ResponseAsync);
		await LeasesClient.ReleaseAsync(release, cancellationToken: ct);
		acquired = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner2 }, cancellationToken: ct);
		await Assert.That(acquired.Metadata).IsEqualTo(ByteString.CopyFrom(3));
		await Assert.That(acquired.MetadataRevision).IsEqualTo(1L);
		await Assert.That(acquired.Lease.FencingToken).IsGreaterThan(token);

		// the previous owner doesn't hold the lease anymore
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct).ResponseAsync);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.ReleaseAsync(release, cancellationToken: ct).ResponseAsync);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.UpdateMetadataAsync(new() { Name = name, OwnerId = owner1, FencingToken = token }, cancellationToken: ct).ResponseAsync);

		// the lease can be deleted regardless of its owner
		await LeasesClient.DeleteAsync(new() { Name = name, Incarnation = created.Incarnation }, cancellationToken: ct);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner2 }, cancellationToken: ct).ResponseAsync);
	}

	[Test]
	public async ValueTask create_fails_when_lease_already_exists(CancellationToken ct) {
		var name = NewLeaseName();
		var created = await LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct);

		var ex = await Assert.That(() => LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct).ResponseAsync)
			.Throws<RpcException>();
		await Assert.That(ex!.Status.StatusCode).IsEqualTo(StatusCode.AlreadyExists);

		// the existing incarnation allows the client to delete the lease it has found
		var details = ex.GetRpcStatus()?.GetDetail<LeaseAlreadyExistsErrorDetails>();
		await Assert.That(details).IsNotNull();
		await Assert.That(details!.Incarnation).IsEqualTo(created.Incarnation);
	}

	[Test]
	public async ValueTask create_fails_when_time_to_live_is_too_small(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.CreateAsync(new() {
				Name = NewLeaseName(),
				TimeToLive = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(1)),
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	[Arguments(0L, 0)]
	[Arguments(-30L, 0)]
	[Arguments(30L, -1)]
	[Arguments(30L, 1_000_000_000)]
	[Arguments(Duration.MaxSeconds + 1, 0)]
	public async ValueTask create_fails_when_time_to_live_is_not_positive_normalized_duration(long seconds, int nanos, CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.CreateAsync(new() {
				Name = NewLeaseName(),
				TimeToLive = new Duration { Seconds = seconds, Nanos = nanos },
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask create_fails_when_name_is_too_long(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.CreateAsync(new() {
				Name = new string('a', 1025),
				TimeToLive = TimeToLive,
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask delete_fails_when_lease_not_found(CancellationToken ct) =>
		await AssertError(StatusCode.NotFound,
			() => LeasesClient.DeleteAsync(new() { Name = NewLeaseName() }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask delete_of_previous_incarnation_keeps_recreated_lease(CancellationToken ct) {
		var name = NewLeaseName();

		var first = await LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct);
		await LeasesClient.DeleteAsync(new() { Name = name, Incarnation = first.Incarnation }, cancellationToken: ct);
		var second = await LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct);
		await Assert.That(second.Incarnation).IsGreaterThan(first.Incarnation);

		// the repeated deletion of the first incarnation doesn't delete the re-created lease
		await AssertError(StatusCode.NotFound,
			() => LeasesClient.DeleteAsync(new() { Name = name, Incarnation = first.Incarnation }, cancellationToken: ct).ResponseAsync);
		await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = NewOwnerId() }, cancellationToken: ct);

		// the deletion without the incarnation deletes any incarnation
		await LeasesClient.DeleteAsync(new() { Name = name }, cancellationToken: ct);
	}

	[Test]
	public async ValueTask delete_fails_when_incarnation_is_negative(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.DeleteAsync(new() { Name = NewLeaseName(), Incarnation = -1L }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask acquire_suggests_retry_delay_when_lease_is_held(CancellationToken ct) {
		var name = NewLeaseName();
		await LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct);
		await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = NewOwnerId() }, cancellationToken: ct);

		var ex = await Assert.That(() => LeasesClient.AcquireAsync(new() { Name = name, OwnerId = NewOwnerId() }, cancellationToken: ct).ResponseAsync)
			.Throws<RpcException>();
		await Assert.That(ex!.Status.StatusCode).IsEqualTo(StatusCode.FailedPrecondition);

		// the delay is randomized within (0, TTL / 2]
		var details = ex.GetRpcStatus()?.GetDetail<LeaseUnavailableErrorDetails>();
		await Assert.That(details).IsNotNull();
		var retryAfter = details!.RetryAfter.ToTimeSpan();
		await Assert.That(retryAfter).IsGreaterThan(TimeSpan.Zero);
		await Assert.That(retryAfter).IsLessThanOrEqualTo(TimeToLive.ToTimeSpan() / 2);
	}

	[Test]
	public async ValueTask acquire_fails_when_lease_not_found(CancellationToken ct) =>
		await AssertError(StatusCode.NotFound,
			() => LeasesClient.AcquireAsync(new() { Name = NewLeaseName(), OwnerId = NewOwnerId() }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask acquire_fails_when_owner_id_is_invalid(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.AcquireAsync(new() { Name = NewLeaseName(), OwnerId = "not-a-guid" }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask expired_lease_can_be_acquired_by_another_owner(CancellationToken ct) {
		var name = NewLeaseName();
		var owner1 = NewOwnerId();
		var owner2 = NewOwnerId();

		await LeasesClient.CreateAsync(new() {
			Name = name,
			TimeToLive = Duration.FromTimeSpan(TimeSpan.FromSeconds(3)),
		}, cancellationToken: ct);
		var acquired = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct);

		// the first owner doesn't renew the lease, so it expires eventually
		AcquireLeaseResponse takenOver;
		while (true) {
			try {
				takenOver = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner2 }, cancellationToken: ct);
				break;
			} catch (RpcException e) when (e.StatusCode is StatusCode.FailedPrecondition) {
				await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
			}
		}

		await Assert.That(takenOver.Lease.FencingToken).IsGreaterThan(acquired.Lease.FencingToken);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner1 }, cancellationToken: ct).ResponseAsync);
	}

	[Test]
	public async ValueTask update_metadata_fails_when_fencing_token_is_negative(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.UpdateMetadataAsync(new() {
				Name = NewLeaseName(),
				OwnerId = NewOwnerId(),
				FencingToken = -1L,
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask update_metadata_fails_when_expected_metadata_revision_is_negative(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.UpdateMetadataAsync(new() {
				Name = NewLeaseName(),
				OwnerId = NewOwnerId(),
				ExpectedMetadataRevision = -1L,
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask repeated_release_keeps_lease_acquired_again(CancellationToken ct) {
		var name = NewLeaseName();
		var owner = NewOwnerId();

		await LeasesClient.CreateAsync(new() { Name = name, TimeToLive = TimeToLive }, cancellationToken: ct);
		var first = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner }, cancellationToken: ct);
		var release = new ReleaseLeaseRequest { Name = name, OwnerId = owner, FencingToken = first.Lease.FencingToken };
		await LeasesClient.ReleaseAsync(release, cancellationToken: ct);

		// the repeated release of the first epoch doesn't release the lease acquired again by the same owner
		var second = await LeasesClient.AcquireAsync(new() { Name = name, OwnerId = owner }, cancellationToken: ct);
		await AssertError(StatusCode.FailedPrecondition,
			() => LeasesClient.ReleaseAsync(release, cancellationToken: ct).ResponseAsync);
		var renewed = await LeasesClient.RenewAsync(new() { Name = name, OwnerId = owner }, cancellationToken: ct);
		await Assert.That(renewed.Lease.FencingToken).IsEqualTo(second.Lease.FencingToken);
	}

	[Test]
	public async ValueTask release_fails_when_fencing_token_is_negative(CancellationToken ct) =>
		await AssertError(StatusCode.InvalidArgument,
			() => LeasesClient.ReleaseAsync(new() {
				Name = NewLeaseName(),
				OwnerId = NewOwnerId(),
				FencingToken = -1L,
			}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask create_fails_when_metadata_is_too_large(CancellationToken ct) {
		// Both the public API and the Kontrol Plane use the default gRPC receive limit (4 MiB). The internal request
		// encodes the time-to-live as ticks, so it's larger than the public request that fits the limit exactly
		const int maxMessageSize = 4 * 1024 * 1024;
		var request = new CreateLeaseRequest { Name = NewLeaseName(), TimeToLive = TimeToLive };
		request.Metadata = ByteString.CopyFrom(new byte[maxMessageSize - request.CalculateSize() - 8]);
		request.Metadata = ByteString.CopyFrom(new byte[request.Metadata.Length + maxMessageSize - request.CalculateSize()]);
		await Assert.That(request.CalculateSize()).IsEqualTo(maxMessageSize);

		var ex = await Assert.That(() => LeasesClient.CreateAsync(request, cancellationToken: ct).ResponseAsync).Throws<RpcException>();
		await Assert.That(ex!.Status.StatusCode).IsEqualTo(StatusCode.InvalidArgument);

		// the metadata is reported as the cause, not the valid time-to-live
		var violations = ex.GetRpcStatus()?.GetDetail<BadRequest>()?.FieldViolations;
		await Assert.That(violations).IsNotNull();
		await Assert.That(violations!.Select(static v => v.Field.ToLowerInvariant())).IsEquivalentTo(["metadata"]);
	}

	static string NewLeaseName() => $"lease-{Guid.NewGuid():N}";

	static string NewOwnerId() => Guid.NewGuid().ToString();

	static async Task AssertError(StatusCode expected, Func<Task> call) {
		var ex = await Assert.That(call).Throws<RpcException>();
		await Assert.That(ex!.Status.StatusCode).IsEqualTo(expected);
	}
}
