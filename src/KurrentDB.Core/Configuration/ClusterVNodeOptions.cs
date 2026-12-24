// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

// ReSharper disable CheckNamespace

#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using EventStore.Plugins;
using EventStore.Plugins.Subsystems;
using KurrentDB.Common.Configuration;
using KurrentDB.Common.Exceptions;
using KurrentDB.Common.Log;
using KurrentDB.Common.Options;
using KurrentDB.Common.Utils;
using KurrentDB.Core.Configuration;
using KurrentDB.Core.Configuration.Sources;
using KurrentDB.Core.Index;
using KurrentDB.Core.Services.Monitoring;
using KurrentDB.Core.TransactionLog.Chunks;
using KurrentDB.Core.Util;
using Microsoft.Extensions.Configuration;
using Quickenshtein;

namespace KurrentDB.Core;

[PublicAPI]
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public partial record ClusterVNodeOptions {
	public ClusterVNodeOptions() => FileStreamExtensions.ConfigureFlush(Database.UnsafeDisableFlushToDisk);

	public IConfigurationRoot? ConfigurationRoot { get; init; }
	[OptionGroup] public ApplicationOptions Application { get; init; } = new();
	[OptionGroup] public DevModeOptions DevMode { get; init; } = new();
	[OptionGroup] public DefaultUserOptions DefaultUser { get; init; } = new();
	[OptionGroup] public LoggingOptions Logging { get; init; } = new();
	[OptionGroup] public AuthOptions Auth { get; init; } = new();
	[OptionGroup] public CertificateOptions Certificate { get; init; } = new();
	[OptionGroup] public CertificateFileOptions CertificateFile { get; init; } = new();
	[OptionGroup] public CertificateStoreOptions CertificateStore { get; init; } = new();
	[OptionGroup] public KontrolPlaneOptions KontrolPlane { get; init; } = new();
	[OptionGroup] public ClusterOptions Cluster { get; init; } = new();
	[OptionGroup] public DatabaseOptions Database { get; init; } = new();
	[OptionGroup] public GrpcOptions Grpc { get; init; } = new();
	[OptionGroup] public InterfaceOptions Interface { get; init; } = new();
	[OptionGroup] public ProjectionOptions Projection { get; init; } = new();
	public UnknownOptions Unknown { get; init; } = new([]);

	public byte IndexBitnessVersion { get; init; } = PTableVersions.IndexV4;

	public X509Certificate2? ServerCertificate { get; init; }
	public X509Certificate2Collection? TrustedRootCertificates { get; init; }
	public IReadOnlyList<IPlugableComponent> PlugableComponents { get; init; } = [];

	public IReadOnlyList<ISubsystem> Subsystems => PlugableComponents.OfType<ISubsystem>().ToArray();

	public bool UnknownOptionsDetected => Unknown.Options.Any();

	public static ClusterVNodeOptions FromConfiguration(IConfigurationRoot configurationRoot) {
		var configuration = configurationRoot.GetRequiredSection(KurrentConfigurationKeys.Prefix);

		// with full keys we would not even need to do all these binds, just a single one
		// configurationRoot.BindOptions<ClusterVNodeOptions>();
		var options = new ClusterVNodeOptions {
			Application = configuration.BindOptions<ApplicationOptions>(),
			DevMode = configuration.BindOptions<DevModeOptions>(),
			DefaultUser = configuration.BindOptions<DefaultUserOptions>(),
			Logging = configuration.BindOptions<LoggingOptions>(),
			Auth = configuration.BindOptions<AuthOptions>(),
			Certificate = configuration.BindOptions<CertificateOptions>(),
			CertificateFile = configuration.BindOptions<CertificateFileOptions>(),
			CertificateStore = configuration.BindOptions<CertificateStoreOptions>(),
			KontrolPlane = configuration.BindOptions<KontrolPlaneOptions>().WithSeedArrays(configurationRoot),
			Cluster = configuration.BindOptions<ClusterOptions>().WithSeedArrays(configurationRoot),
			Database = configuration.BindOptions<DatabaseOptions>(),
			Grpc = configuration.BindOptions<GrpcOptions>(),
			Interface = configuration.BindOptions<InterfaceOptions>(),
			Projection = configuration.BindOptions<ProjectionOptions>(),

			Unknown = UnknownOptions.FromConfiguration(configuration),
			ConfigurationRoot = configurationRoot,
			LoadedOptions = GetLoadedOptions(configurationRoot)
		};

		return options;
	}

	// null means the seed is not supplied as an array by the provider that takes precedence, so the scalar binding stands
	private static IReadOnlyList<EndPoint>? ParseSeedArray(IConfigurationRoot configurationRoot, string option) {
		var key = $"{KurrentConfigurationKeys.Prefix}:{option}";
		try {
			return GossipSeedConverter.ParseArray(configurationRoot, key);
		} catch (Exception ex) {
			throw new InvalidConfigurationException($"Failed to convert configuration value at '{key}'. {ex.Message.TrimEnd('.')}.");
		}
	}

	[Description("Default User Options")]
	public record DefaultUserOptions : IConfigurationBinder<DefaultUserOptions> {
		[Description("Admin Default password"), Sensitive, EnvironmentOnly("The Admin user password can only be set using Environment Variables")]
		public string DefaultAdminPassword { get; set; } = "changeit";

		[Description("Ops Default password"), Sensitive, EnvironmentOnly("The Ops user password can only be set using Environment Variables")]
		public string DefaultOpsPassword { get; set; } = "changeit";

		static DefaultUserOptions IConfigurationBinder<DefaultUserOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<DefaultUserOptions>()!;
	}

	[Description("Dev Mode Options")]
	public record DevModeOptions : IConfigurationBinder<DevModeOptions> {
		[Description("Runs KurrentDB in dev mode. This will create and add dev certificates to your certificate store, enable atompub over http, and run standard projections.")]
		public bool Dev { get; set; } = false;

		[Description("Removes any dev certificates installed on this computer without starting KurrentDB.")]
		public bool RemoveDevCerts { get; set; } = false;

		[Description("Path to a PFX file where the dev certificate is stored. " +
					 "If the file exists, the certificate is loaded from it. " +
					 "If not, a new certificate is generated and saved there. " +
					 "A .crt file with the public certificate is also written alongside for client trust. " +
					 "Useful in containers where the home directory may not be writable.")]
		public string? DevCertPath { get; set; }

		static DevModeOptions IConfigurationBinder<DevModeOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<DevModeOptions>()!;
	}

	[Description("Application Options")]
	public record ApplicationOptions : IConfigurationBinder<ApplicationOptions> {
		[Description("Show help.")] public bool Help { get; set; } = false;

		[Description("Show version.")] public bool Version { get; set; } = false;

		[Description("Configuration files.")]
		public string Config { get; set; } = DefaultFiles.DefaultConfigPath;

		[Description("Print effective configuration to console and then exit.")]
		public bool WhatIf { get; set; } = false;

		[Description("Allows KurrentDB to run with unknown configuration options present.")]
		public bool AllowUnknownOptions { get; set; } = false;

		[Description("Disable HTTP caching.")] public bool DisableHttpCaching { get; set; } = false;

		[Description("The number of seconds between statistics gathers."),
		 Unit("s")]
		public int StatsPeriodSec { get; set; } = 30;

		[Description("The number of threads to use for pool of worker services. Set to '0' to scale automatically (Default)")]
		[Deprecated("This setting no longer has an effect. The workers automatically scale as necessary")]
		public int WorkerThreads { get; set; } = 0;

		[Description("Enables the tracking of various histograms in the backend, " +
					 "typically only used for debugging, etc.")]
		[Deprecated("The EnableHistograms setting has been deprecated as of version 24.10.0 and currently has no effect. " +
					"Please contact Kurrent if this feature is of interest to you.")]
		public bool EnableHistograms { get; set; } = false;

		[Description("Log Http Requests and Responses before processing them.")]
		public bool LogHttpRequests { get; set; } = false;

		[Description("Log the failed authentication attempts.")]
		public bool LogFailedAuthenticationAttempts { get; set; } = false;

		[Description("Skip Index Scan on Reads. This skips the index scan which was used " +
					 "to stop reading duplicates.")]
		public bool SkipIndexScanOnReads { get; set; } = false;

		[Description("The maximum size of appends, in bytes. This is the total size of all records in the append request. May not exceed 256MB.")]
		public int MaxAppendSize { get; set; } = TFConsts.ChunkSize;

		[Description("The maximum size of an individual record in an append request received over gRPC or HTTP, in bytes.")]
		public int MaxAppendEventSize { get; set; } = TFConsts.MaxLogRecordSize;

		[Description("Disable Authentication, Authorization and TLS on all TCP/HTTP interfaces.")]
		public bool Insecure { get; set; } = false;

		[Description("Disable TLS on all TCP/HTTP interfaces. Authentication and authorization remain active. " +
		             "Credentials will be transmitted in cleartext. A --cluster-secret is required when --disable-tls is true.")]
		public bool DisableTls { get; set; } = false;

		public bool TlsDisabled() => Insecure || DisableTls;
		public bool AuthDisabled() => Insecure;

		/// <summary>
		/// True iff the ClusterSecret is used to authenticate inter-node traffic:
		/// whenever TLS is disabled and authentication is still on. With TLS, peers
		/// authenticate by mTLS; in --insecure there is no auth. Cluster size is not
		/// part of the predicate: even a single-node deployment has in-process internal
		/// HTTP callers (e.g. AutoScavenge calling its own admin endpoints) and may in
		/// future host a read-only replica.
		/// </summary>
		public bool UsesClusterSecret() => TlsDisabled() && !AuthDisabled();

		[Description("Allow anonymous access to HTTP API endpoints.")]
		public bool AllowAnonymousEndpointAccess { get; set; } = false;

		[Description("Allow anonymous access to streams.")]
		public bool AllowAnonymousStreamAccess { get; set; } = false;

		[Description("Overrides anonymous access for the gossip endpoint. If set to true, the gossip endpoint will accept anonymous access. " +
					 $"Otherwise anonymous access will be dis/allowed based on the value of the '{nameof(AllowAnonymousEndpointAccess)}' option")]
		public bool OverrideAnonymousEndpointAccessForGossip { get; set; } = true;

		[Description("Disable telemetry data collection."), EnvironmentOnly("You can only opt-out of telemetry using Environment Variables")]
		public bool TelemetryOptout { get; set; } = false;

		static ApplicationOptions IConfigurationBinder<ApplicationOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<ApplicationOptions>()!;
	}

	[Description("Authentication/Authorization Options")]
	public record AuthOptions : IConfigurationBinder<AuthOptions> {
		[Description("The type of authorization to use.")]
		public string AuthorizationType { get; set; } = "internal";

		[Description("Path to the configuration file for authorization configuration (if applicable).")]
		public string? AuthorizationConfig { get; set; }

		[Description("The type of Authentication to use.")]
		public string AuthenticationType { get; set; } = "internal";

		[Description("Path to the configuration file for Authentication configuration (if applicable).")]
		public string? AuthenticationConfig { get; set; }

		static AuthOptions IConfigurationBinder<AuthOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<AuthOptions>()!;
	}

	[Description("Certificate Options (from file)")]
	public record CertificateFileOptions : IConfigurationBinder<CertificateFileOptions> {
		[Description("The path to a PKCS #12 (.p12/.pfx) or an X.509 (.pem, .crt, .cer, .der) certificate file. " +
					 "If you have intermediate certificates, they should be bundled together in a PEM or PKCS #12 file containing the node's certificate followed by the intermediate certificates.")]
		public string? CertificateFile { get; set; }

		[Description("The path to the certificate private key file (.key) if an X.509 (.pem, .crt, .cer, .der) " +
					 "certificate file is provided.")]
		public string? CertificatePrivateKeyFile { get; set; }

		[Description("The password to the certificate if a PKCS #12 (.p12/.pfx) certificate file is provided."),
		 Sensitive]
		public string? CertificatePassword { get; set; }

		[Description("The password to the certificate private key file if an encrypted PKCS #8 private key file is provided."),
		 Sensitive]
		public string? CertificatePrivateKeyPassword { get; set; }

		static CertificateFileOptions IConfigurationBinder<CertificateFileOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<CertificateFileOptions>()!;
	}

	[Description("Certificate Options")]
	public record CertificateOptions : IConfigurationBinder<CertificateOptions> {
		[Description("The path to a directory which contains trusted X.509 (.pem, .crt, .cer, .der) " +
					 "root certificate files.")]
		public string? TrustedRootCertificatesPath { get; set; } =
			Locations.DefaultTrustedRootCertificateDirectory;

		[Description("The pattern the CN (Common Name) of a connecting KurrentDB node must match to be authenticated. A wildcard FQDN can be specified if using wildcard certificates or if the CN is not the same on all nodes. Leave empty to automatically use the CN of this node's certificate.")]
		public string CertificateReservedNodeCommonName { get; set; } = string.Empty;

		[Description(
			"When set to true, incoming connections will be successfully authenticated as nodes even if their certificate does not " +
			"have the clientAuth EKU. The chain of trust, expiration, and common name of the certificate will still be validated. " +
			"Please consider whether this is appropriate for your deployment. " +
			"This allows KurrentDB to operate using certificates signed by public CAs that no longer issue certificates with the clientAuth EKU.")]
		public bool DisableClientAuthEkuValidation { get; set; } = false;

		static CertificateOptions IConfigurationBinder<CertificateOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<CertificateOptions>()!;
	}

	[Description("Certificate Options (from store)")]
	public record CertificateStoreOptions : IConfigurationBinder<CertificateStoreOptions> {
		[Description("The certificate store location name.")]
		public string CertificateStoreLocation { get; set; } = string.Empty;

		[Description("The certificate store name.")]
		public string CertificateStoreName { get; set; } = string.Empty;

		[Description("The certificate store subject name.")]
		public string CertificateSubjectName { get; set; } = string.Empty;

		[Description("The certificate fingerprint/thumbprint.")]
		public string CertificateThumbprint { get; set; } = string.Empty;

		[Description("The name of the certificate store that contains the trusted root certificate.")]
		public string TrustedRootCertificateStoreName { get; set; } = string.Empty;

		[Description("The certificate store location that contains the trusted root certificate.")]
		public string TrustedRootCertificateStoreLocation { get; set; } = string.Empty;

		[Description("The trusted root certificate subject name.")]
		public string TrustedRootCertificateSubjectName { get; set; } = string.Empty;

		[Description("The trusted root certificate fingerprint/thumbprint.")]
		public string TrustedRootCertificateThumbprint { get; set; } = string.Empty;

		static CertificateStoreOptions IConfigurationBinder<CertificateStoreOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<CertificateStoreOptions>()!;
	}

	[Description("Kontrol Plane Options")]
	public record KontrolPlaneOptions : IConfigurationBinder<KontrolPlaneOptions> {
		private IReadOnlyList<EndPoint> _bootstrapSeed = [];
		private IReadOnlyList<EndPoint> _apiSeed = [];

		[Description($"Sets this node as a Kontrol Plane node. Defaults to false. " +
		             $"If neither {nameof(IsKontrolPlaneNode)} nor {nameof(IsDataPlaneNode)} are true, the legacy elections mechanism is used. " +
		             $"Turning it off discards the Kontrol Plane state on this node, including the leases.")]
		public bool IsKontrolPlaneNode { get; set; } = false;

		[Description($"Sets this node as a Data Plane node. Defaults to false. " +
					 $"If neither {nameof(IsKontrolPlaneNode)} nor {nameof(IsDataPlaneNode)} are true, the legacy elections mechanism is used.")]
		public bool IsDataPlaneNode { get; set; } = false;

		[Description("The TCP port used by Kontrol Plane for replication.")]
		public int KontrollerPort { get; set; } = 3113;

		[Description("Host name other Kontrol Plane nodes can reach this one on.")]
		public string? KontrollerHostAdvertiseAs { get; set; } = null;

		[Description("Port other Kontrol Plane Nodes can reach this one on.")]
		public int KontrollerPortAdvertiseAs { get; set; } = 0;

		[Description("Kontrol Plane TCP endpoints for Kontrol Plane nodes to discover each other during bootstrapping."),
		 ConfigurationArray]
		public string KontrolPlaneBootstrapSeed {
			get => GossipSeedConverter.ToString(_bootstrapSeed);
			set => _bootstrapSeed = IReadOnlyList<EndPoint>.ParseConfigurationValue(value);
		}

		internal IReadOnlyList<EndPoint> GetKontrolPlaneBootstrapSeed()
			=> _bootstrapSeed;

		[Description("Kontrol Plane gRPC API endpoints for discovery by Data Plane nodes."), ConfigurationArray]
		public string KontrolPlaneApiSeed {
			get => GossipSeedConverter.ToString(_apiSeed);
			set => _apiSeed = IReadOnlyList<EndPoint>.ParseConfigurationValue(value);
		}

		internal IReadOnlyList<EndPoint> GetKontrolPlaneApiSeed()
			=> _apiSeed;

		[Description("The lower bound, in ms, of the election timeout for the Kontrol Plane's own Raft " +
		             "cluster. Each node picks a timeout at random between the lower and upper bounds."),
		 Unit("ms")]
		public int KontrolPlaneLowerElectionTimeoutMs { get; set; } = 700;

		[Description("The upper bound, in ms, of the election timeout for the Kontrol Plane's own Raft " +
					 "cluster. Each node picks a timeout at random between the lower and upper bounds."),
		 Unit("ms")]
		public int KontrolPlaneUpperElectionTimeoutMs { get; set; } = 1_000;

		[Description("Kontrol Plane will appoint another database leader if the current leader does not " +
					 "renew its appointment within this many milliseconds. Renewal rate is 50% of this."),
		 Unit("ms")]
		public int KontrolPlaneAppointmentTimeoutMs { get; set; } = 1_000;

		// Binds the seeds supplied as scalars. Seeds supplied as arrays are applied by WithSeedArrays,
		// which needs the configuration root to tell which provider takes precedence.
		static KontrolPlaneOptions IConfigurationBinder<KontrolPlaneOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<KontrolPlaneOptions>()!;

		internal KontrolPlaneOptions WithSeedArrays(IConfigurationRoot configurationRoot) => this with {
			_bootstrapSeed = ParseSeedArray(configurationRoot, nameof(KontrolPlaneBootstrapSeed)) ?? _bootstrapSeed,
			_apiSeed = ParseSeedArray(configurationRoot, nameof(KontrolPlaneApiSeed)) ?? _apiSeed,
		};
	}

	[Description("Cluster Options")]
	public record ClusterOptions : IConfigurationBinder<ClusterOptions> {
		private IReadOnlyList<EndPoint> _gossipSeed = [];

		[Description("The maximum number of entries to keep in the stream info cache.")]
		public int StreamInfoCacheCapacity { get; set; } = 100_000;

		[Description("The number of nodes in the cluster.")]
		public int ClusterSize { get; set; } = 1;

		[Description("The node priority used during leader election. This is a hint to the election algorithm but does not guarantee the outcome of the election.")]
		public int NodePriority { get; set; } = 0;

		[Description("Whether to use DNS lookup to discover other cluster nodes.")]
		public bool DiscoverViaDns { get; set; } = true;

		[Description("DNS name from which other nodes can be discovered.")]
		public string ClusterDns { get; set; } = "fake.dns";

		[Description("The port on which cluster nodes' managers are running.")]
		public int ClusterGossipPort { get; set; } = 2113;

		[Description("Endpoints for other cluster nodes from which to seed gossip."), ConfigurationArray]
		public string GossipSeed {
			get => GossipSeedConverter.ToString(_gossipSeed);
			set => _gossipSeed = IReadOnlyList<EndPoint>.ParseConfigurationValue(value);
		}

		internal IReadOnlyList<EndPoint> GetGossipSeed() => _gossipSeed;

		[Description("Shared secret used by cluster nodes to authenticate with each other when TLS is disabled. " +
		             "Required when --disable-tls is set. Has no effect when TLS is enabled (nodes will authenticate by mTLS). " +
		             "Note that since TLS is disabled the secret will be sent in clear text.")]
		[Sensitive]
		public string ClusterSecret { get; set; } = "";

		[Description("The interval, in ms, nodes should try to gossip with each other."),
		 Unit("ms")]
		public int GossipIntervalMs { get; set; } = 2_000;

		[Description("The amount of drift, in ms, between clocks on nodes allowed before gossip is rejected."),
		 Unit("ms")]
		public int GossipAllowedDifferenceMs { get; set; } = 60_000;

		[Description("The timeout, in ms, on gossip to another node."),
		 Unit("ms")]
		public int GossipTimeoutMs { get; set; } = 2_500;

		[Description("Sets this node as a read only replica that is not allowed to participate in elections " +
					 "or accept writes from clients.")]
		public bool ReadOnlyReplica { get; set; } = false;

		[Description("Sets this node as an Archiver node. Requires ReadOnlyReplica to be true. Experimental.")]
		public bool Archiver { get; set; } = false;

		[Description("Allow more nodes than the cluster size to join the cluster as clones. " +
					 "(UNSAFE: can cause data loss if a clone is promoted as leader)")]
		public bool UnsafeAllowSurplusNodes { get; set; } = false;

		[Description("The number of seconds a dead node will remain in the gossip before being pruned."),
		 Unit("s")]
		public int DeadMemberRemovalPeriodSec { get; set; } = 1_800;

		[Description("The timeout, in milliseconds, on election messages to other nodes."),
		 Unit("ms")]
		public int LeaderElectionTimeoutMs { get; set; } = 1_000;

		public int QuorumSize => ClusterSize == 1 ? 1 : ClusterSize / 2 + 1;

		// Binds the seed supplied as a scalar. A seed supplied as an array is applied by WithSeedArrays,
		// which needs the configuration root to tell which provider takes precedence.
		static ClusterOptions IConfigurationBinder<ClusterOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<ClusterOptions>()!;

		internal ClusterOptions WithSeedArrays(IConfigurationRoot configurationRoot) => this with {
			_gossipSeed = ParseSeedArray(configurationRoot, nameof(GossipSeed)) ?? _gossipSeed,
		};
	}

	[Description("Database Options")]
	public record DatabaseOptions : IConfigurationBinder<DatabaseOptions> {
		[Description("The minimum flush delay in milliseconds."),
		 Unit("ms")]
		public double MinFlushDelayMs { get; set; } = TFConsts.MinFlushDelayMs.TotalMilliseconds;

		[Description("Disables the merging of chunks when scavenge is running.")]
		public bool DisableScavengeMerging { get; set; } = false;

		[Description("The number of days to keep scavenge history."),
		Unit("d")]
		public int ScavengeHistoryMaxAge { get; set; } = 30;

		[Description("The number of chunks to cache in unmanaged memory.")]
		public int CachedChunks { get; set; } = -1;

		[Description("The amount of unmanaged memory to use for caching chunks in bytes.")]
		public long ChunksCacheSize { get; set; } = TFConsts.ChunksCacheSize;

		[Description("Adjusts the maximum size of a mem table.")]
		public int MaxMemTableSize { get; set; } = 1_000_000;

		[Description("The number of events to read per candidate in the case of a hash collision.")]
		public int HashCollisionReadLimit { get; set; } = 100;

		[Description("The path the db should be loaded/saved to.")]
		public string Db { get; set; } = Locations.DefaultDataDirectory;

		[Description("The path the index should be loaded/saved to.")]
		public string? Index { get; set; } = null;

		[Description("The type of transformation to apply to the database.")]
		public string Transform { get; set; } = "identity";

		[Description("Keep everything in memory, no directories or files are created.")]
		[Deprecated("MemDb is deprecated and will be removed in a future version. Please contact Kurrent if your use case requires it.")]
		public bool MemDb { get; set; } = false;

		[Description("Creates a Bloom filter file for each new index file to speed up index reads.")]
		public bool UseIndexBloomFilters { get; set; } = true;

		[Description("The maximum number of entries to keep in each index cache.")]
		public int IndexCacheSize { get; set; } = 0;

		[Description("Bypasses the checking of file hashes of database during startup " +
					 "(allows for faster startup).")]
		public bool SkipDbVerify { get; set; } = false;

		[Description("Enables Write Through when writing to the file system, this bypasses filesystem caches.")]
		public bool WriteThrough { get; set; } = false;

		[Description("Enables Unbuffered/DirectIO when writing to the file system, this bypasses filesystem " +
					 "caches.")]
		[Deprecated("The Unbuffered setting has been deprecated as of version 24.6.0 and currently has no effect. " +
					"Please contact Kurrent if this feature is of interest to you.")]
		public bool Unbuffered { get; set; } = false;

		[Description("The initial number of readers to start when opening a TFChunk.")]
		[Deprecated("The ChunkInitialReaderCount parameter has been deprecated as of version 24.6.0 and currently has no effect.")]
		public int ChunkInitialReaderCount { get; set; } = 5;

		[Description("Prepare timeout (in milliseconds)."),
		 Unit("ms")]
		public int PrepareTimeoutMs { get; set; } = 2_000;

		[Description("Commit timeout (in milliseconds)."),
		 Unit("ms")]
		public int CommitTimeoutMs { get; set; } = 2_000;

		[Description("Write timeout (in milliseconds)."),
		 Unit("ms")]
		public int WriteTimeoutMs { get; set; } = 2_000;

		[Description("Disable flushing to disk. (UNSAFE: on power off)")]
		public bool UnsafeDisableFlushToDisk { get; set; }

		[Description("Disables Hard Deletes. (UNSAFE: use to remove hard deletes)")]
		[Deprecated("This setting is unsafe and not recommended")]
		public bool UnsafeIgnoreHardDelete { get; set; } = false;

		[Description("Bypasses the checking of file hashes of indexes during startup and after index merges " +
					 "(allows for faster startup and less disk pressure after merges).")]
		public bool SkipIndexVerify { get; set; } = false;

		[Description("Sets the depth to cache for the mid point cache in index.")]
		public int IndexCacheDepth { get; set; } = 16;

		[Description("Change the way the DB files are opened to reduce their stickiness in the system file cache.")]
		public bool ReduceFileCachePressure { get; set; } = false;

		[Description("Number of threads to be used to initialize the database. " +
					 "Will be capped at host processor count.")]
		public int InitializationThreads { get; set; } = 1;

		[Description("The number of reader threads to use for processing reads. Set to '0' to scale automatically (Default)")]
		public int ReaderThreadsCount { get; set; } = 0;

		[Description("During large Index Merge operations, writes may be slowed down. Set this to the maximum " +
					 "index file level for which automatic merges should happen. Merging indexes above this level " +
					 "should be done manually.")]
		public int MaxAutoMergeIndexLevel { get; set; } = int.MaxValue;

		[Description("Set this option to write statistics to the database.")]
		public bool WriteStatsToDb {
			get => (StatsStorage.Stream & StatsStorage) != 0;
			set => StatsStorage =
				value
					? StatsStorage.StreamAndFile
					: StatsStorage.File; // TODO SS: not sure if we should do this here
		}

		[Description("When truncate.chk is set, the database will be truncated on startup. " +
					 "This is a safety check to ensure large amounts of data truncation does not happen " +
					 "accidentally. This value should be set in the low 10,000s for allow for " +
					 "standard cluster recovery operations. -1 is no max.")]
		public long MaxTruncation { get; set; } = 256 * 1_024 * 1_024;

		public int ChunkSize { get; set; } = TFConsts.ChunkSize;

		public StatsStorage StatsStorage { get; set; } = StatsStorage.File;

		[Description("The log format version to use for storing the event log. " +
					 "V3 is currently in development and should only be used for testing purposes.")]
		public DbLogFormat DbLogFormat { get; set; } = DbLogFormat.V2;

		[Description("The amount of memory & disk space, in bytes, to use for the stream existence filter. " +
					 "This should be set to roughly the maximum number of streams you expect to have in your database, " +
					 "i.e if you expect to have a max of 500 million streams, use a value of 500 megabytes. " +
					 "The value you select should also fit entirely in memory to avoid any performance degradation. " +
					 "Use 0 to disable the filter. Resizing the filter will cause a full rebuild.")]
		public long StreamExistenceFilterSize { get; set; } = Opts.StreamExistenceFilterSizeDefault;

		[Description("The page size of the scavenge database.")]
		public int ScavengeBackendPageSize { get; set; } = Opts.ScavengeBackendPageSizeDefault;

		[Description("The amount of memory to use for backend caching in bytes.")]
		public long ScavengeBackendCacheSize { get; set; } = Opts.ScavengeBackendCacheSizeDefault;

		[Description("The number of stream hashes to remember when checking for collisions.")]
		public int ScavengeHashUsersCacheCapacity { get; set; } = Opts.ScavengeHashUsersCacheCapacityDefault;

		[Description($"The amount of disk space in bytes that can be allocated by embedded DuckDB for temporary files. " +
					 $"Defaults to 90% of the available disk space on the {nameof(SqlEngineTempDirectory)} volume.")]
		public long SqlEngineTempDirectorySizeLimit { get; set; }

		[Description("Memory limit in bytes for embedded DuckDB. Zero uses 25% of runtime-available memory.")]
		public long SqlEngineMemoryLimit { get; set; }

		[Description("Directory for embedded DuckDB to write temp files. " +
					 "Must not be used for other files, *.tmp files will automatically be removed. " +
					 "Defaults to <DB Directory>/kurrent.ddb.tmp/")]
		public string SqlEngineTempDirectory { get; set; } = "";

		static DatabaseOptions IConfigurationBinder<DatabaseOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<DatabaseOptions>()!;
	}

	[Description("gRPC Options")]
	public record GrpcOptions : IConfigurationBinder<GrpcOptions> {
		[Description("The gzip compression level applied to gRPC responses. Higher levels reduce network traffic at the cost of more CPU. " +
					 "Allowed values: 'NoCompression', 'Fastest', 'Optimal', 'SmallestSize'. " +
					 "Only applies when the client advertises gzip support.")]
		public CompressionLevel CompressionLevel { get; set; } = CompressionLevel.Optimal;

		[Description("Controls the period (in milliseconds) after which a keepalive ping " +
					 "is sent on the transport."),
		 Unit("ms")]
		public int KeepAliveInterval { get; set; } = 10_000;

		[Description("Controls the amount of time (in milliseconds) the sender of the keepalive ping waits " +
					 "for an acknowledgement. If it does not receive an acknowledgment within this time, " +
					 "it will close the connection."),
		 Unit("ms")]
		public int KeepAliveTimeout { get; set; } = 10_000;

		internal static GrpcOptions FromConfiguration(IConfiguration configurationRoot) => new() {
			CompressionLevel = configurationRoot.GetValue<CompressionLevel>(nameof(CompressionLevel)),
			KeepAliveInterval = configurationRoot.GetValue<int>(nameof(KeepAliveInterval)),
			KeepAliveTimeout = configurationRoot.GetValue<int>(nameof(KeepAliveTimeout))
		};

		static GrpcOptions IConfigurationBinder<GrpcOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<GrpcOptions>()!;
	}

	[Description("Interface Options")]
	public record InterfaceOptions : IConfigurationBinder<InterfaceOptions> {
		private IPAddress _replicationIp = IPAddress.Loopback;
		private IPAddress _nodeIp = IPAddress.Loopback;

		[Description("The IP Address used by internal replication between nodes in the cluster.")]
		public string ReplicationIp {
			get =>  _replicationIp.ToString();
			set => _replicationIp = IPAddress.ParseConfigurationValue(value);
		}

		internal IPAddress GetReplicationIp() => _replicationIp;

		[Description("The IP Address for the node.")]
		public string NodeIp {
			get => _nodeIp.ToString();
			set => _nodeIp = IPAddress.ParseConfigurationValue(value);
		}

		public IPAddress GetNodeIp() => _nodeIp;

		[Description("The Port to run the HTTP server on.")]
		public int NodePort { get; set; } = 2113;

		[Description("The TCP port used by internal replication between nodes in the cluster.")]
		public int ReplicationPort { get; set; } = 1112;

		[Description("Advertise the Node's host name to other nodes and external clients as.")]
		public string? NodeHostAdvertiseAs { get; set; } = null;

		[Description("Advertise the Replication host name to other nodes in the cluster as.")]
		public string? ReplicationHostAdvertiseAs { get; set; } = null;

		[Description("Advertise Host in Gossip to Client As.")]
		public string? AdvertiseHostToClientAs { get; set; } = null;

		[Description("Advertise Node Port in Gossip to Client As.")]
		public int AdvertiseNodePortToClientAs { get; set; } = 0;

		[Description("Advertise Http Port As.")]
		public int NodePortAdvertiseAs { get; set; } = 0;

		[Description("Advertise Replication Tcp Port As.")]
		public int ReplicationTcpPortAdvertiseAs { get; set; } = 0;

		[Description("Heartbeat timeout for Replication TCP sockets."),
		 Unit("ms")]
		public int ReplicationHeartbeatTimeout { get; set; } = 700;

		[Description("Heartbeat interval for Replication TCP sockets."),
		 Unit("ms")]
		public int ReplicationHeartbeatInterval { get; set; } = 700;

		[Description("Whether to allow local connections via a UNIX domain socket.")]
		public bool EnableUnixSocket { get; set; } = false;

		[Description("The maximum number of pending send bytes allowed before a connection is closed.")]
		public int ConnectionPendingSendBytesThreshold { get; set; } = 10 * 1_024 * 1_024;

		[Description("The maximum number of pending connection operations allowed before a connection is closed.")]
		public int ConnectionQueueSizeThreshold { get; set; } = 50_000;

		[Description("Disables the admin HTTP API and the embedded UI.")]
		public bool DisableAdminUi { get; set; } = false;

		[Description("Disables statistics and metrics requests on the HTTP endpoint.")]
		public bool DisableStatsOnHttp { get; set; } = false;

		[Description("Disables gossip requests on the HTTP endpoint.")]
		public bool DisableGossipOnHttp { get; set; } = false;

		[Description("Enables trusted authentication by an intermediary in the HTTP.")]
		public bool EnableTrustedAuth { get; set; } = false;

		[Description("Enable AtomPub over HTTP Interface."),
		 Deprecated("AtomPub over HTTP Interface has been deprecated as of version 20.6.0. It is recommended to use gRPC instead")]
		public bool EnableAtomPubOverHttp { get; set; } = false;

		static InterfaceOptions IConfigurationBinder<InterfaceOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<InterfaceOptions>()!;
	}

	[Description("Projection Options")]
	public record ProjectionOptions : IConfigurationBinder<ProjectionOptions> {
		public const int DefaultProjectionExecutionTimeout = 250;
		[Description("Enables the running of projections. System runs built-in projections, " +
					 "All runs user projections.")]
		public ProjectionType RunProjections { get; set; }

		[Description("Start the built in system projections.")]
		public bool StartStandardProjections { get; set; } = false;

		[Description("The number of threads to use for projections.")]
		public int ProjectionThreads { get; set; } = 3;

		[Description("The number of minutes a query can be idle before it expires."),
		 Unit("m")]
		public int ProjectionsQueryExpiry { get; set; } = 5;

		[Description("Fault the projection if the Event number that was expected in the stream differs " +
					 "from what is received. This may happen if events have been deleted or expired.")]
		public bool FaultOutOfOrderProjections { get; set; } = false;

		[Description("The time in milliseconds allowed for the compilation phase of user projections"),
		 Unit("ms")]
		public int ProjectionCompilationTimeout { get; set; } = 500;

		[Description("The maximum execution time in milliseconds for executing a handler in a user projection. It can be overridden for a specific projection by setting ProjectionExecutionTimeout config for that projection"),
		 Unit("ms")]
		public int ProjectionExecutionTimeout { get; set; } = DefaultProjectionExecutionTimeout;

		[Description("The maximum size, in bytes, of a projection's state and result. A projection will fault if its state size exceeds this value. May not exceed 16mb.")]
		public int MaxProjectionStateSize { get; set; } = Opts.MaxProjectionStateSizeDefault;

		[Description("Maximum number of partition-state entries cached in memory per V2 projection cache " +
		             "(one per partition slot plus a shared engine-wide cache).")]
		public int MaxPartitionStateCacheSize { get; set; } = Opts.MaxPartitionStateCacheSizeDefault;

		static ProjectionOptions IConfigurationBinder<ProjectionOptions>.Bind(IConfiguration configuration)
			=> configuration.Get<ProjectionOptions>()!;
	}

	public record UnknownOptions(IReadOnlyList<(string, string)> Options) {
		/// <summary>
		/// Identifies unknown options in the configuration and provides suggestions for known options.
		/// </summary>
		public static UnknownOptions FromConfiguration(IConfiguration configuration) {
			var knownKeys = Metadata
				.SelectMany(x => x.Options)
				.Select(x => x.Key)
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			var unknownKeys = FindUnknownKeys(configuration, knownKeys);

			var result = unknownKeys
				.Select(unknownKey => CreateUnknownOptionResult(knownKeys, unknownKey))
				.ToList();

			return new(result);

			static IEnumerable<string> FindUnknownKeys(IConfiguration configuration,
				IReadOnlySet<string> knownKeys) {
				var unknownKeys = configuration
					.AsEnumerable()
					.Select(kvp => kvp.Key)
					.Where(key => key != KurrentConfigurationKeys.Prefix
								  && !knownKeys.Contains(KurrentConfigurationKeys.Normalize(key)))
					.ToList();

				var unknownSections = FindUnknownSections(unknownKeys);

				// only report top level unknown keys. plugins, metrics, etc will use nested keys.
				// in the future we may report unknown keys in nested sections but it is out of scope for now.
				return unknownKeys
					.Where(key => !unknownSections.Any(key.StartsWith));
			}

			static HashSet<string> FindUnknownSections(IEnumerable<string> keys) {
				// if it has more than 2 sections, we found a value with an unknown section
				var hashSet = new HashSet<string>();

				foreach (var key in keys.Where(key => key.Split(":").Length > 2))
					hashSet.Add(key[..key.LastIndexOf(':')]);

				return hashSet;
			}

			static (string UnknownKey, string SuggestedKey) CreateUnknownOptionResult(IEnumerable<string> knownKeys,
				string unknownKey, int distanceThreshold = 5) {
				var suggestion = knownKeys
					.Select(key => (AllowedKey: key, Distance: Levenshtein.GetDistance(unknownKey, key)))
					.MinBy(x => x.Distance);

				return (
					UnknownKey: KurrentConfigurationKeys.StripConfigurationPrefix(unknownKey),
					SuggestedKey: suggestion.Distance > distanceThreshold
						? ""
						: KurrentConfigurationKeys.StripConfigurationPrefix(suggestion.AllowedKey)
				);
			}
		}
	}
}

file static class IPAddressParser {
	extension(IPAddress) {
		public static IPAddress ParseConfigurationValue(string value,
			[ConstantExpected] [CallerMemberName] string? configProperty = null) {
			return IPAddress.TryParse(value, out var result)
				? result
				: throw new ArgumentOutOfRangeException(nameof(value),
					$"Failed to convert configuration value '{value}' at '{KurrentConfigurationKeys.Prefix}:{configProperty}' to type 'System.Net.IPAddress'. An invalid IP address was specified.");
		}
	}
}

file static class EndPointListParser {
	extension(IReadOnlyList<EndPoint>) {
		public static IReadOnlyList<EndPoint> ParseConfigurationValue(string value,
			[ConstantExpected] [CallerMemberName] string? configProperty = null) {
			IReadOnlyList<EndPoint> result;
			try {
				result = GossipSeedConverter.Parse(value);
			} catch (Exception e) {
				throw new ArgumentException(
					$"Failed to convert configuration value '{value}' at '{KurrentConfigurationKeys.Prefix}:{configProperty}' to type 'System.Net.EndPoint[]'.",
					e);
			}

			return result;
		}
	}
}
