// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventStore.Plugins.Authentication;
using EventStore.Plugins.Authorization;
using EventStore.Plugins.Subsystems;
using KurrentDB.Auth.Ldaps;
using KurrentDB.Auth.LegacyAuthorizationWithStreamAuthorizationDisabled;
using KurrentDB.Auth.OAuth;
using KurrentDB.Auth.UserCertificates;
using KurrentDB.AutoScavenge;
using KurrentDB.Common.Exceptions;
using KurrentDB.Common.Options;
using KurrentDB.Core;
using KurrentDB.Core.Authentication;
using KurrentDB.Core.Authentication.InternalAuthentication;
using KurrentDB.Core.Authentication.PassthroughAuthentication;
using KurrentDB.Core.Authorization;
using KurrentDB.Core.Certificates;
using KurrentDB.Core.LogAbstraction;
using KurrentDB.Core.Services.Storage;
using KurrentDB.Core.Services.Storage.InMemory;
using KurrentDB.Core.Services.Transport.Http.Controllers;
using KurrentDB.Diagnostics.LogsEndpointPlugin;
using KurrentDB.Plugins.Api.V2;
using KurrentDB.Plugins.SchemaRegistry;
using KurrentDB.POC.ConnectedSubsystemsPlugin;
using KurrentDB.Projections.Core;
using KurrentDB.SecondaryIndexing;
using KurrentDB.Security.EncryptionAtRest;
using KurrentDB.TcpPlugin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Extensions.Logging;

namespace KurrentDB;

public class ClusterVNodeHostedService : IHostedLifecycleService {
	private static readonly ILogger Log = Serilog.Log.ForContext<ClusterVNodeHostedService>();

	private readonly ClusterVNodeOptions _options;

	public ClusterVNode Node { get; }

	private Task _nodeStopped;

