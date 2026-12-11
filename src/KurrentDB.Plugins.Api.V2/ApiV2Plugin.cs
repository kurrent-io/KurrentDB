// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Diagnostics.CodeAnalysis;
using DotNext;
using EventStore.Plugins;
using Google.Protobuf.Reflection;
using Google.Rpc;
using Grpc.AspNetCore.Server;
using Kurrent.Rpc;
using KurrentDB.Api.Errors;
using KurrentDB.Api.Infrastructure.DependencyInjection;
using KurrentDB.Api.Infrastructure.Grpc;
using KurrentDB.Api.Infrastructure.Grpc.Validation;
using KurrentDB.Api.Modules.Indexes;
using KurrentDB.Api.Modules.Leases;
using KurrentDB.Api.Streams.Validators;
using KurrentDB.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StreamsService = KurrentDB.Api.Streams.StreamsService;

namespace KurrentDB.Plugins.Api.V2;

[UsedImplicitly]
public class ApiV2Plugin() : SubsystemsPlugin(Name) {
	private new const string Name = "APIV2";
	private const string FeatureName = $"{IPlugableComponent.FeatureNamePrefix}.{Name}";

	[FeatureSwitchDefinition(FeatureName)]
	public static bool IsAllowed { get; } = AppContext.IsFeatureSupported(FeatureName);

	public override void ConfigureServices(IServiceCollection services, IConfiguration configuration) {
        // Global gRPC interceptor (applies to every service, v1 and v2): on shutdown it translates the
        // cancellation of open streaming calls into a retryable UNAVAILABLE carrying the ServerShuttingDown
        // reason, so clients reconnect / re-establish subscriptions. Pairs with GrpcStreamingShutdownMiddleware,
        // which performs the cancellation.
        services.AddSingleton<ServerShuttingDownInterceptor>();

        services
            .AddGrpc(options => options.Interceptors.Add<ServerShuttingDownInterceptor>())
            .AddJsonTranscoding(options => {
                options.TypeRegistry = TypeRegistry.FromFiles(
                    Protocol.V2.Indexes.Errors.ErrorsReflection.Descriptor,
                    Protocol.V2.Leases.Errors.ErrorsReflection.Descriptor,
                    ErrorsReflection.Descriptor,
                    RpcReflection.Descriptor,
                    BadRequest.Descriptor.File,
                    ErrorInfo.Descriptor.File,
                    DebugInfo.Descriptor.File,
                    PreconditionFailure.Descriptor.File,
                    QuotaFailure.Descriptor.File,
                    ResourceInfo.Descriptor.File,
                    RetryInfo.Descriptor.File);
            })
            .WithRequestValidation(x => x.ExceptionFactory = ApiErrors.InvalidRequest)
            .WithGrpcService<IndexesService>()
            // Always registered: the service reports that the leases are not supported if the node is not a Data Plane node
            .WithGrpcService<LeasesService>()
            .WithGrpcService<StreamsService>(
                validation => validation
                    .WithValidator<AppendRequestValidator>()
                    .WithValidator<AppendRecordsRequestValidator>());

        // Configure the StreamsService to allow large messages based on the server settings
        services.Configure<GrpcServiceOptions<StreamsService>>((sp, options) => {
            var serverOptions = sp.GetRequiredService<ClusterVNodeOptions>();

            // MaxReceiveMessageSize must always be larger than the max append size
            // so that the server can return proper error messages when the client
            // exceeds the limit.
            // For example, if the max append size is 8MB, and we use a 50% buffer,
            // the max receive message size will be set to 12MB.
            options.MaxReceiveMessageSize = (int)(serverOptions.Application.MaxAppendSize * 1.50);
        });
    }

	public override void ConfigureApplication(IApplicationBuilder app, IConfiguration configuration) {
        app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = false });

        app.UseEndpoints(endpoints => {
            endpoints.MapGrpcService<IndexesService>()
                .EnableGrpcWeb();
            endpoints.MapGrpcService<StreamsService>()
                .EnableGrpcWeb();
            endpoints.MapGrpcService<LeasesService>()
                .EnableGrpcWeb();
        });
	}
}
