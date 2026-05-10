using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;
using System.Linq;
using AspireAPI.AdminWeb;
using AspireAPI.Handlers;
using AspireAPI.ToolDefinitions;

// Aliases keep the rest of the file unambiguous: the handler bodies still build
// our local `Tool`/`CallToolResponse`/`ListToolsResult` types from McpTypes.cs;
// the dispatcher adapts those to the protocol types right at the boundary.
using McpProto = ModelContextProtocol.Protocol.Types;
using McpSrv = ModelContextProtocol.Server;
using McpTransport = ModelContextProtocol.Protocol.Transport;

namespace AspireAPI;

public partial class AspireMcpServer
{
    private readonly McpSrv.IMcpServer _server;
    private readonly TokenService _tokenService;
    private readonly ILogger<AspireMcpServer> _logger;
    private readonly AspireToolRouter _toolRouter;
    private readonly IServiceProvider _serviceProvider;
    private readonly ToolAllowlistStore _allowlist;
    private readonly CallTailBuffer _tail;

    // Used by partial-class methods in AspireServerTools.cs (dead-code paths kept
    // for back-compat with any external caller). These could be removed if those
    // methods are deleted.
    private readonly ListPaymentsHandler _listPaymentsHandler;
    private readonly ListPropertiesHandler _listPropertiesHandler;
    private readonly ListContactsHandler _listContactsHandler;
    private readonly ListJobsHandler _listJobsHandler;

    private Task? _runTask;
    private CancellationTokenSource? _runCts;