	public ClusterVNodeHostedService(
		ClusterVNodeOptions options,
		CertificateProvider certificateProvider,
		IConfiguration configuration,
		out CancellationToken stopRequested) {

		ArgumentNullException.ThrowIfNull(options);

		options = LoadSubsystemsPlugins(options);

		// dev mode turns projections on as a convenience, which a build without them simply goes without:
		// only asking for them outright refuses to start below
		var projectionMode =
			options.DevMode.Dev && options.Projection.RunProjections == ProjectionType.None && ProjectionsSubsystem.IsAllowed
				? ProjectionType.System
				: options.Projection.RunProjections;
		var startStandardProjections = options.Projection.StartStandardProjections || options.DevMode.Dev;

		if (projectionMode >= ProjectionType.System && !ProjectionsSubsystem.IsAllowed)
			throw new InvalidOperationException(
				$"Could not run projections ({projectionMode}): this build does not include them. Set RunProjections to None.");

		_options = ProjectionsSubsystem.IsAllowed && projectionMode >= ProjectionType.System
			? options.WithPlugableComponent(new ProjectionsSubsystem(
				new ProjectionSubsystemOptions(
					options.Projection.ProjectionThreads,
					projectionMode,
					startStandardProjections,
					TimeSpan.FromMinutes(options.Projection.ProjectionsQueryExpiry),
					options.Projection.FaultOutOfOrderProjections,
					options.Projection.ProjectionCompilationTimeout,
					options.Projection.ProjectionExecutionTimeout,
					options.Projection.MaxProjectionStateSize,
					options.Projection.MaxPartitionStateCacheSize)))
			: options;

		var authorizationConfig = string.IsNullOrEmpty(_options.Auth.AuthorizationConfig)
			? _options.Application.Config
			: _options.Auth.AuthorizationConfig;

		var authenticationConfig = string.IsNullOrEmpty(_options.Auth.AuthenticationConfig)
			? _options.Application.Config
			: _options.Auth.AuthenticationConfig;

		(_options, var authProviderFactory) = GetAuthorizationProviderFactory();

		var virtualStreamReader = new VirtualStreamReader();
		var secondaryIndexReaders = new SecondaryIndexReaders();

		switch (_options.Database.DbLogFormat) {
			case DbLogFormat.V2: {
				if (SecondaryIndexingPlugin.IsAllowed) {
					if (SchemaRegistryPlugin.IsAllowed) {
						var secondaryIndexingPlugin = new SecondaryIndexingPlugin(secondaryIndexReaders);
						_options = _options.WithPlugableComponents(secondaryIndexingPlugin);
					} else {
						throw new InvalidOperationException("Could not run Secondary Indexing: It requires a build with SchemaRegistry.");
					}
				}

				var logFormatFactory = new LogV2FormatAbstractorFactory();
				var node = ClusterVNode.Create(_options, logFormatFactory, out stopRequested, GetAuthenticationProviderFactory(),
					authProviderFactory,
					virtualStreamReader,
					secondaryIndexReaders,
					[],
					certificateProvider,
					configuration);
				Node = node;
				break;
			}
			case DbLogFormat.ExperimentalV3: {
				throw new ArgumentOutOfRangeException(nameof(_options.Database.DbLogFormat), "Experimental format LogV3 has been removed.");
			}
			default:
				throw new ArgumentOutOfRangeException(nameof(_options.Database.DbLogFormat), "Unexpected log format specified.");
		}

		var enabledNodeSubsystems = ProjectionsSubsystem.IsAllowed && projectionMode >= ProjectionType.System
			? new[] { NodeSubsystems.Projections }
			: Array.Empty<NodeSubsystems>();

		RegisterWebControllers(enabledNodeSubsystems);
		return;

		(ClusterVNodeOptions, AuthorizationProviderFactory) GetAuthorizationProviderFactory() {
			if (_options.Application.AuthDisabled()) {
				return (_options, new(_ => new PassthroughAuthorizationProviderFactory()));
			}

			var modifiedOptions = _options;
			if (_options.Auth.AuthorizationType.Equals("internal", StringComparison.InvariantCultureIgnoreCase)) {
				var registryFactory = new AuthorizationPolicyRegistryFactory(_options, configuration);
				modifiedOptions = registryFactory
					.GetSubsystems()
					.Aggregate(modifiedOptions, (current, authSubsystem) => current.WithPlugableComponent(authSubsystem));

				var internalFactory = new AuthorizationProviderFactory(components =>
					new InternalAuthorizationProviderFactory(registryFactory.Create(components.MainQueue)));
				return (modifiedOptions, internalFactory);
			}

			var authorizationTypeToPlugin = new Dictionary<string, AuthorizationProviderFactory>();
			var authzPlugins = new List<IAuthorizationPlugin>();

			if (LegacyAuthorizationWithStreamAuthorizationDisabledPlugin.IsAllowed)
				authzPlugins.Add(new LegacyAuthorizationWithStreamAuthorizationDisabledPlugin());

			foreach (var potentialPlugin in authzPlugins) {
				try {
					var commandLine = potentialPlugin.CommandLineName.ToLowerInvariant();
					Log.Information(
						"Loaded authorization plugin: {plugin} version {version} (Command Line: {commandLine})",
						potentialPlugin.Name, potentialPlugin.Version, commandLine);
					authorizationTypeToPlugin.Add(commandLine,
						new(_ => potentialPlugin.GetAuthorizationProviderFactory(authorizationConfig))
					);
				} catch (Exception ex) {
					Log.Error(ex, "Error loading authentication plugin.");
				}
			}

			if (!authorizationTypeToPlugin.TryGetValue(_options.Auth.AuthorizationType.ToLowerInvariant(), out var factory)) {
				throw new ApplicationInitializationException(
					$"""
					 The authorization type {_options.Auth.AuthorizationType} is not recognised.
					 Valid options for authorization are: {string.Join(", ", authorizationTypeToPlugin.Keys)}.
					 """);
			}

			return (modifiedOptions, factory);
		}

		AuthenticationProviderFactory GetAuthenticationProviderFactory() {
			if (_options.Application.AuthDisabled()) {
				return new AuthenticationProviderFactory(_ => new PassthroughAuthenticationProviderFactory());
			}

			var authenticationTypeToPlugin = new Dictionary<string, AuthenticationProviderFactory> {
				{
					"internal", new AuthenticationProviderFactory(components =>
						new InternalAuthenticationProviderFactory(components, _options.DefaultUser))
				}
			};

			var loggerFactory = new SerilogLoggerFactory();
			var authPlugins = new List<IAuthenticationPlugin>();

			if (LdapsAuthenticationPlugin.IsAllowed)
				authPlugins.Add(new LdapsAuthenticationPlugin(configuration, nameof(_options.Auth.AuthenticationConfig), loggerFactory));

			if (OAuthAuthenticationPlugin.IsAllowed)
				authPlugins.Add(new OAuthAuthenticationPlugin(configuration, nameof(_options.Auth.AuthenticationConfig), loggerFactory));

			foreach (var potentialPlugin in authPlugins) {
				try {
					var commandLine = potentialPlugin.CommandLineName.ToLowerInvariant();
					Log.Information(
						"Loaded authentication plugin: {plugin} version {version} (Command Line: {commandLine})",
						potentialPlugin.Name, potentialPlugin.Version, commandLine);
					authenticationTypeToPlugin.Add(commandLine,
						new AuthenticationProviderFactory(_ =>
							potentialPlugin.GetAuthenticationProviderFactory(authenticationConfig)));
				} catch (Exception ex) {
					Log.Error(ex, "Error loading authentication plugin.");
				}
			}

			return authenticationTypeToPlugin.TryGetValue(_options.Auth.AuthenticationType.ToLowerInvariant(),
				out var factory)
				? factory
				: throw new ApplicationInitializationException(
					$"""
					 The authentication type {_options.Auth.AuthenticationType} is not recognised.
					 Valid options for authentication are: {string.Join(", ", authenticationTypeToPlugin.Keys)}.
					 """);
		}

		static ClusterVNodeOptions LoadSubsystemsPlugins(ClusterVNodeOptions options) {
			var plugins = new List<ISubsystemsPlugin>();

			if (OtlpExporterPlugin.OtlpExporterPlugin.IsAllowed)
				plugins.Add(new OtlpExporterPlugin.OtlpExporterPlugin());

			if (UserCertificatesPlugin.IsAllowed)
				plugins.Add(new UserCertificatesPlugin());

			if (LogsEndpointPlugin.IsAllowed)
				plugins.Add(new LogsEndpointPlugin());

			if (EncryptionAtRestPlugin.IsAllowed)
				plugins.Add(new EncryptionAtRestPlugin());

			plugins.Add(new ConnectedSubsystemsPlugin());

			if (AutoScavengePlugin.IsAllowed)
				plugins.Add(new AutoScavengePlugin());

			if (TcpApiPlugin.IsAllowed)
				plugins.Add(new TcpApiPlugin());

			if (SchemaRegistryPlugin.IsAllowed)
				plugins.Add(new SchemaRegistryPlugin());

			if (ApiV2Plugin.IsAllowed)
				plugins.Add(new ApiV2Plugin());

			foreach (var plugin in plugins) {
				Log.Information("Loaded SubsystemsPlugin plugin: {plugin} {version}.",
					plugin.CommandLineName,
					plugin.Version);
				var subsystems = plugin.GetSubsystems();
				options = subsystems.Aggregate(options, (current, subsystem) => current.WithPlugableComponent(subsystem));
			}

			return options;
		}
	}

	private void RegisterWebControllers(NodeSubsystems[] enabledNodeSubsystems) {
		if (!_options.Interface.DisableAdminUi) {
			Node.HttpService.SetupController(new ClusterWebUiController(Node.MainQueue, enabledNodeSubsystems));
		}
	}

	public Task StartAsync(CancellationToken cancellationToken) =>
		_options.Application.WhatIf ? Task.CompletedTask : Node.StartAsync(waitUntilReady: false, cancellationToken);

	public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	// The node starts shutting down as soon as the host begins stopping, rather than when its turn comes, so it shuts
	// down alongside the hosted services the host stops before it, such as Kestrel draining its connections.
	public Task StoppingAsync(CancellationToken cancellationToken) {
		_nodeStopped = Node.StopAsync(cancellationToken: cancellationToken);
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken) =>
		_nodeStopped ?? Node.StopAsync(cancellationToken: cancellationToken);

	public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
