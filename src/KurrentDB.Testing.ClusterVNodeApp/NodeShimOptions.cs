// Copyright (c) Kurrent, Inc and/or licensed to Kurrent, Inc under one or more agreements.
// Kurrent, Inc licenses this file to you under the Kurrent License v1 (see LICENSE.md).

namespace KurrentDB.Testing;

public record NodeShimOptions {
	public bool Insecure { get; set; } = true;
	public string Username { get; set; } = "admin";
	public string Password { get; set; } = "changeit";
	public NodeType NodeType { get; set; } = NodeType.Embedded;

	// Whether the node uses the Kontrol Plane (Raft-based) instead of the legacy elections mechanism.
	// The embedded node is configured accordingly, as a single node that is both a Kontrol Plane and a Data Plane node.
	// For other node types, it declares how the server is configured, so the tests know what to expect.
	public bool ClusterIsUsingKontrolPlane { get; set; }
	public ContainerOptions Container { get; set; } = new();
	public EmbeddedOptions Embedded { get; set; } = new();
	public ExternalOptions External { get; set; } = new();

	public record ContainerOptions {
		public bool CleanUp { get; set; } = true;
		public string Registry { get; set; } = "docker.kurrent.io/kurrent-preview";
		public string Repository { get; set; } = "kurrentdb";
		public string Tag { get; set; } = "nightly";
	}

	public record EmbeddedOptions {
		// Todo: rather not have to list these explicitly, maybe we can pass through everything
		public string TrustedRootCertificatesPath { get; set; } = "";
		public string CertificateFile { get; set; } = "";
		public string CertificatePrivateKeyFile { get; set; } = "";
		public string RunProjections { get; set; } = "All";
		public bool StartStandardProjections { get; set; } = true;
		public int ProjectionThreads { get; set; } = 3;

		// The size of the database chunk in bytes; or null to use the server default.
		// A smaller chunk reduces the memory and disk space the node allocates. It must fit the largest append.
		public int? ChunkSize { get; set; }
	}

	public record ExternalOptions {
		public string Host { get; set; } = "localhost";
		public int Port { get; set; } = 2113;
	}
}
