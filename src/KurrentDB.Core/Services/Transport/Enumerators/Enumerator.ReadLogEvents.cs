// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using KurrentDB.Core.Bus;
using KurrentDB.Core.Data;
using KurrentDB.Core.Messages;
using KurrentDB.Core.Messaging;

namespace KurrentDB.Core.Services.Transport.Enumerators;

partial class Enumerator {
	/// <summary>
	/// This is a synchronous enumerator that reads the log events in a blocking manner.
	/// It is ONLY used in the kdb_get DuckDB inline function.
	/// Don't use it anywhere else.
	/// </summary>
	public sealed class ReadLogEventsSync : IEnumerator<ReadResponse> {
		private readonly IPublisher _bus;
		private readonly ClaimsPrincipal _user;
		private readonly Channel<ReadResponse> _channel;

		// TryWrite fails forever once the channel is completed, so OnMessage must stop retrying after disposal.
		private volatile bool _disposed;

		private ReadResponse _current;

		public bool MoveNext() {
			while (_channel.Reader.Completion is { IsCompleted: false, IsCanceled: false }) {
				if (!_channel.Reader.TryRead(out _current)) {
					Thread.Sleep(1);
					continue;
				}

				return true;
			}

			return false;
		}

		public void Reset() {
			throw new NotSupportedException();
		}

		object IEnumerator.Current {
			get => Current;
		}

		public ReadResponse Current => _current;

		public ReadLogEventsSync(IPublisher bus, long[] logPositions, ClaimsPrincipal user) {
			_bus = bus ?? throw new ArgumentNullException(nameof(bus));
			_user = user;
			_channel = Channel.CreateBounded<ReadResponse>(DefaultCatchUpChannelOptions);

			Read(logPositions);
		}

		private void Read(long[] logPositions) {
			Guid correlationId = Guid.NewGuid();

			_bus.Publish(new ClientMessage.ReadLogEvents(
				correlationId, correlationId, new ContinuationEnvelope(OnMessage, CancellationToken.None),
				logPositions, _user, replyOnExpired: true, expires: ClientMessage.ReadRequestMessage.NeverExpires, cancellationToken: CancellationToken.None));
			return;

			Task OnMessage(Message message, CancellationToken ct) {
				if (_disposed)
					return Task.CompletedTask;

				if (message is ClientMessage.NotHandled notHandled && TryHandleNotHandled(notHandled, out var ex)) {
					_channel.Writer.TryComplete(ex);
					return Task.CompletedTask;
				}

				if (message is not ClientMessage.ReadLogEventsCompleted completed) {
					_channel.Writer.TryComplete(ReadResponseException.UnknownMessage.Create<ClientMessage.ReadLogEventsCompleted>(message));
					return Task.CompletedTask;
				}

				switch (completed.Result) {
					case ReadEventResult.Success:
						foreach (var @event in completed.Records) {
							while (!_channel.Writer.TryWrite(new ReadResponse.EventReceived(@event))) {
								if (_disposed)
									return Task.CompletedTask;

								Thread.Sleep(1);
							}
						}

						_channel.Writer.TryComplete();
						return Task.CompletedTask;
					case ReadEventResult.Expired:
						Read(logPositions);
						return Task.CompletedTask;
					default:
						_channel.Writer.TryComplete(ReadResponseException.UnknownError.Create(completed.Result));
						return Task.CompletedTask;
				}
			}
		}

		public void Dispose() {
			_disposed = true;
			_channel.Writer.TryComplete();
		}
	}
}
