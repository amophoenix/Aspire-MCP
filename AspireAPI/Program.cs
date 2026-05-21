using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol.Types;
using ModelContextProtocol.Protocol.Transport;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;
using System.Linq;
using AspireAPI.AdminWeb;
using AspireAPI.Compositions;
using AspireAPI.Services;
using AspireAPI.Handlers;
using AspireAPI.ToolDefinitions;
using AspireAPI.Generated;

namespace AspireAPI;

public class Program
{
    private const int DefaultAdminPort = 5050;

    public static async Task Main(string[] args)
    {
        // Two run modes:
        //   default              -> stdio MCP server (what MCP clients launch);
        //                           co-hosts the admin UI on 127.0.0.1:5050 in
        //                           the same process so operators don't need a
        //                           second terminal. If the port is busy, the
        //                           MCP side still starts.
        //   --admin [--port N]   -> admin UI only, no stdio MCP. Use this when
        //                           the MCP server is already running under a
        //                           different MCP client and you just want to
        //                           open the editor.
        // The admin UI binds 127.0.0.1 only and has no auth — it must never be
        // exposed on a network.
        var adminMode = args.Any(a => a == "--admin");
        if (adminMode)
        {
            await RunAdminAsync(args);
        }
        else
        {
            await RunMcpAsync(args);
        }
    }

    private static async Task RunMcpAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        // Load Local.json so credentials saved via the admin UI are picked up.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

