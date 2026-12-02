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
using mytravels.domain.Features.FailedMessages;
using mytravels.domain.Features.PointOfInterest;
using mytravels.domain.Features.Traceability;
using mytravels.functions;
using mytravels.storage;

var builder = WebApplication.CreateBuilder(args);

var otelServiceName = builder.Configuration["OTEL_SERVICE_NAME"] ?? "mytravels-messaging";

builder.Services.AddOpenTelemetry()
       .ConfigureResource(resource => resource.AddService(otelServiceName))
       .WithMetrics(metrics => metrics
           .AddAspNetCoreInstrumentation()
           .AddHttpClientInstrumentation()
           .AddRuntimeInstrumentation())
       .WithTracing(tracing => tracing
           .AddAspNetCoreInstrumentation()
           .AddHttpClientInstrumentation()
           .AddSource("Npgsql")
           .AddSource("MyTravels.RabbitMQ"))
       .UseOtlpExporter();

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

builder.Services.AddSingleton<IConnectionFactory>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new ConnectionFactory()
    {
        Uri = new Uri(configuration.GetValue<string>("RabbitMQ:Uri")),
        ClientProvidedName = Assembly.GetExecutingAssembly().GetName().Name
    };
});

builder.Services.Configure<ObjectStorageConfig>(builder.Configuration.GetSection("ObjectStorage"));
builder.Services.Configure<SolrConfig>(builder.Configuration.GetSection("Solr"));
builder.Services.Configure<EmbeddingConfig>(builder.Configuration.GetSection("Embeddings"));

builder.Services.AddTransient<SolrClient>();
builder.Services.AddTransient<ISolrSearchService, SolrSearchService>();
builder.Services.AddTransient<ISolrIndexService, SolrIndexService>();
builder.Services.AddTransient<IEmbeddingService, TeiEmbeddingService>();
builder.Services.AddTransient<IGeoService, ImageMetadataService>();
builder.Services.AddTransient<IMessagePublisher, MessagePublisher>();
builder.Services.AddTransient<IMessageAuditLogger, MessageAuditLogger>();
builder.Services.AddTransient<IFailedMessageWriter, FailedMessageWriter>();
builder.Services.AddMapsService(builder.Configuration);
builder.Services.AddTransient<IObjectStorageService, S3StorageService>();
builder.Services.AddTransient<IImageDescriptionService, AnthropicImageDescriptionService>();
// Constructor dependency of the shared PointOfInterestService only: messaging never searches.
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ISearchTermRewriter, AnthropicSearchTermRewriter>();
builder.Services.AddTransient<IPointOfInterestService, PointOfInterestService>();

// Register message subscribers (hosted services)
builder.Services.AddHostedService<AppendFormattedAddress>();
builder.Services.AddHostedService<AppendFormattedAddressSweeper>();
builder.Services.AddHostedService<ResizeImage>();
builder.Services.AddHostedService<AppendImageTags>();
builder.Services.AddHostedService<IndexSolr>();
builder.Services.AddHostedService<ReindexSolr>();

// Create the SOLR fields the app queries, retrying until SOLR is reachable
builder.Services.AddHostedService<SolrSchemaInitializer>();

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
builder.Services.AddSingleton(OpenFeature.Api.Instance.GetClient("mytravels-messaging"));

var app = builder.Build();

CultureInfo ci = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = ci;
Thread.CurrentThread.CurrentUICulture = ci;

app.MapGet("{**path}", (HttpResponse response) => response.WriteAsync("Service is running..."));

await app.RunAsync();
