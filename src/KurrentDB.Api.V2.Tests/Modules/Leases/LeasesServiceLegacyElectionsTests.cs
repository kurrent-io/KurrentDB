// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using KurrentDB.Protocol.V2.Leases;

namespace KurrentDB.Api.Tests.Modules.Leases;

// The leases are not supported when the cluster uses the legacy elections mechanism
public class LeasesServiceLegacyElectionsTests {
	[ClassDataSource<KurrentContext>(Shared = SharedType.PerTestSession)]
	public required KurrentContext KurrentContext { get; init; }

	[Before(Test)]
	public void SkipIfKontrolPlane() =>
		Skip.When(KurrentContext.NodeShim.NodeShimOptions.ClusterIsUsingKontrolPlane, "The cluster uses the Kontrol Plane");

	LeasesService.LeasesServiceClient LeasesClient => KurrentContext.LeasesClient;

	const string LeaseName = "lease";
	static readonly string OwnerId = Guid.NewGuid().ToString();

	[Test]
	public async ValueTask create_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.CreateAsync(new() {
			Name = LeaseName,
			TimeToLive = Duration.FromTimeSpan(TimeSpan.FromSeconds(10)),
		}, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask delete_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.DeleteAsync(new() { Name = LeaseName }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask acquire_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.AcquireAsync(new() { Name = LeaseName, OwnerId = OwnerId }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask renew_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.RenewAsync(new() { Name = LeaseName, OwnerId = OwnerId }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask update_metadata_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.UpdateMetadataAsync(new() { Name = LeaseName, OwnerId = OwnerId }, cancellationToken: ct).ResponseAsync);

	[Test]
	public async ValueTask release_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.ReleaseAsync(new() { Name = LeaseName, OwnerId = OwnerId }, cancellationToken: ct).ResponseAsync);

	// The support is checked before the validation, so the invalid request reports the same error
	[Test]
	public async ValueTask invalid_request_is_not_supported_with_legacy_elections(CancellationToken ct) =>
		await AssertNotSupported(() => LeasesClient.AcquireAsync(new(), cancellationToken: ct).ResponseAsync);

	static async Task AssertNotSupported(Func<Task> call) {
		var ex = await Assert.That(call).Throws<RpcException>();
		await Assert.That(ex!.Status.StatusCode).IsEqualTo(StatusCode.Unimplemented);
	}
}
