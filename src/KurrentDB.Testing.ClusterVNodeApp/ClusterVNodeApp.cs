// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

// ReSharper disable CheckNamespace

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Humanizer;
using KurrentDB.Core;
using KurrentDB.Core.Bus;
using KurrentDB.Core.Certificates;
using KurrentDB.Core.Configuration;
using KurrentDB.Core.Messages;
using KurrentDB.Plugins.Connectors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using Serilog;

using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace KurrentDB.Testing;

/// <summary>
/// Represents a single node in a KurrentDB cluster for testing purposes.
/// This class sets up an in-memory KurrentDB instance with configurable options,
/// allowing for isolated testing of cluster behaviors and interactions.
/// <remarks>
/// Important: AuthZ and AuthN are not enforced, because of lack of macOS support for self-signed certificate.
/// </remarks>
/// </summary>
[PublicAPI]
public class ClusterVNodeApp : IAsyncDisposable {
    static readonly Dictionary<string, string?> DefaultSettings = new() {
        { "KurrentDB:Application:TelemetryOptout", "true" },
        { "KurrentDB:Application:Insecure", "true" },
        { "KurrentDB:Database:MemDb", "true" },
        { "KurrentDB:Interface:DisableAdminUi", "true" },
        { "KurrentDB:DevMode:Dev", "true" },
        // super hack to ignore the db's absurd logging config
        { "KurrentDB:Logging:LogLevel", "Default" },
        { "KurrentDB:Logging:DisableLogFile", "true" }
    };

    static readonly Serilog.ILogger Log = Serilog.Log.ForContext<ClusterVNodeApp>();

	static ClusterVNodeApp() {
		// required because of a bug in the configuration system that
		// is not reading the attributes from the respective properties
		TypeDescriptor.AddAttributes(typeof(EndPoint[]), new TypeConverterAttribute(typeof(GossipSeedConverter)));
		TypeDescriptor.AddAttributes(typeof(EndPoint),   new TypeConverterAttribute(typeof(GossipEndPointConverter)));
		TypeDescriptor.AddAttributes(typeof(IPAddress),  new TypeConverterAttribute(typeof(IPAddressConverter)));
	}

	long _started;
	readonly CancellationToken _stopRequested;
	Task _webStarted = Task.CompletedTask;
	// shared by a request to stop and by disposal, so the host is only stopped once
	readonly Lazy<Task> _webStopped;

    CertificateProvider ConfigureCertificateProvider(ClusterVNodeOptions options) {
        return new OptionsCertificateProvider();

        //TODO SS: enable dev certs to allow proper auth testing once we are able to support macOS where it currently fails

        // if (!options.DevMode.Dev)
        //     return new OptionsCertificateProvider();
        //
        // var result = CertificateManager.Instance
        //     .EnsureDevelopmentCertificate(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMonths(1), trust: true);
        //
        // if (result is not (EnsureCertificateResult.Succeeded or EnsureCertificateResult.ValidCertificatePresent))
        //     throw new Exception($"Failed to create or validate the development certificate. Result: {result}");
        //
        // var certs = CertificateManager.Instance.ListCertificates(StoreName.My, StoreLocation.CurrentUser, true)
        //     .Concat(CertificateManager.Instance.ListCertificates(StoreName.My, StoreLocation.LocalMachine, true))
        //     .ToList();
        //
        // if (certs.Count == 0)
        //     throw new Exception("Failed to find the development certificate after it was just created.");
        //
        // Log.Information(
        //     "Found {Count} development certificates in the system: {Certificates}",
        //     certs.Count, certs.Select(c => $"{c.Thumbprint}: {c.FriendlyName}"));
        //
        // Log.Information(
        //     "Running in dev mode using {Trusted} certificate: {Certificate}",
        //     CertificateManager.Instance.IsTrusted(certs[0]) ? "trusted" : "untrusted", certs[0]);
        //
        // if (!CertificateManager.Instance.IsTrusted(certs[0]) && RuntimeInformation.IsWindows) {
        //     Log.Information("Dev certificate {cert} is not trusted. Adding it to the trusted store.", certs[0]);
        //     CertificateManager.Instance.TrustCertificate(certs[0]);
        // }
        // else {
        //     Log.Warning(
        //         "Automatically trusting dev certs is only supported on Windows.\n" +
        //         "Please trust certificate {cert} if it's not trusted already.", certs[0]
        //     );
        // }
        //
        // return new DevCertificateProvider(certs[0]);
    }