    public AspireMcpServer(
        TokenService tokenService,
        ILogger<AspireMcpServer> logger,
        IServiceProvider serviceProvider,
        AspireToolRouter toolRouter,
        ToolAllowlistStore allowlist,
        CallTailBuffer tail,
        ILoggerFactory loggerFactory,
        // The four hand-written list handlers are referenced in DI registration in Program.cs
        // and resolved by the router. We don't need them as fields, but keeping the parameters
        // ensures DI fails loudly here if a registration is dropped, instead of at first call.
        ListPaymentsHandler listPaymentsHandler,
        ListPropertiesHandler listPropertiesHandler,
        ListContactsHandler listContactsHandler,
        ListJobsHandler listJobsHandler)
    {
        _tokenService = tokenService;
        _logger = logger;
        _serviceProvider = serviceProvider;
        _toolRouter = toolRouter;
        _allowlist = allowlist;
        _tail = tail;
        _listPaymentsHandler = listPaymentsHandler;
        _listPropertiesHandler = listPropertiesHandler;
        _listContactsHandler = listContactsHandler;
        _listJobsHandler = listJobsHandler;

        var options = new McpSrv.McpServerOptions
        {
            ServerInfo = new McpProto.Implementation
            {
                Name = "aspire-mcp-server",
                Version = "1.0.0",
            },
            Capabilities = new McpProto.ServerCapabilities
            {
                Tools = new McpProto.ToolsCapability
                {
                    ListToolsHandler = ListToolsHandlerAsync,
                    CallToolHandler = CallToolHandlerAsync,
                },
            },
        };

        var transport = new McpTransport.StdioServerTransport(options, loggerFactory);
        _server = McpSrv.McpServerFactory.Create(transport, options, loggerFactory, serviceProvider);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // RunAsync is the actual JSON-RPC dispatch loop and blocks until cancellation.
        // Kick it off without awaiting so the IHostedService.StartAsync contract
        // (return promptly) is respected; we await the task in StopAsync.
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runTask = _server.RunAsync(_runCts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _runCts?.Cancel();
        if (_runTask != null)
        {
            try { await _runTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private async ValueTask<McpProto.ListToolsResult> ListToolsHandlerAsync(
        McpSrv.RequestContext<McpProto.ListToolsRequestParams> ctx,
        CancellationToken cancellationToken)
    {
        var toolDefinitions = _serviceProvider.GetServices<IToolDefinition>().ToList();
        var tools = new List<McpProto.Tool>();

        if (!toolDefinitions.Any())
        {
            _logger.LogError("No tool definitions found in service provider.");
            return new McpProto.ListToolsResult { Tools = tools };
        }

        // Reload allowlist so out-of-band edits to Local.json are picked up
        // without restart. Cheap (one file stat + small parse).
        _allowlist.Load();

        foreach (var toolDef in toolDefinitions)
        {
            if (!_allowlist.IsAllowed(toolDef.Name)) continue;

            var schema = await toolDef.GetSchemaAsync(cancellationToken);
            using var schemaDoc = JsonDocument.Parse(schema.ToJson());
            tools.Add(new McpProto.Tool
            {
                Name = toolDef.Name,
                Description = toolDef.Description,
                InputSchema = schemaDoc.RootElement.Clone(),
            });
        }

        return new McpProto.ListToolsResult { Tools = tools };
    }

    private async ValueTask<McpProto.CallToolResponse> CallToolHandlerAsync(
        McpSrv.RequestContext<McpProto.CallToolRequestParams> ctx,
        CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var toolName = ctx.Params?.Name ?? "<unknown>";
        try
        {
            if (string.IsNullOrEmpty(ctx.Params?.Name))
            {
                _logger.LogError("Invalid tool request: missing tool name.");
                return ToProto(new CallToolResponse().WithError("Invalid tool request"));
            }

            _allowlist.Load();
            if (!_allowlist.IsAllowed(toolName))
            {
                _tail.Record(new CallEntry(DateTime.UtcNow, toolName, false, 0, 403, false,
                    "tool disabled by allowlist", "mcp"));
                return ToProto(new CallToolResponse().WithError($"Tool '{toolName}' is disabled."));
            }

            var handler = _toolRouter.GetToolHandler(toolName, _serviceProvider);
            if (handler == null)
            {
                _logger.LogError($"Unknown tool requested: {toolName}");
                _tail.Record(new CallEntry(DateTime.UtcNow, toolName, false, 0, 404, false,
                    "unknown tool", "mcp"));
                return ToProto(new CallToolResponse().WithError($"Unknown tool: {toolName}"));
            }

            // Build the argument dictionary expected by handler.HandleAsync. The
            // protocol surfaces arguments as a JsonElement (object); fall back to
            // an empty dict when unset so parameterless tools still work.
            IDictionary<string, object> argsDictionary;
            var arguments = ctx.Params?.Arguments;
            var deserializeOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            if (arguments is null)
            {
                argsDictionary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }
            else if (arguments is IDictionary<string, JsonElement> protoDict)
            {
                argsDictionary = protoDict.ToDictionary(
                    kv => kv.Key,
                    kv => (object)kv.Value,
                    StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                var argsJson = JsonSerializer.Serialize(arguments);
                argsDictionary = JsonSerializer.Deserialize<IDictionary<string, object>>(
                    argsJson, deserializeOptions)
                    ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }

            string accessToken = await _tokenService.EnsureValidAsync(cancellationToken);

            var result = await handler.HandleAsync(argsDictionary, accessToken, cancellationToken);
            sw.Stop();
            _tail.Record(new CallEntry(DateTime.UtcNow, toolName, result.Error is null,
                sw.ElapsedMilliseconds, result.Error is null ? 200 : 500, false,
                result.Error?.Message, "mcp"));
            return ToProto(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, $"Error handling tool: {toolName}");
            _tail.Record(new CallEntry(DateTime.UtcNow, toolName, false,
                sw.ElapsedMilliseconds, 500, false, ex.Message, "mcp"));
            return ToProto(new CallToolResponse().WithError($"Error calling tool: {ex.Message}"));
        }
    }

    private static McpProto.CallToolResponse ToProto(CallToolResponse local)
    {
        var content = new List<McpProto.Content>();
        if (local.Error != null)
        {
            content.Add(new McpProto.Content { Type = "text", Text = local.Error.Message ?? "" });
            return new McpProto.CallToolResponse { Content = content, IsError = true };
        }
        if (local.Content != null)
        {
            var text = local.Content as string
                ?? JsonSerializer.Serialize(local.Content);
            content.Add(new McpProto.Content { Type = "text", Text = text });
        }
        return new McpProto.CallToolResponse { Content = content, IsError = false };
    }
}
