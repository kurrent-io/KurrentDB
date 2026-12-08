// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using DotNext.Threading;
using Grpc.Net.Client;
using KurrentDB.Common.Exceptions;
using KurrentDB.Common.Log;
using KurrentDB.Common.Utils;
using KurrentDB.Core;
using KurrentDB.Core.Bus;
using KurrentDB.Core.Configuration;
using KurrentDB.Core.Configuration.Sources;
using KurrentDB.Core.Messages;
using KurrentDB.Core.Services.Monitoring;
using KurrentDB.Core.Services.Transport.Http.NodeHttpClientFactory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace KurrentDB.Embedded;

/// <summary>
/// A single-node KurrentDB server running inside the calling process, reachable over a UNIX domain socket.
/// </summary>
[PublicAPI]
public sealed class EmbeddedKurrentDB : IAsyncDisposable {
	static Serilog.ILogger Log => Serilog.Log.ForContext<EmbeddedKurrentDB>();

	readonly EmbeddedKurrentDBOptions _options;
	readonly IConfigurationRoot _configuration;

	readonly AsyncExclusiveLock _lifecycle = new();

	readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

	State _state;

	ClusterVNodeHostedService? _hostedService;
	WebApplication? _web;
	Task? _stopping;
	volatile bool _stopRequested;
	IDisposable? _exitRegistration;

	string? _unixSocketPath;

	public EmbeddedKurrentDB(EmbeddedKurrentDBOptions options) {
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
		EnsureTheDatabaseDirectoryIsNotMoved(options);

		_options = options;

		// the directory is owner-only when we create it, which is also what keeps another user off the
		// socket inside it between the moment it is bound and the moment its own permissions are set
		DataDirectory = UnixDomainSocket.CreatePrivateDirectory(options.DataDirectory);

		_configuration = KurrentConfiguration.BuildEmbedded(x => x
			// TelemetryOptout value masquerades as a default because it
			// is only allowed to be overridden by the environment. The defaults source prefixes what it is
			// given, so the key is the bare option name here, unlike the ones below.
			.AddKurrentDefaultValues(new KeyValuePair<string, string?>[] {
				new(nameof(ClusterVNodeOptions.Application.TelemetryOptout), options.TelemetryOptout.ToString()),
			})
			.AddInMemoryCollection([
				new("KurrentDB:Db", DataDirectory),
				new("KurrentDB:EnableUnixSocket", bool.TrueString),
				new("KurrentDB:Insecure", bool.TrueString),
				// TODO: revisit stats and logging
				new("KurrentDB:DisableLogFile", bool.TrueString),
				new("KurrentDB:StatsStorage", nameof(StatsStorage.None)),
			])
			.AddInMemoryCollection(options.DatabaseOptions));

		try {
			ClusterVNodeOptions = ClusterVNodeOptions.FromConfiguration(_configuration);

			LoggerConfiguration = KurrentLoggerConfiguration
				.ApplyLogLevels(new LoggerConfiguration(), ClusterVNodeOptions.ConfigurationRoot!);

			// the reason comes back rather than being logged: an embedded node leaves the static Serilog
			// logger to whoever owns the process, and a host that has not set one up would be told to read a
			// log that was never written
			if (!ClusterVNodeOptionsValidator.ValidateForStartup(ClusterVNodeOptions, out var invalid)) {
				throw new InvalidConfigurationException(
					$"The embedded database cannot start with this configuration. {invalid}");
			}

			// a node with no database directory does not listen on a socket, which would leave this one with
			// no way in at all
			if (ClusterVNodeOptions.Database.MemDb) {
				throw new InvalidOperationException(
					"An embedded KurrentDB cannot run with an in-memory database: it is reached over a UNIX domain " +
					"socket, and the node only creates one when it has a database directory.");
			}
		} catch {
			// a constructor that throws leaves nobody holding the database, and so nobody to dispose the
			// configuration it had already built
			DisposeConfiguration();
			throw;
		}
	}

