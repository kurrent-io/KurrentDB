// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

#nullable enable

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotNext.Runtime.CompilerServices;
using KurrentDB.Core.Bus;
using KurrentDB.Core.Messages;
using KurrentDB.DataPlane;
using KurrentDB.KontrolPlane.Raft;
using ILogger = Serilog.ILogger;

namespace KurrentDB.Core.Services.VNode;

// Shim to start the Data Plane and Kontrol Plane as part of the node's startup, and to stop them as a core
// service, so they stop once the node is in state ShuttingDown, after the peripheral components (which need
// the planes if they want to flush).
public sealed class KontrolPlaneLifetimeService(
	IPublisher mainQueue,
	DatabaseManager? databaseManager,
	RaftKontroller? kontroller) :
	IHandle<SystemMessage.BecomeShuttingDown> {

	private static readonly ILogger Log = Serilog.Log.ForContext<KontrolPlaneLifetimeService>();

	// Awaited by the node's startup, before SystemInit, so a failure to start aborts the startup.
	public async Task StartAsync(CancellationToken token) {
		// reported before either plane starts, so a shutdown that follows a start that fails part way
		// still waits for them to stop
		mainQueue.Publish(new SystemMessage.ServiceInitialized(nameof(KontrolPlaneLifetimeService)));

		if (kontroller is not null)
			await kontroller.StartAsync(token);

		if (databaseManager is not null)
			await databaseManager.StartAsync(token);
	}

	public void Handle(SystemMessage.BecomeShuttingDown message) =>
		_ = StopAsync();

	// Stop off of the main queue: stopping the Data Plane freezes the node and waits for the main queue to
	// acknowledge it, which it cannot do while it is still dispatching BecomeShuttingDown.
	[AsyncMethodBuilder(typeof(SpawningAsyncTaskMethodBuilder))]
	private async Task StopAsync() {
		try {
			// each is stopped even if the one before it fails, so the Kontroller still flushes its log
			if (databaseManager is not null)
				await TryAsync("stopping the Data Plane", () => databaseManager.StopAsync(default));

			if (kontroller is not null) {
				await TryAsync("stopping the Kontrol Plane", () => kontroller.StopAsync(default));
				await TryAsync("disposing the Kontrol Plane", () => kontroller.DisposeAsync().AsTask());
			}
		} finally {
			mainQueue.Publish(new SystemMessage.ServiceShutdown(nameof(KontrolPlaneLifetimeService)));
		}
	}

	private static async Task TryAsync(string action, Func<Task> act) {
		try {
			await act();
		} catch (Exception ex) {
			Log.Error(ex, "Error {Action}.", action);
		}
	}
}
