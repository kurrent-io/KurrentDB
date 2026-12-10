// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Net;
using System.Net.Sockets;
using Grpc.Net.ClientFactory;
using Humanizer;
using KurrentDB.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace KurrentDB.Testing;

public sealed partial class NodeShim {
	sealed class EmbeddedNode : INode {
		// The Kontrol Plane needs to elect itself and appoint the database leader, which takes longer than the legacy startup
		static readonly TimeSpan KontrolPlaneReadinessTimeout = TimeSpan.FromMinutes(1);

		readonly NodeShimOptions _options;
		readonly ClusterVNodeApp _node;

		// The database directory of the Kontrol Plane node; or null if the database is in memory
		readonly string? _dataDirectory;

		public EmbeddedNode(NodeShimOptions options) {
			_options = options;

			var settings = new Dictionary<string, object?> {
				{ "KurrentDB:Application:Insecure", options.Insecure },
				{ "KurrentDB:Application:MaxAppendEventSize", 4.Megabytes().Bytes },
				{ "KurrentDB:Application:MaxAppendSize", 24.Megabytes().Bytes },
				{ "KurrentDB:Certificate:TrustedRootCertificatesPath", options.Embedded.TrustedRootCertificatesPath },
				{ "KurrentDB:CertificateFile:CertificateFile", options.Embedded.CertificateFile },
				{ "KurrentDB:CertificateFile:CertificatePrivateKeyFile", options.Embedded.CertificatePrivateKeyFile },
				{ "KurrentDB:Connectors:DataProtection:Token", "the-token" },
				{ "KurrentDB:Projection:RunProjections", options.Embedded.RunProjections },
				{ "KurrentDB:Projection:StartStandardProjections", options.Embedded.StartStandardProjections },
				{ "KurrentDB:Projection:ProjectionThreads", options.Embedded.ProjectionThreads },
			};

			if (options.Embedded.ChunkSize is { } chunkSize)
				settings["KurrentDB:Database:ChunkSize"] = chunkSize;

			if (options.ClusterIsUsingKontrolPlane) {
				_dataDirectory = Path.Combine(Path.GetTempPath(), "kurrentdb-tests", Guid.NewGuid().ToString("N"));

				// A single node is both a Kontrol Plane and a Data Plane node, so it appoints itself as the leader.
				// The Kontrol Plane doesn't support the in-memory database.
				settings["KurrentDB:Database:MemDb"] = false;
				settings["KurrentDB:Database:Db"] = _dataDirectory;
				settings["KurrentDB:KontrolPlane:IsKontrolPlaneNode"] = true;
				settings["KurrentDB:KontrolPlane:IsDataPlaneNode"] = true;
				// The node calls its own Kontrol Plane and Data Plane gRPC services through the advertised node port,
				// so the server must listen on the known port instead of a random one
				var (kontrollerPort, nodePort) = GetAvailablePorts();
				settings["KurrentDB:KontrolPlane:KontrollerPort"] = kontrollerPort;
				settings["KurrentDB:Interface:NodePort"] = nodePort;
			}

			_node = new(ConfigureServices, settings);
		}

		public ClusterVNodeOptions ClusterVNodeOptions => _node.ServerOptions;
		public IServiceProvider Services => _node.Services;
		public Uri Uri => _node.Services.GetServerLocalAddress(https: !_options.Insecure);

		// Both listeners are kept open until both ports are allocated, so the ports are distinct
		static (int, int) GetAvailablePorts() {
			var first = new TcpListener(IPAddress.Loopback, 0);
			var second = new TcpListener(IPAddress.Loopback, 0);
			try {
				first.Start();
				second.Start();
				return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
			} finally {
				first.Dispose();
				second.Dispose();
			}
		}

		// moved from ClusterVNodeTestContext
		static void ConfigureServices(ClusterVNodeOptions options, IServiceCollection services) {
			services
				.AddSingleton<ILoggerFactory, ToolkitTestLoggerFactory>()
				//.AddTestLogging()
				.AddTestTimeProvider();

			services.ConfigureAll<HttpClientFactoryOptions>(factory => {
				// //this must be switched on before creation of the HttpMessageHandler
				// AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

				factory.HttpMessageHandlerBuilderActions.Add(builder => {
					if (builder.PrimaryHandler is SocketsHttpHandler { } handler) {
						handler.AutomaticDecompression = DecompressionMethods.All;
						handler.SslOptions = new() {
							RemoteCertificateValidationCallback = (_, _, _, _) => true
						};
					}
				});
			});

			services.ConfigureAll<GrpcClientFactoryOptions>(factory =>
				factory.ChannelOptionsActions.Add(channel => {
					channel.UnsafeUseInsecureChannelCallCredentials = true;
				})
			);
		}

		public async Task InitializeAsync() {
			await _node.Start(_options.ClusterIsUsingKontrolPlane ? KontrolPlaneReadinessTimeout : null);
		}

		public async ValueTask DisposeAsync() {
			try {
				await _node.DisposeAsync();
			} finally {
				// The node can fail to shut down gracefully, so the directory is deleted anyway
				if (_dataDirectory is not null && Directory.Exists(_dataDirectory))
					Directory.Delete(_dataDirectory, recursive: true);
			}
		}
	}
}
