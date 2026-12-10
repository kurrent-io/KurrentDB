// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Net;
using DotNext;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.Membership;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;
using DotNext.Threading;
using Serilog;
using Serilog.Extensions.Logging;
using static System.Globalization.CultureInfo;

namespace KurrentDB.KontrolPlane.Raft;

using DataPlane;
using StateMachine;

/// <summary>
/// Represents Raft-based implementation of <see cref="IKontroller"/> interface.
/// </summary>
public partial class RaftKontroller : IAsyncDisposable {
	private const string ApiPortMetadataKey = "api.port";
	private readonly ILogger _logger;

	private readonly WriteAheadLog _wal;
	private readonly ClusterStateMachine _state;
	private readonly RaftCluster _raft;
	private readonly IReadOnlySet<EndPoint> _seed;
	private readonly IClusterConfigurationStorage<EndPoint> _raftMembershipStorage;
	private readonly int _mainDatabaseClusterSize;
	private readonly CancellationTokenMultiplexer _multiplexer;
	private readonly TimeSpan _minLeaseTimeToLive;
	private Task _leadershipTask;
	private volatile TaskCompletionSource _readyToRenew;

	public RaftKontroller(in Options options) {
		_logger = Log
			.ForContext<RaftKontroller>()
			.ForContext("KPlaneNode", options.ListenAddress.ToString());
		_readyToRenew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_multiplexer = new() { MaximumRetained = 17 };

		var stateLocation = new DirectoryInfo(Path.Combine(options.PersistentStateRoot, "replicated_state"));
		var configStorageLocation = Path.Combine(options.PersistentStateRoot, "members.list");
		_state = new(stateLocation, options.ConnectionPoolCapacity) {
			SnapshotDepth = options.SnapshotDepth
		};

		// Must be recovered before initialization of the WAL, which can apply log entries at construction time
		_state.Recover();
		_wal = new(options.WalOptions, _state);

		_seed = options.Nodes;
		_raftMembershipStorage = new PersistentConfigurationStorage(configStorageLocation);
		var config = new RaftCluster.TcpConfiguration(options.ListenAddress) {
			PublicEndPoint = options.PublicAddress,
			ConnectTimeout = TimeSpan.Min(TimeSpan.FromMilliseconds(options.LowerElectionTimeout),
				options.HeartbeatTimeout) / 2,
			SslOptions = options.Tls,
			LoggerFactory = new SerilogLoggerFactory(_logger),
		};

		_raft = new(config) {
			AuditTrail = _wal,
			ConfigurationStorage = _raftMembershipStorage,
			ColdStart = _seed.Count is 0,
			ElectionTimeoutBoundaries = new() {
				LowerValue = options.LowerElectionTimeout,
				UpperValue = options.UpperElectionTimeout,
			},
			// The constructor initializes the request timeout from the default election timeout of the configuration,
			// so it must be set explicitly to keep it equal to the lower election timeout
			RequestTimeout = TimeSpan.FromMilliseconds(options.LowerElectionTimeout),
			HeartbeatThreshold = 0.5D,
			AggressiveLeaderStickiness = true,
			SuppressGcDuringReplication = false,
			Metadata = new Dictionary<string, string> {
				[ApiPortMetadataKey] = options.ApiPort.ToString(InvariantCulture)
			},
		};

		// The renewal is confirmed by IRaftCluster.ConfirmLeadershipAsync, which waits for the next heartbeat round
		// instead of forcing the replication. Its worst-case latency is the heartbeat period plus the duration of the round
		// (approximated by ConnectTimeout). If the lease TTL is smaller, the caller cannot renew its lease.
		// We can force the replication on every renewal, but it creates a bunch of I/O overhead
		// and network traffic in case when multiple concurrent renewals are coming.
		_minLeaseTimeToLive = TimeSpan.FromMilliseconds(_raft.ElectionTimeoutBoundaries.LowerValue * _raft.HeartbeatThreshold)
		                      + config.ConnectTimeout;
		_leases = new(_state, _raft);

		// When Raft node is added or removed, we want to notify database nodes about new set of Kontrol Plane nodes
		Action<RaftCluster<RaftClusterMember>, RaftClusterMemberEventArgs<RaftClusterMember>> notifier = _state.NotifyAllTrackers;
		_raft.MemberAdded += notifier;
		_raft.MemberRemoved += notifier;

		_leadershipTask = Task.CompletedTask;
		_heartbeatTimeout = options.HeartbeatTimeout;
		_appointmentState = new();
		_lifecycleTokenSource = new();
		_lifecycleToken = _lifecycleTokenSource.Token;
		_mainDatabaseClusterSize = options.MainDatabaseClusterSize;
	}

	public required Func<IDataPlane> DataPlaneClientFactory {
		get;
		init => field = value ?? throw new ArgumentNullException(nameof(value));
	}

	public async Task StartAsync(CancellationToken token) {
		// Make sure that everything in the WAL is applied. Some log entries could contain
		// cluster configuration, we don't want to compete with subsequent call to PopulateRaftClusterNodesAsync
		await _raft.AuditTrail.WaitForApplyAsync(_raft.AuditTrail.LastCommittedEntryIndex, token);

		await PopulateRaftClusterNodesAsync(_raftMembershipStorage, _seed, token);
		await _raft.StartAsync(token);
		_leadershipTask = HandleLeadershipAsync();
	}

	private static async Task PopulateRaftClusterNodesAsync(
		IClusterConfigurationStorage<EndPoint> storage,
		IReadOnlySet<EndPoint> nodes,
		CancellationToken token) {
		var configuration = await storage.LoadConfigurationAsync(token);

		// If persistent storage contains a list of Raft nodes, do not load Seed
		if (configuration.Members.Count is 0) {
			configuration = nodes
				.Aggregate(configuration, static (current, raftNodeAddress) => current.Add(raftNodeAddress));

			await storage.SaveConfigurationAsync(configuration, configurationVersion: 0L, token);
		}
	}

	public async Task StopAsync(CancellationToken token) {
		await _raft.StopAsync(token);
		await _wal.FlushAsync(token);
		await CancelAsync();
		await _leadershipTask.ConfigureAwait(false);
	}

	public async ValueTask DisposeAsync() {
		await CancelAsync();
		_leases.Dispose();
		await _raft.DisposeAsync();
		await _wal.DisposeAsync();
		await _state.DisposeAsync();
	}

	private ValueTask CancelAsync() {
		return Interlocked.Exchange(ref _lifecycleTokenSource, null) is { } cts
			? CancelAndDisposeAsync(cts)
			: ValueTask.CompletedTask;

		static async ValueTask CancelAndDisposeAsync(CancellationTokenSource cts) {
			using (cts) {
				await cts.CancelAsync();
			}
		}
	}
}

file static class ClusterStateMachineExtensions {
	public static void NotifyAllTrackers(this ClusterStateMachine state,
		RaftCluster<RaftClusterMember> cluster,
		RaftClusterMemberEventArgs<RaftClusterMember> args)
		=> state.NotifyAllTrackers();
}
