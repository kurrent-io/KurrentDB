// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNext.Buffers;
using DotNext.Net;
using DotNext.Runtime.InteropServices;
using Google.Protobuf;

namespace KurrentDB;

public static class ProtobufHelpers {
	public static ByteString ToByteString(this EndPoint ep) {
		var writer = new BufferWriterSlim<byte>(stackalloc byte[256]);
		try {
			writer.WriteEndPoint(ep);
			return ByteString.CopyFrom(writer.WrittenSpan);
		} finally {
			writer.Dispose();
		}
	}

	public static ByteString ToByteString(this in Guid value) {
		Span<byte> buffer = stackalloc byte[Unsafe.SizeOf<Guid>()];
		var status = value.TryWriteBytes(buffer);
		Debug.Assert(status);

		return ByteString.CopyFrom(buffer);
	}

	extension(ByteString bytes)
	{
		public EndPoint ToEndPoint() {
			var reader = new SequenceReader(bytes.Memory);
			return reader.ReadEndPoint();
		}

		public UInt128 ToUInt128()
			=> bytes.Length == Unsafe.SizeOf<UInt128>()
				? MemoryMarshal.AsRef<UInt128>(bytes.Span)
				: UInt128.Zero;

		public Guid ToGuid() => new(bytes.Span);
	}
}
