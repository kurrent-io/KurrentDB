// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using KurrentDB.Core.Messages;
using KurrentDB.Core.Messaging;
using KurrentDB.Core.Services.VNode;
using KurrentDB.DataPlane;
using KurrentDB.KontrolPlane;
using Xunit;

namespace KurrentDB.Core.XUnit.Tests.Services.VNode;

public class KontrolPlaneLifetimeServiceTests {
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

	private readonly Channel<Message> _published = Channel.CreateUnbounded<Message>();

	private KontrolPlaneLifetimeService CreateSut() =>
		new(new EnvelopePublisher(new ChannelEnvelope(_published)), new DatabaseManager(new()) {
			KontrolPlane = new UnusedKontrolPlane(),
			DatabaseHandler = new UnusedDatabaseStateHandler(),
		}, kontroller: null);

	[Fact]
	public async Task reports_itself_initialized_as_it_starts_so_the_shutdown_waits_for_it() {
		var sut = new KontrolPlaneLifetimeService(
			new EnvelopePublisher(new ChannelEnvelope(_published)),
			databaseManager: null,
			kontroller: null);

		await sut.StartAsync(CancellationToken.None);

		var initialized = Assert.IsType<SystemMessage.ServiceInitialized>(
			await _published.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
		Assert.Equal(nameof(KontrolPlaneLifetimeService), initialized.ServiceName);
	}

	[Fact]
	public async Task reports_itself_shut_down_once_the_planes_have_stopped() {
		CreateSut().Handle(new SystemMessage.BecomeShuttingDown(Guid.NewGuid(), exitProcess: false, shutdownHttp: true));

		var shutdown = Assert.IsType<SystemMessage.ServiceShutdown>(
			await _published.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
		Assert.Equal(nameof(KontrolPlaneLifetimeService), shutdown.ServiceName);
	}

	// Stopping a Data Plane that was never started touches neither of these.
	private sealed class UnusedKontrolPlane : IKontrolPlane {
		public IAsyncEnumerable<DatabaseCluster> AnnounceNodeAsync(DatabaseNode node, CancellationToken token = default) =>
			throw new NotSupportedException();

		public Task<bool> RenewLeaderAppointmentAsync(string databaseId, EndPoint nodeAddress, ulong nodeEpoch, Guid instanceId,
			CancellationToken token = default) =>
			throw new NotSupportedException();

		public Task<bool> ResignLeaderAsync(string databaseId, ulong? epoch, CancellationToken token = default) =>
			throw new NotSupportedException();
	}

	private sealed class UnusedDatabaseStateHandler : IDatabaseStateHandler {
		public DatabaseNode CurrentNode { get; set; } = new() {
			DatabaseId = Database.MainDatabaseId,
			Address = new DnsEndPoint("this-node", 1113),
			ReplicationProtocolAddress = new DnsEndPoint("this-node", 1112),
		};

		public Task RunReplicationAsync(Database database, DatabaseNode leaderNode, CancellationToken token) =>
			throw new NotSupportedException();

		public Task RunLeadershipAsync(DatabaseCluster initial, IAsyncEnumerable<DatabaseCluster> changes, CancellationToken token) =>
			throw new NotSupportedException();

		public ValueTask<ReplicaState> GetReplicaStateAsync(CancellationToken token) =>
			throw new NotSupportedException();
	}
}
