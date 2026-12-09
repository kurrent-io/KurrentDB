// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using KurrentDB.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Scrutor;

namespace KurrentDB;

/// <summary>
/// The order in which a web application has to be wired around a node, which every host does the same way:
/// the server executable, the embedded server and the test harnesses.
/// </summary>
public static class NodeWebApplication {
	// the host's shutdown timeout: the node's shutdown, which starts as soon as the host begins stopping, and then
	// a second for the hosted services the host stops after the node
	public static readonly TimeSpan ShutdownTimeout = ClusterVNode.ShutdownTimeout + TimeSpan.FromSeconds(1);

	public static void ConfigureServices(IServiceCollection services, ClusterVNodeHostedService hostedService) {
		hostedService.Node.Startup.ConfigureServices(services);
		// Order is important, configure IHostedService after the WebHost to make the sure
		// ClusterVNodeHostedService and the subsystems are started after configuration is finished.
		// Allows the subsystems to resolve dependencies out of the DI in Configure() before being started.
		// Later it may be possible to use constructor injection instead if it fits with the bootstrapping strategy.
		services.AddSingleton<IHostedService>(hostedService);
	}

	// decorates every hosted service, the web server's own included: the builder only adds that one as it builds
	// the application, just before it runs ConfigureContainer callbacks
	public static void LogHostedServiceLifecycle(WebApplicationBuilder builder) =>
		builder.Host.ConfigureContainer<IServiceCollection>(services =>
			services.Decorate<IHostedService>(HostedServiceLifecycleDecorator.Decorate));

	public static void Configure(WebApplication app, ClusterVNodeHostedService hostedService) =>
		hostedService.Node.Startup.Configure(app);
}
