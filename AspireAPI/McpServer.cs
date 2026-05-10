// The local stubs that previously lived here (IMcpServer, McpServer, StdioServerTransport,
// McpServerOptions, ServerInfo, ServerCapabilities, ToolsCapabilities, handler delegates)
// shadowed the real types from the ModelContextProtocol NuGet package and prevented the
// stdio JSON-RPC dispatch from ever running. They have been removed; AspireMcpServer.cs
// now wires the real library types directly.
