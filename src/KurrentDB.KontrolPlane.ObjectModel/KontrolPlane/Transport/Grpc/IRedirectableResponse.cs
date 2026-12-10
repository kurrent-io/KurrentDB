// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using Google.Protobuf;

namespace KurrentDB.KontrolPlane.Transport.Grpc;

/// <summary>
/// Represents the response of the Kontroller node that can redirect the client to the Kontrol Plane leader.
/// </summary>
/// <remarks>
/// The requests to the Kontrol Plane must be processed by its leader. If the node that has received the request
/// is not the leader, it rejects the request and returns the address of the leader instead (the node waits until
/// the leader is known), so the client can repeat the request on that node.
/// </remarks>
public interface IRedirectableResponse {
	/// <summary>
	/// Gets the serialized address of the Kontrol Plane leader.
	/// </summary>
	/// <remarks>
	/// The empty value means that the response is produced by the leader, so the rest of the response is valid.
	/// Otherwise, the rest of the response must be ignored, and the address can be deserialized
	/// with <see cref="ProtobufHelpers.ToEndPoint(ByteString)"/>.
	/// </remarks>
	ByteString KontrollerLeader { get; }
}

partial class RenewLeaderAppointmentResponse : IRedirectableResponse;

partial class AnnouncementResponse : IRedirectableResponse;

partial class ResignResponse : IRedirectableResponse;

partial class AddLeaseResponse : IRedirectableResponse;

partial class RemoveLeaseResponse : IRedirectableResponse;

partial class RenewLeaseResponse : IRedirectableResponse;

partial class UpdateLeaseMetadataResponse : IRedirectableResponse;

partial class ReleaseLeaseResponse : IRedirectableResponse;
