// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using KurrentDB.Core.Authentication;
using KurrentDB.Core.Authentication.InternalAuthentication;
using KurrentDB.Core.Authorization;
using KurrentDB.Core.Authorization.AuthorizationPolicies;
using KurrentDB.Core.Bus;
using KurrentDB.Core.Certificates;
using KurrentDB.Core.Messaging;
using KurrentDB.Core.Tests.Services.Transport.Tcp;
using Microsoft.AspNetCore.Builder;

namespace KurrentDB.Core.Tests.ClientOperations;

public abstract class specification_with_bare_vnode<TLogFormat, TStreamId> : IPublisher, ISubscriber, IDisposable {
	private ClusterVNode _node;
	private readonly List<IDisposable> _disposables = new List<IDisposable>();
	public async ValueTask CreateTestNode() {
		var logFormatFactory = LogFormatHelper<TLogFormat, TStreamId>.LogFormatFactory;
		var options = new ClusterVNodeOptions()
			.ReduceMemoryUsageForTests()
			.RunInMemory()
			.Secure(new X509Certificate2Collection(ssl_connections.GetRootCertificate()),
				ssl_connections.GetServerCertificate());
		_node = new ClusterVNode<TStreamId>(options, logFormatFactory,
			out var stopRequested,
			new AuthenticationProviderFactory(
				c => new InternalAuthenticationProviderFactory(c, options.DefaultUser)),
			new AuthorizationProviderFactory(c => new InternalAuthorizationProviderFactory(
				new StaticAuthorizationPolicyRegistry([new LegacyPolicySelectorFactory(
					options.Application.AllowAnonymousEndpointAccess,
					options.Application.AllowAnonymousStreamAccess,
					options.Application.OverrideAnonymousEndpointAccessForGossip).Create(c.MainQueue)]))),
			certificateProvider: new OptionsCertificateProvider());
		stopRequested.Register(() => _ = _node.StopAsync());

		var builder = WebApplication.CreateBuilder();
		_node.Startup.ConfigureServices(builder.Services);
		var app = builder.Build();
		_node.Startup.Configure(app);

		await _node.StartAsync(true, CancellationToken.None);
	}
	public void Publish(Message message) {
		_node.MainQueue.Handle(message);
	}

	public void Subscribe<T>(IAsyncHandle<T> handler) where T : Message {
		_node.MainBus.Subscribe(handler);
	}

	public void Unsubscribe<T>(IAsyncHandle<T> handler) where T : Message {
		_node.MainBus.Unsubscribe(handler);
	}
	public Task<T> WaitForNext<T>() where T : Message {
		var handler = new TaskHandler<T>(_node.MainBus);
		_disposables.Add(handler);
		return handler.Message;
	}
	private sealed class TaskHandler<T> : IHandle<T>, IDisposable where T : Message {
		private readonly ISubscriber _source;
		private readonly TaskCompletionSource<T> _tcs = new TaskCompletionSource<T>();
		public Task<T> Message => _tcs.Task;
		public void Handle(T message) {
			_tcs.SetResult(message);
			Dispose();
		}
		public TaskHandler(ISubscriber source) {
			_source = source;
			_source.Subscribe(this);
		}
		private bool _disposed;
		public void Dispose() {
			if (_disposed) { return; }
			_disposed = true;
			try {
				_source.Unsubscribe(this);
			} catch (Exception) { /* ignore*/}
		}
	}
	#region IDisposable Support
	private bool _disposed;
	protected virtual void Dispose(bool disposing) {
		if (!_disposed) {
			if (disposing) {
				_disposables?.ForEach(d => d?.Dispose());
				_disposables?.Clear();
				_node?.StopAsync().Wait();
			}
			_disposed = true;
		}
	}

	public void Dispose() {
		Dispose(true);
	}
	#endregion
}
