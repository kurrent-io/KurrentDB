// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System;
using System.Net;
using Grpc.Core;
using KurrentDB.Core.Services.Transport.Http.NodeHttpClientFactory;
using KurrentDB.Core.Settings;
using KurrentDB.KontrolPlane.Transport.Grpc;

namespace KurrentDB.Core.Cluster;

class KontrolPlaneClient(INodeHttpClientFactory httpClientFactory, string uriScheme) : GrpcKontrolPlaneClient {
	protected override IDisposable CreateChannel(EndPoint address, out CallInvoker invoker) {
		// The responses carry the lease metadata accepted by the Kontrol Plane, plus a few fields (e.g., the acquisition response
		// adds the lease info). So the response can exceed the receive limit by a few bytes even if the request fits it.
		// The size of the response is bounded by the receive limit of the Kontrol Plane, so the client doesn't limit it.
		// Otherwise, the acquisition is applied, but its response is rejected, so the owner doesn't know that it holds the lease
		var channel = httpClientFactory.CreateChannel(uriScheme, address, static options => options.MaxReceiveMessageSize = null);
		invoker = channel.CreateCallInvoker().WithUnaryTimeout(ESConsts.KPlaneUnaryCallTimeoutMs);
		return channel;
	}
}
