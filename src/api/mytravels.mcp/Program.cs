using Flagsmith;
using Microsoft.EntityFrameworkCore;
using OpenFeature.Contrib.Providers.Flagsmith;
using OpenTelemetry;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using RabbitMQ.Client;
using System.Globalization;
using System.Reflection;
using mytravels.common.Config;
using mytravels.common.Extensions;
using mytravels.common.Services;
using mytravels.contract.Config;
using mytravels.contract.Interfaces;
using mytravels.domain;
using mytravels.domain.Features.PointOfInterest;
using OpenFeature;
using mytravels.domain.Features.Traceability;
using mytravels.mcp.Tools;
using mytravels.storage;

var builder = WebApplication.CreateBuilder(args);

var otelServiceName = builder.Configuration["OTEL_SERVICE_NAME"] ?? "mytravels-mcp";

builder.Services.AddOpenTelemetry()
       .ConfigureResource(resource => resource.AddService(otelServiceName))
       .WithMetrics(metrics => metrics
           .AddAspNetCoreInstrumentation()
           .AddHttpClientInstrumentation()
           .AddRuntimeInstrumentation())
       .WithTracing(tracing => tracing
           .AddAspNetCoreInstrumentation()
           .AddHttpClientInstrumentation()
           .AddSource("Npgsql"))
       .UseOtlpExporter();

builder.Configuration
       .SetBasePath(Directory.GetCurrentDirectory())
       .AddJsonFile("appsettings.json", optional: true)
       .AddEnvironmentVariables()
       .AddUserSecrets<Program>()
       .Build();

builder.Services.AddSingleton<IConnectionFactory>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new ConnectionFactory()
    {
        Uri = new Uri(configuration.GetValue<string>("RabbitMQ:Uri")),
        ClientProvidedName = Assembly.GetExecutingAssembly().GetName().Name
    };
});

builder.Services.AddTransient<IMessagePublisher, MessagePublisher>();
builder.Services.AddTransient<IMessageAuditLogger, MessageAuditLogger>();
builder.Services.AddTransient<IObjectStorageService, S3StorageService>();
builder.Services.AddTransient<IGeoService, ImageMetadataService>();
builder.Services.AddMapsService(builder.Configuration);
builder.Services.AddTransient<SolrClient>();
builder.Services.AddTransient<ISolrSearchService, SolrSearchService>();
builder.Services.AddTransient<ISolrIndexService, SolrIndexService>();
builder.Services.AddTransient<IEmbeddingService, TeiEmbeddingService>();
// Constructor dependency of the shared PointOfInterestService only: search_pointofinterest never sets
// SolrSearchQuery.RewriteTerm (its caller is already an LLM composing the term), so no AnthropicApiKey is needed here.
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ISearchTermRewriter, AnthropicSearchTermRewriter>();
builder.Services.AddTransient<IPointOfInterestService, PointOfInterestService>();
builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();

builder.Services.AddTransient<IImageDescriptionService, AnthropicImageDescriptionService>();
builder.Services.AddDbContext<ICoreDbContext, CoreDbContext>(
options =>
{
    string connectionString = builder.Configuration.GetConnectionString("CoreDbContext")
                    ?? throw new InvalidOperationException("Connection string 'CoreDbContext' not found.");
    options.UseNpgsql(connectionString, options =>
    {
        options.MigrationsHistoryTable("EFMigrationsHistory", schema: "config");
        options.EnableRetryOnFailure();
    });
});

builder.Services.Configure<ObjectStorageConfig>(builder.Configuration.GetSection("ObjectStorage"));
builder.Services.Configure<SolrConfig>(builder.Configuration.GetSection("Solr"));
builder.Services.Configure<EmbeddingConfig>(builder.Configuration.GetSection("Embeddings"));
builder.Services.Configure<VectorSearchConfig>(builder.Configuration.GetSection("VectorSearch"));

// mcp reads enable-vector-search from Flagsmith, the same provider and environment api uses, so both follow the flag.
var flagsmithProvider = new FlagsmithProvider(
    new FlagsmithProviderConfiguration(),
    new FlagsmithConfiguration
    {
        ApiUri = new Uri(builder.Configuration["Flagsmith:ApiUri"]!),
        EnvironmentKey = builder.Configuration["Flagsmith:ServerSideEnvironmentKey"],
        EnableAnalytics = false,
        Retries = 1,
    });
await OpenFeature.Api.Instance.SetProviderAsync(flagsmithProvider);
builder.Services.AddSingleton(OpenFeature.Api.Instance.GetClient("mytravels-mcp"));

builder.Services
       .AddMcpServer()
       .WithHttpTransport()
       .WithTools<PointOfInterestMcpTools>()
       .WithTools<PlaceMcpTools>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok("mcp is running..."));
app.MapMcp();

CultureInfo ci = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = ci;
Thread.CurrentThread.CurrentUICulture = ci;

await app.RunAsync();