        // stdio MCP transport owns stdout for JSON-RPC frames. Force every log
        // line — including framework startup logs — to stderr so we never
        // corrupt the protocol channel.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(opts =>
        {
            opts.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        ConfigureSharedServices(builder.Services, builder.Configuration);
        // Wire the MCP server only in stdio mode — admin mode doesn't need it.
        builder.Services.AddSingleton<AspireMcpServer>();
        builder.Services.AddHostedService<AspireMcpServerHostedService>();
        var host = builder.Build();

        // Co-host the admin UI in-process so MCP clients (Claude Desktop) bring
        // it up automatically — operator doesn't need a second terminal. If the
        // port is already taken (another MCP client launched a parallel server),
        // log it to stderr and continue; stdio MCP stays functional.
        WebApplication? adminApp = null;
        try
        {
            adminApp = BuildAdminApp(args, ParsePortArg(args) ?? DefaultAdminPort);
            await adminApp.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[aspire-mcp] admin UI failed to start: {ex.Message}");
            adminApp = null;
        }

        try
        {
            await host.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            if (adminApp is not null)
            {
                await adminApp.StopAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task RunAdminAsync(string[] args)
    {
        var app = BuildAdminApp(args, ParsePortArg(args) ?? DefaultAdminPort);
        await app.RunAsync();
    }

    private static WebApplication BuildAdminApp(string[] args, int port)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Load Local.json so the admin UI sees current values when re-opened.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

        // Bind to localhost only — admin UI is unauthenticated and surfaces
        // credentials. Refuse to listen on any other interface.
        builder.WebHost.ConfigureKestrel(opts =>
        {
            opts.Listen(IPAddress.Loopback, port);
        });

        // Suppress request logs going to stdout — when co-hosted alongside stdio
        // MCP, anything on stdout corrupts the JSON-RPC channel.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(opts =>
        {
            opts.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        ConfigureSharedServices(builder.Services, builder.Configuration);

        builder.Services.AddSingleton(_ => new LocalSettingsStore(builder.Environment.ContentRootPath));
        // Replace the default-cwd allowlist store with one that uses the project's
        // content root, so writes from the admin UI land in the correct file.
        builder.Services.AddSingleton(_ => new ToolAllowlistStore(builder.Environment.ContentRootPath));
        builder.Services.AddSingleton<ToolCatalogService>();
        builder.Services.AddSingleton<TenantProbeService>();

        // Accept enums as their string names ("Blocklist") in request bodies and
        // serialize them the same way in responses. Used by the allowlist endpoints.
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();
        app.MapAdminEndpoints();

        Console.Error.WriteLine($"[aspire-mcp] admin UI listening on http://127.0.0.1:{port}/admin");
        return app;
    }

    private static int? ParsePortArg(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--port" && int.TryParse(args[i + 1], out var p) && p > 0 && p <= 65535)
            {
                return p;
            }
        }
        return null;
    }

    private static void ConfigureSharedServices(IServiceCollection services, IConfiguration configuration)
    {
        // Configure options from appsettings.json (and Local override added in admin mode).
        services.Configure<AspireApiOptions>(configuration.GetSection("AspireApi"));
        services.Configure<CacheConfig>(configuration.GetSection("CacheConfig"));

        // Add essential services
        services.AddMemoryCache();
        services.AddSingleton<TokenService>();

        // Configure named HttpClient for AspireAPI
        services.AddHttpClient("AspireAPI", (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<AspireApiOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl);
            }
            client.Timeout = TimeSpan.FromSeconds(options.Timeouts.RequestTimeoutSeconds);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        });

        // Add general HttpClient
        services.AddHttpClient();

        // Add distributed caching if configured
        var useRedisCache = configuration.GetValue<bool>("CacheConfig:UseDistributedCaching");
        if (useRedisCache)
        {
            var redisConnection = configuration.GetValue<string>("Redis:ConnectionString");
            if (!string.IsNullOrEmpty(redisConnection))
            {
                services.AddStackExchangeRedisCache(options =>
                {
                    options.Configuration = redisConnection;
                    options.InstanceName = "AspireMCP:";
                });
            }
            else
            {
                services.AddDistributedMemoryCache();
            }
        }
        else
        {
            services.AddDistributedMemoryCache();
        }

        // Add core services
        services.AddSingleton<AdvancedCachingService>();
        services.AddSingleton<CacheManager>();
        services.AddSingleton<AdvancedFilterService>();
        services.AddSingleton<AspireApiHelpers>();
        services.AddSingleton<AspireApiService>();

        // Register the code-generated tool surface (every endpoint in the Aspire OpenAPI spec).
        // The hand-written ListContacts/ListJobs/ListPayments/ListProperties aliases were
        // removed — they were exact duplicates of the generated ListContact/ListJob/etc.,
        // and never had real clients (the codebase wasn't building before this work).
        services.AddGeneratedAspireTools();

        // Hand-written compositions that bundle multiple raw endpoints into one
        // LLM-friendly verb. Registered as singleton handlers + tool definitions
        // so they show up in tools/list alongside the generated set.
        services.AddSingleton<ListPaymentsHandler>();
        services.AddSingleton<ListPropertiesHandler>();
        services.AddSingleton<ListContactsHandler>();
        services.AddSingleton<ListJobsHandler>();
        services.AddSingleton<GetJobLifecycleHandler>();
        services.AddSingleton<GetCustomer360Handler>();
        services.AddSingleton<RenderScheduleBoardHandler>();
        services.AddSingleton<ListChangedSinceHandler>();
        services.AddSingleton<SearchAspireHandler>();
        services.AddSingleton<GetWorkTicketNotesHandler>();
        services.AddSingleton<IToolDefinition, GetJobLifecycleToolDefinition>();
        services.AddSingleton<IToolDefinition, GetCustomer360ToolDefinition>();
        services.AddSingleton<IToolDefinition, RenderScheduleBoardToolDefinition>();
        services.AddSingleton<IToolDefinition, ListChangedSinceToolDefinition>();
        services.AddSingleton<IToolDefinition, SearchAspireToolDefinition>();
        services.AddSingleton<IToolDefinition, GetWorkTicketNotesToolDefinition>();

        // Operator-facing infrastructure (consumed by both stdio + admin modes):
        // - allowlist gates ListTools and CallTool so disabling a tool from the
        //   admin UI removes it from MCP clients too.
        // - tail buffer captures every call for the admin UI's recent-activity panel.
        // Allowlist reads/writes appsettings.Local.json. We pass the project's
        // content root rather than AppContext.BaseDirectory (which is bin/Debug/...)
        // so it matches LocalSettingsStore's path. Admin-mode DI overrides this
        // with the resolved WebHost ContentRoot below.
        services.AddSingleton<AdminWeb.ToolAllowlistStore>(sp =>
            new AdminWeb.ToolAllowlistStore(Directory.GetCurrentDirectory()));
        services.AddSingleton<AdminWeb.CallTailBuffer>();

        // Single shared router: hand-written 4 + 158 generated tools, registered
        // once in the singleton factory. Both AspireMcpServer (stdio mode) and
        // the admin web layer (admin mode) consume this same instance.
        services.AddSingleton<AspireToolRouter>(sp =>
        {
            var router = new AspireToolRouter(sp);
            router.RegisterTool("ListPayments", p => p.GetRequiredService<ListPaymentsHandler>());
            router.RegisterTool("ListProperties", p => p.GetRequiredService<ListPropertiesHandler>());
            router.RegisterTool("ListContacts", p => p.GetRequiredService<ListContactsHandler>());
            router.RegisterTool("ListJobs", p => p.GetRequiredService<ListJobsHandler>());
            router.RegisterTool("GetJobLifecycle", p => p.GetRequiredService<GetJobLifecycleHandler>());
            router.RegisterTool("GetCustomer360", p => p.GetRequiredService<GetCustomer360Handler>());
            router.RegisterTool("RenderScheduleBoard", p => p.GetRequiredService<RenderScheduleBoardHandler>());
            router.RegisterTool("ListChangedSince", p => p.GetRequiredService<ListChangedSinceHandler>());
            router.RegisterTool("SearchAspire", p => p.GetRequiredService<SearchAspireHandler>());
            router.RegisterTool("GetWorkTicketNotes", p => p.GetRequiredService<GetWorkTicketNotesHandler>());
            router.RegisterGeneratedTools(sp);
            return router;
        });
    }
}

public class AspireMcpServerHostedService : IHostedService
{
    private readonly AspireMcpServer _server;
    private readonly ILogger<AspireMcpServerHostedService> _logger;

    public AspireMcpServerHostedService(AspireMcpServer server, ILogger<AspireMcpServerHostedService> logger)
    {
        _server = server;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting Aspire MCP Server (stdio transport)…");
        await _server.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping Aspire MCP Server…");
        await _server.StopAsync(cancellationToken);
    }
}