	/// <summary>
	/// The database directory is not the caller's to move. This one is created for the node, restricted to
	/// this user, and checked against the length a socket address allows, because the socket that reaches
	/// the node is bound inside it. A directory named through <see cref="EmbeddedKurrentDBOptions.DatabaseOptions"/>
	/// would have had none of that done to it, and <see cref="DataDirectory"/> would still be reporting the
	/// one that was prepared and then left unused.
	/// </summary>
	static void EnsureTheDatabaseDirectoryIsNotMoved(EmbeddedKurrentDBOptions options) {
		const string databaseDirectoryKey = $"{KurrentConfigurationKeys.Prefix}:Db";

		// configuration keys are matched without regard to case, so a caller's key does not have to look
		// like ours to take precedence over it
		foreach (var key in options.DatabaseOptions.Keys) {
			if (!string.Equals(key, databaseDirectoryKey, StringComparison.OrdinalIgnoreCase))
				continue;

			throw new ArgumentException(
				$"'{key}' cannot be set through {nameof(EmbeddedKurrentDBOptions.DatabaseOptions)}: it would move " +
				"the database, and the socket that reaches it, out of the directory prepared for them. Give the " +
				$"directory as {nameof(EmbeddedKurrentDBOptions.DataDirectory)} instead.",
				nameof(options));
		}
	}

	/// <summary>The directory the database is written to.</summary>
	public string DataDirectory { get; }

	/// <summary>
	/// A logger configuration carrying the per-source log levels the engine asks for, which an embedded
	/// host otherwise does without. Add sinks and build it; the node reads the static Serilog logger, so
	/// assigning the result to <c>Serilog.Log.Logger</c> is what makes it take effect. Ignore it and the
	/// host's own logging is left alone.
	/// </summary>
	public LoggerConfiguration LoggerConfiguration { get; }

	/// <summary>
	/// The UNIX domain socket clients connect over. The node reports it when it binds, so this is only
	/// available once <see cref="StartAsync"/> has returned.
	/// </summary>
	public string UnixSocketPath =>
		Volatile.Read(ref _unixSocketPath)
		?? throw new InvalidOperationException("The embedded database has not been started.");

	/// <summary>
	/// Completes successfully once the database has stopped: through <see cref="StopAsync"/> or
	/// <see cref="DisposeAsync"/>, or because the node was asked to stop, for example through its HTTP API.
	/// Faults if it failed to start (including when the node was asked to stop while starting), if it failed to stop,
	/// or if the node asks to exit with an error, for example on a fatal storage error.
	/// TODO: at the moment the node will carry on running until it is stopped/disposed by the host application.
	/// TODO: at the moment license error also counts as successful completion but shouldn't
	/// </summary>
	public Task Completion => _completion.Task;

	internal ClusterVNodeOptions ClusterVNodeOptions { get; }

	internal IServiceProvider Services =>
		_web?.Services
		?? throw new InvalidOperationException("The embedded database has not been started.");

	internal ClusterVNode Node =>
		_hostedService?.Node
		?? throw new InvalidOperationException("The embedded database has not been started.");

	/// <summary>
	/// Starts the node and returns once it will serve requests: its subsystems have started and it has
	/// taken leadership.
	/// </summary>
	/// <exception cref="TimeoutException">
	/// The node did not become ready within <see cref="EmbeddedKurrentDBOptions.StartupTimeout"/>.
	/// </exception>
	public async Task StartAsync(CancellationToken cancellationToken = default) {
		await _lifecycle.AcquireAsync(cancellationToken);
		try {
			await StartWhileLockedAsync(cancellationToken);
		} finally {
			_lifecycle.Release();
		}

		Log.Information("Embedded KurrentDB is ready on {unixSocket}", UnixSocketPath);
	}

	/// <summary>
	/// Stops the node. Does nothing if it was never started or has already been stopped.
	/// Disposing stops the node, too.
	/// </summary>
	public async Task StopAsync(CancellationToken cancellationToken = default) {
		await _lifecycle.AcquireAsync(cancellationToken);
		try {
			await StopWhileLockedAsync(cancellationToken);
		} finally {
			_lifecycle.Release();
		}
	}

	/// <summary>
	/// Stops the node and releases the database. A second call waits for the first to finish and then
	/// returns, so it never hands back a database that is still being torn down.
	/// </summary>
	public async ValueTask DisposeAsync() {
		await _lifecycle.AcquireAsync(CancellationToken.None);
		try {
			if (_state is not State.Disposed)
				await TearDownAsync();
		} finally {
			_lifecycle.Release();
		}
	}

	/// <summary>
	/// A gRPC channel to this node over its socket, for use with the generated service clients.
	/// </summary>
	/// <remarks>
	/// The caller owns the channel and should dispose it.
	/// The address is a placeholder: the handler dials the socket.
	/// </remarks>
	public GrpcChannel CreateChannel(Action<GrpcChannelOptions>? configure = null) {
		var channelOptions = new GrpcChannelOptions {
			HttpHandler = UnixDomainSocket.CreateHandler(UnixSocketPath),
			DisposeHttpClient = true,
		};

		configure?.Invoke(channelOptions);

		return GrpcChannel.ForAddress("http://localhost", channelOptions);
	}