	/// <summary>
	/// Initializes a new instance of the <see cref="ClusterVNodeApp"/> class.
	/// </summary>
	public ClusterVNodeApp(Action<ClusterVNodeOptions, IServiceCollection>? configureServices = null, Dictionary<string, object?>? overrides = null) {
		ServerOptions = GetOptions(DefaultSettings, overrides)
			.WithPlugableComponent(new ConnectorsPlugin());

        if (ServerOptions.DevMode.Dev) {
            const string logMessage = """
                ==============================================================================================================
                DEV MODE ENABLED 
                ==============================================================================================================
                """;

            Log.Warning(logMessage);
        }

		var svc = new ClusterVNodeHostedService(
            ServerOptions,
            ConfigureCertificateProvider(ServerOptions),
            ServerOptions.ConfigurationRoot,
            out _stopRequested);
		_webStopped = new(StopOnceStartedAsync);

		var builder = WebApplication.CreateSlimBuilder();

		// configure logging to use Serilog
		builder.Logging
			.ClearProviders()
			.AddSerilog();

        builder.Services
            .AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddOtlpExporter());

		// configure services first so we can override things
		NodeWebApplication.ConfigureServices(builder.Services, svc);

        // Configures gRPC client address discovery to use a static resolver
        // that points to the test server's address.
        builder.Services.EnableGrpcClientsAddressDiscovery();

        // Configures gRPC clients to use gzip compression for requests
        builder.Services.EnableGrpcClientsCompression();

		// allow the caller to override anything they want
		// before we do some final configuration of our own
		configureServices?.Invoke(ServerOptions, builder.Services);

		// add readiness probe and host options
		builder.Services
			.AddActivatedSingleton<NodeReadinessProbe>(sp => new(
				sp.GetRequiredService<ISubscriber>(),
				// The Kontrol Plane appoints the leader after the system is ready
				requireLeader: ServerOptions.ClusterIsUsingKontrolPlane))
			.Configure<HostOptions>(host => {
				host.ShutdownTimeout                    = NodeWebApplication.ShutdownTimeout; // this should be configurable in the real world
				host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
			});

		// configure kestrel to use http2 and the grpc ports
		builder.WebHost.ConfigureKestrel(kestrel => {
			// The Kontrol Plane and Data Plane services of the node call each other through the advertised node port,
			// so it must be known in advance. Otherwise, a random port is used to avoid conflicts.
			var port = ServerOptions.ClusterIsUsingKontrolPlane ? ServerOptions.Interface.NodePort : 0;
			kestrel.ListenAnyIP(port, listen => {
				KestrelHelpers.ConfigureHttpOptions(
					listenOptions: listen,
					hostedService: svc,
					useHttps: !ServerOptions.Application.TlsDisabled());
			});
			kestrel.Limits.Http2.KeepAlivePingDelay   = TimeSpan.FromMilliseconds(ServerOptions.Grpc.KeepAliveInterval);
			kestrel.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromMilliseconds(ServerOptions.Grpc.KeepAliveTimeout);
		});

		// finally, build the app and configure all the routes and grpc services
		Web = builder.Build();

        NodeWebApplication.Configure(Web, svc);

		// grab the logger for later use
		Logger = Web.Services.GetRequiredService<ILogger<ClusterVNodeApp>>();

		// fin
		Logger.LogDebug("Server configured");

		return;

