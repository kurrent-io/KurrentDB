// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Collections.Concurrent;
using System.Net;
using DotNext;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

partial class GrpcKontrolPlaneClient {
	private readonly ConcurrentDictionary<EndPoint, ClientCacheEntry> _clients = new();

	// The client maintains connections to the multiple KPlane nodes. We don't know a fixed list of these nodes.
	// So, for bootstrapping we have a seed. Then, with every announcement KPlane send us an updated list
	// of nodes. With gRPC, we can't accumulate channels for every new node, we need to dispose the channels
	// that are not in use. In this case, we dispose the channel if the remote service doesn't respond, then
	// we can try the next address from the list (which is seed or recently obtained list from the KPlane).
	private volatile IReadOnlyList<EndPoint> _kontrollerNodes = [];
	private volatile EndPoint? _current;

	private EndPoint CurrentAddress => _current ?? _kontrollerNodes[0];

	private EndPoint MarkAsUnavailable(EndPoint currentAddress, EndPoint? newAddress) {
		var result = newAddress is null
			? EraseAddress(currentAddress)
			: ReplaceAddress(currentAddress, newAddress);

		// the address is switched, dispose the associated channel
		if (!currentAddress.Equals(result) && _clients.TryRemove(currentAddress, out var entry)) {
			entry.Release();
		}

		return result;
	}

	// Tries to transition _current from oldAddress to newAddress
	// Give up if another thread changes _current to an endpoint which does not `.Equals` oldAddress.
	// Returns the new value of _current for the caller to use.
	private EndPoint ReplaceAddress(EndPoint oldAddress, EndPoint newAddress) {
		var result = _current;
		for (EndPoint? tmp; result is null || oldAddress.Equals(result); result = tmp) {
			tmp = Interlocked.CompareExchange(ref _current, newAddress, result);
			if (ReferenceEquals(tmp, result)) {
				// successful CAS
				result = newAddress;
				break;
			}
		}

		return result;
	}

	private EndPoint NextAddress(EndPoint address) {
		var kontrollerNodes = _kontrollerNodes;
		var index = IndexOf(kontrollerNodes, address);

		// take the next address of the list
		index = index >= 0
			? (index + 1) % kontrollerNodes.Count
			: 0;

		return kontrollerNodes[index];

		static int IndexOf(IReadOnlyList<EndPoint> seed, EndPoint address) {
			for (var i = 0; i < seed.Count; i++) {
				if (seed[i].Equals(address))
					return i;
			}

			return -1;
		}
	}

	private EndPoint EraseAddress(EndPoint currentAddress)
		=> ReplaceAddress(currentAddress, NextAddress(currentAddress));

	private ClientCacheEntry GetOrCreateClient(EndPoint address) {
		ClientCacheEntry? entry;
		do {
			// The released entries remain in the cache after disposal, so they can never be acquired again
			ObjectDisposedException.ThrowIf(IsDisposingOrDisposed, this);

			if (!_clients.TryGetValue(address, out entry)) {
				var newEntry = CreateClient(address);
				entry = _clients.GetOrAdd(address, newEntry);
				if (!ReferenceEquals(entry, newEntry)) {
					newEntry.Dispose();
				}
			}
		} while (!entry.TryAcquire());

		return entry;
	}

	private ClientCacheEntry CreateClient(EndPoint address) {
		var channel = CreateChannel(address, out var invoker);
		return new(new(invoker), channel);
	}

	private void DestroyChannels() {
		foreach (var entry in _clients.Values) {
			entry.Release();
		}
	}

	protected override void Dispose(bool disposing) {
		if (disposing) {
			DestroyChannels();
		}

		base.Dispose(disposing);
	}

	private sealed class ClientCacheEntry(Kontroller.KontrollerClient client, IDisposable channel) : Disposable {
		private uint _referenceCounter = 1U;

		public bool TryAcquire() {
			for (uint current = _referenceCounter, tmp;; current = tmp) {
				if (current is 0U)
					return false;

				tmp = Interlocked.CompareExchange(ref _referenceCounter, current + 1U, current);
				if (current == tmp)
					break;
			}

			return true;
		}

		public void Release() {
			var current = _referenceCounter;
			for (uint tmp;; current = tmp) {
				if (current is 0U)
					return;

				var newValue = current - 1U;
				tmp = Interlocked.CompareExchange(ref _referenceCounter, newValue, current);
				if (tmp == current)
					break;
			}

			if (current is 1U)
				Dispose();
		}

		internal Kontroller.KontrollerClient Client => client;

		protected override void Dispose(bool disposing) {
			if (disposing) {
				channel.Dispose();
			}

			base.Dispose(disposing);
		}
	}
}