	// requires _lifecycle to be held
	async Task StartWhileLockedAsync(CancellationToken cancellationToken) {
		ObjectDisposedException.ThrowIf(_state is State.Disposed, this);

		if (_state is not State.Created) {
			throw new InvalidOperationException(
				"An embedded database runs once. The node and the host it runs in are both single-use, " +
				"so starting it again after it has run is not possible: construct another " +
				$"{nameof(EmbeddedKurrentDB)} on the same data directory instead.");
		}

		_state = State.Running;

		// TODO: only works for one embedded node at a time. The registration is undone on teardown so
		// that a node started after this one has gone is heard from.
		_exitRegistration = Application.RegisterExitAction(OnNodeRequestedExit);

		try {
			if (!NodePreflight.TryPrepare(ClusterVNodeOptions, out var cannotStart))
				throw new InvalidOperationException(cannotStart);

			if (!CertificateProviders.TryCreate(ClusterVNodeOptions, out var certificateProvider, out var noCertificate))
				throw new InvalidOperationException(noCertificate);

			// opening the database is synchronous and can take a while, and there is no reason to make
			// the caller's thread wait through it
			var stopRequested = CancellationToken.None;
			_hostedService = await Task.Run(
				() => new ClusterVNodeHostedService(ClusterVNodeOptions, certificateProvider, _configuration, out stopRequested),
				cancellationToken);
			stopRequested.Register(() => _ = StopOnRequestAsync());

			_web = BuildWebApplication(_options, _configuration, _hostedService);

			using var readiness = new ReadinessProbe(_hostedService.Node.MainBus);

			await _web.StartAsync(cancellationToken);

			// the socket is bound by now: a connection over it is authenticated as the system account,
			// so it is restricted to the user who started the database
			UnixDomainSocket.RestrictToOwner(UnixSocketPath);

			// a node that exits while starting fails the start now rather than at the timeout, even when
			// it exits cleanly, as it does after truncating the database. So does one asked to stop: the stop
			// registered above waits for the start to let go of the lifecycle lock
			var stopRequestedWhileStarting = Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, stopRequested);
			var completedTask = await Task.WhenAny([
				readiness.WaitAsync(_options.StartupTimeout, cancellationToken),
				Completion,
				stopRequestedWhileStarting,
			]);

			// checked before readiness, which may have completed by the time the request is seen
			if (stopRequested.IsCancellationRequested) {
				throw new InvalidOperationException(
					"The embedded database was asked to stop while it was starting. See the log for why.");
			}

			await completedTask;

			if (completedTask == Completion) {
				throw new InvalidOperationException(
					"The embedded database shut down while it was starting. See the log for why.");
			}
		} catch (Exception ex) {
			_completion.TrySetException(ex);

			// a node that failed to start is not one anybody can use, and it is holding the database:
			// let go of whatever did open, which leaves this one disposed and refusing another attempt
			await TearDownAsync();
			throw;
		}
	}

	// nothing awaits a stop the node asked for, so a failure to stop is reported through Completion instead
	async Task StopOnRequestAsync() {
		try {
			await StopAsync();
		} catch (Exception ex) {
			_completion.TrySetException(ex);
		}
	}

	// Called when the node wants to exit. On a fatal error the node is still running at this
	// point: the host application must stop or dispose the node (TODO: improve on this).
	void OnNodeRequestedExit(int exitCode, string reason) {
		if (exitCode is (int)ExitCode.Success) {
			_completion.TrySetResult();
		} else {
			_completion.TrySetException(new InvalidOperationException(
				$"The embedded database asked to exit with exit code {exitCode} and must be disposed: {reason}"));
		}
	}

	WebApplication BuildWebApplication(
		EmbeddedKurrentDBOptions options,
		IConfigurationRoot configuration,
		ClusterVNodeHostedService hostedService) {

		var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
			// the application name is left to the host: the admin UI's static assets are published next to
			// the assemblies of whichever application is hosting the node, under that application's name
			ContentRootPath = AppContext.BaseDirectory,
		});

		// the builder has read the host application's appsettings.json and the whole environment, which
		// belong to the host and not to the node. Remove those configuration sources.
		builder.Configuration.Sources.Clear();
		builder.Configuration.AddConfiguration(configuration);
		NodePreflight.WriteHostEnvironment(builder.Environment);

		// everything the node logs goes through the static Serilog logger. A host that has not configured
		// Serilog gets a quiet component rather than console output it never asked for.
		builder.Logging.ClearProviders().AddSerilog();

		builder.Services.Configure<HostOptions>(host => {
			host.ShutdownTimeout = ClusterVNode.ShutdownTimeout + TimeSpan.FromSeconds(1);
#if DEBUG
			host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
#else
			host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
#endif
		});

		// the default console lifetime would stop the node on SIGTERM or Ctrl+C at the same moment as the
		// application embedding it, while that application may still be reading and writing during its own
		// shutdown. The application stops the node instead, once it is done with it.
		builder.Services.AddSingleton<IHostLifetime, EmbeddedHostLifetime>();

		builder.WebHost.ConfigureKestrel(server => {
			// the node picks the socket path — the database directory, which is the data directory — and
			// reports it back. The constructor has ruled out the in-memory database, so what is left is an
			// operating system without UNIX domain sockets, or a caller who turned EnableUnixSocket off
			// through DatabaseOptions. Either way an embedded database has no way in, so neither is
			// survivable.
			if (!KestrelHelpers.TryConfigureListeners(
				server: server,
				options: ClusterVNodeOptions,
				hostedService: hostedService,
				listenOnTcp: false,
				unixSocket: out var unixSocket)) {
				throw new PlatformNotSupportedException(
					"An embedded KurrentDB is reached over a UNIX domain socket, and none was opened. Either " +
					"this operating system does not support them, or KurrentDB:EnableUnixSocket has been " +
					"turned off through DatabaseOptions.");
			}

			Volatile.Write(ref _unixSocketPath, unixSocket);
		});

		NodeWebApplication.ConfigureServices(builder.Services, hostedService);

		builder.Services.AddSingleton<ILocalNodeHttpHandlerFactory>(
			new LocalNodeHttpHandlerFactory(KestrelHelpers.GetUnixSocketPath(hostedService)));

		// last, so that it covers the host's hosted services as well as the node's
		NodeWebApplication.LogHostedServiceLifecycle(builder.Services);

		var app = builder.Build();

		// a background service that fails asks the host to stop, and nobody else is listening for that: the
		// application would carry on using a node that is no longer whole
		app.Lifetime.ApplicationStopping.Register(() => {
			if (!_stopRequested) {
				_completion.TrySetException(new InvalidOperationException(
					"The embedded database stopped unexpectedly and must be disposed. See the log for why."));
			}
		});

		NodeWebApplication.Configure(app, hostedService);

		return app;
	}

	/// <summary>
	/// Stops the node, assuming <see cref="_lifecycle"/> is held, and waits for it to finish.
	/// </summary>
	/// <remarks>
	/// The host has no guard against being stopped twice at once, so the shutdown is started once and kept,
	/// and every later caller waits on that same task rather than stopping the host again.
	///
	/// The caller's token bounds the wait, not the shutdown. A node that has begun shutting down cannot be
	/// made to carry on, and abandoning the host mid-shutdown would leave disposal free to close the
	/// database underneath a node still writing to it. <see cref="HostOptions.ShutdownTimeout"/>, set in
	/// <see cref="BuildWebApplication"/>, is what bounds the shutdown itself.
	/// </remarks>
	async Task StopWhileLockedAsync(CancellationToken cancellationToken) {
		if (_state is not State.Running || _web is null)
			return;

		_stopRequested = true;
		_stopping ??= _web.StopAsync(CancellationToken.None);

		await _stopping.WaitAsync(cancellationToken);

		_state = State.Stopped;
		_completion.TrySetResult();
	}

	/// <summary>
	/// Lets go of everything that was opened, in the reverse of the order it was opened in, and leaves the
	/// database disposed however that goes. Assumes <see cref="_lifecycle"/> is held, and copes with a
	/// start that only got part of the way.
	/// </summary>
	async Task TearDownAsync() {
		Exception? stopFailure = null;
		try {
			try {
				await StopWhileLockedAsync(CancellationToken.None);
			} catch (Exception ex) {
				Log.Warning(ex, "The embedded database did not stop cleanly.");
				stopFailure = ex;
			}

			try {
				if (_web is not null)
					await _web.DisposeAsync();
			} finally {
				// A node closes its own database as it shuts down, and closing twice is a no-op. This is for
				// the start that failed after the node was constructed: the constructor opens the checkpoints
				// and takes the exclusive lock on the directory, and nothing else would ever let go of them.
				// The server executable can leave that to process exit; a host that embeds the database and
				// carries on cannot. It is closed even when the web host fails to dispose, since this
				// instance is left disposed either way and nothing would get another chance to close it.
				if (_hostedService is not null)
					await _hostedService.Node.Db.DisposeAsync();
			}
		} finally {
			_exitRegistration?.Dispose();
			_exitRegistration = null;
			_state = State.Disposed;
			// a stop the node asked for may be waiting to report this failure, and will find nothing left to do
			if (stopFailure is null)
				_completion.TrySetResult();
			else
				_completion.TrySetException(stopFailure);
			DisposeConfiguration();
		}
	}

	/// <summary>
	/// Releases the configuration this database built for itself. The web host chains it rather than
	/// taking it over, so nothing else ever lets go of the file watchers its providers hold open.
	/// </summary>
	void DisposeConfiguration() {
		// IConfigurationRoot does not carry IDisposable, though what ConfigurationBuilder returns does
		if (_configuration is IDisposable disposable)
			disposable.Dispose();
	}

	/// <summary>
	/// The states an embedded database moves through, in order and only forwards. It runs once: both the
	/// node and the host it runs in are single-use, so there is no way back to <see cref="Created"/>.
	/// </summary>
	enum State {
		Created,
		Running,
		Stopped,
		Disposed,
	}

	sealed class LocalNodeHttpHandlerFactory(string socketPath) : ILocalNodeHttpHandlerFactory {
		public HttpMessageHandler CreateHandler() => UnixDomainSocket.CreateHandler(socketPath);
	}

	/// <summary>
	/// Completes once the node will serve a request: its subsystems have started, and it has taken
	/// leadership.
	/// </summary>
	/// <remarks>
	/// Both, because neither implies the other. <see cref="SystemMessage.SystemReady"/> follows the
	/// subsystems initializing, which is a separate sequence from the election that makes a node leader,
	/// and until the node is leader its controller answers every write with NotHandled/NotReady. Waiting
	/// on readiness alone returns a database that rejects the first append.
	/// </remarks>
	sealed class ReadinessProbe : IHandle<SystemMessage.SystemReady>, IHandle<SystemMessage.BecomeLeader>, IDisposable {
		// the messages are handled on the bus dispatch thread; continuations must not run there
		readonly TaskCompletionSource _subsystemsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
		readonly TaskCompletionSource _tookLeadership = new(TaskCreationOptions.RunContinuationsAsynchronously);
		readonly ISubscriber _mainBus;

		public ReadinessProbe(ISubscriber mainBus) {
			_mainBus = mainBus;
			_mainBus.Subscribe<SystemMessage.SystemReady>(this);
			_mainBus.Subscribe<SystemMessage.BecomeLeader>(this);
		}

		void IHandle<SystemMessage.SystemReady>.Handle(SystemMessage.SystemReady message) =>
			_subsystemsStarted.TrySetResult();

		// the controller moves to Leader before it publishes this, so a write is already accepted by the
		// time this arrives
		void IHandle<SystemMessage.BecomeLeader>.Handle(SystemMessage.BecomeLeader message) =>
			_tookLeadership.TrySetResult();

		public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) {
			try {
				await Task.WhenAll(_subsystemsStarted.Task, _tookLeadership.Task)
					.WaitAsync(timeout, cancellationToken);
			} catch (TimeoutException) {
				throw new TimeoutException(
					$"The embedded database was still waiting {StillWaitingFor()} after {timeout}. See the log " +
					"for what it was doing.");
			}
		}

		string StillWaitingFor() {
			var outstanding = new List<string>(2);

			if (!_subsystemsStarted.Task.IsCompleted)
				outstanding.Add("for its subsystems to start");

			if (!_tookLeadership.Task.IsCompleted)
				outstanding.Add("to take leadership");

			// both can land in the moment between the timeout firing and this being asked
			return outstanding.Count is 0 ? "to start" : string.Join(" and ", outstanding);
		}

		public void Dispose() {
			_mainBus.Unsubscribe<SystemMessage.SystemReady>(this);
			_mainBus.Unsubscribe<SystemMessage.BecomeLeader>(this);

			// a start that failed or was cancelled leaves these waiting on nothing
			_subsystemsStarted.TrySetCanceled();
			_tookLeadership.TrySetCanceled();
		}
	}
}
