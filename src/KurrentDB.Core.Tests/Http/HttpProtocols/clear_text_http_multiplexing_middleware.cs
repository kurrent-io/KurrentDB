// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Linq;
using System.Net;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using KurrentDB.Core.Services.Transport.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace KurrentDB.Core.Tests.Http.HttpProtocols;


public class Startup : IStartup {
	public IServiceProvider ConfigureServices(IServiceCollection services) {
		return services.AddRouting().BuildServiceProvider();
	}

	public void Configure(IApplicationBuilder app) {
		app.UseRouter(router => {
			router.MapGet("/test", async context => {
				await context.Response.WriteAsync("hello");
			});
		});
	}
}

[TestFixture]
public class clear_text_http_multiplexing_middleware {
	private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

	private WebApplication _host;
	private string _endpoint;
	private TaskCompletionSource _connectionAccepted;

	[SetUp]
	public async Task SetUp() {
		var startup = new Startup();
		var builder = WebApplication.CreateBuilder();
		builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = ShutdownTimeout);
		_connectionAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		builder.WebHost.UseKestrel(server => {
			server.Listen(IPAddress.Loopback, 0, listenOptions => {
				listenOptions.Use(next => context => {
					_connectionAccepted.TrySetResult();
					return next(context);
				});
				listenOptions.Use(next => new ClearTextHttpMultiplexingMiddleware(next).OnConnectAsync);
			});
		});
		startup.ConfigureServices(builder.Services);
		_host = builder.Build();
		startup.Configure(_host);
		await _host.StartAsync();
		_endpoint = _host.Urls.First();
	}

	[TearDown]
	public Task Teardown() {
		_host?.StopAsync();
		return Task.CompletedTask;
	}

	[Test]
	public async Task http1_request() {
		using var client = new HttpClient();
		var request = new HttpRequestMessage(HttpMethod.Get, _endpoint + "/test");
		var result = await client.SendAsync(request);
		Assert.AreEqual(new Version(1, 1), result.Version);
		Assert.AreEqual("hello", await result.Content.ReadAsStringAsync());
	}

	[Test]
	public async Task http2_request() {
		using var client = new HttpClient();
		var request = new HttpRequestMessage(HttpMethod.Get, _endpoint + "/test") {
			Version = new Version(2, 0),
			VersionPolicy = HttpVersionPolicy.RequestVersionExact
		};

		var result = await client.SendAsync(request);
		Assert.AreEqual(new Version(2, 0), result.Version);
		Assert.AreEqual("hello", await result.Content.ReadAsStringAsync());
	}

	[Test]
	public async Task silent_connection_does_not_hold_up_shutdown() {
		var uri = new Uri(_endpoint);
		using var client = new TcpClient();
		await client.ConnectAsync(uri.Host, uri.Port);
		await _connectionAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

		var stopwatch = Stopwatch.StartNew();
		await _host.StopAsync();

		Assert.Less(stopwatch.Elapsed, ShutdownTimeout / 2);
	}
}