		static ClusterVNodeOptions GetOptions(IReadOnlyDictionary<string, string?> defaults, Dictionary<string, object?>? overrides = null) {
            // The defaults are shared by all the instances, so the overrides must be applied to the copy
            var settings = new Dictionary<string, string?>(defaults);
            if (overrides is not null) {
                foreach (var entry in overrides)
                    settings[entry.Key] = entry.Value?.ToString();
            }

			var configurationRoot = new ConfigurationBuilder()
				.AddInMemoryCollection(settings)
				.Build();

			// we use full keys so everything is correctly mapped
			return (configurationRoot.GetRequiredSection("KurrentDB").Get<ClusterVNodeOptions>() ?? new()) with {
				ConfigurationRoot = configurationRoot
                // Note: these are all available if needed
				// Unknown           = ClusterVNodeOptions.UnknownOptions.FromConfiguration(configurationRoot.GetRequiredSection("EventStore")),
				// LoadedOptions     = ClusterVNodeOptions.GetLoadedOptions(configurationRoot)
			};
		}
	}

    WebApplication Web    { get; }
    ILogger        Logger { get; }

	/// <summary>
    /// The options used to configure the Server.
    /// </summary>
    public ClusterVNodeOptions ServerOptions { get; }

    /// <summary>
    /// The service provider instance configured for the Server.
    /// </summary>
    public IServiceProvider Services => Web.Services;

    /// <summary>
    /// Starts the server and waits until it is ready to accept requests.
    /// </summary>
    public async Task Start(TimeSpan? readinessTimeout = null) {
	    if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
		    throw new InvalidOperationException("Server already running!");

	    Logger.LogDebug("Server starting...");

        _webStarted = Web.StartAsync();

        // registered once the start is under way, so a request that came while the node was starting, before
        // Web.StartAsync returned, still waits for the start to finish
        _stopRequested.Register(() => _ = _webStopped.Value);

	    await Web.Services
	        .GetRequiredService<NodeReadinessProbe>()
	        .WaitUntilReadyAsync(readinessTimeout ?? TimeSpan.FromSeconds(10));

        Logger.LogDebug("Server ready");
    }

    // a request to stop that comes while the host is starting waits for the start to finish
    async Task StopOnceStartedAsync() {
        // a host that failed to start, or is still starting, may have started some of its services. A start
        // that is taking too long is not waited for, so disposal can't hang on it
        await _webStarted.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Web.StopAsync();
    }

    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() {
        Logger.LogDebug("Server stopping...");
        await DisposeAsyncCore();
        try {
            await _webStopped.Value;
        } finally {
            await Web.DisposeAsync();
        }
        GC.SuppressFinalize(this);
    }

    sealed class NodeReadinessProbe : IHandle<SystemMessage.SystemReady>, IHandle<SystemMessage.BecomeLeader> {
        // the number of the signals to wait for: the system is ready, and optionally the node becomes the leader
        int _pendingSignals;

        public NodeReadinessProbe(ISubscriber mainBus, bool requireLeader) {
            Ready   = new();
            MainBus = mainBus;
            _pendingSignals = requireLeader ? 2 : 1;

            // subscribe immediately so we don't miss anything
            MainBus.Subscribe<SystemMessage.SystemReady>(this);
            if (requireLeader)
                MainBus.Subscribe<SystemMessage.BecomeLeader>(this);
        }

        TaskCompletionSource Ready   { get; }
        ISubscriber          MainBus { get; }

	    void IHandle<SystemMessage.SystemReady>.Handle(SystemMessage.SystemReady message) {
            MainBus.Unsubscribe<SystemMessage.SystemReady>(this);
            Signal();
        }

	    void IHandle<SystemMessage.BecomeLeader>.Handle(SystemMessage.BecomeLeader message) {
            MainBus.Unsubscribe<SystemMessage.BecomeLeader>(this);
            Signal();
        }

        void Signal() {
            if (Interlocked.Decrement(ref _pendingSignals) is 0)
                Ready.TrySetResult();
        }

	    public async ValueTask WaitUntilReadyAsync(TimeSpan timeout) {
            Debug.Assert(timeout > TimeSpan.Zero, "Timeout must be greater than zero.");
		    try {
			    await Ready.Task.WaitAsync(timeout).ConfigureAwait(false);
		    }
		    catch (TimeoutException) {
                throw new TimeoutException(
                    $"Server readiness timed out after {timeout.Humanize()}. " +
                    $"Please check the logs for more details.");
		    }
		    finally {
                if (!Ready.Task.IsCompletedSuccessfully) {
                    MainBus.Unsubscribe<SystemMessage.SystemReady>(this);
                    MainBus.Unsubscribe<SystemMessage.BecomeLeader>(this);
                }
		    }
	    }
    }
}
