using Flagsmith;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;
using OpenFeature.Contrib.Providers.Flagsmith;
using OpenTelemetry;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using RabbitMQ.Client;
using System.Globalization;
using System.Reflection;
using mytravels.api.Extensions;
using mytravels.api.Middleware;
using mytravels.common.Config;
using mytravels.common.Extensions;
using mytravels.common.Services;
using mytravels.contract.Config;
using mytravels.contract.Interfaces;
using mytravels.domain;
using mytravels.domain.Features.FailedMessages;
using mytravels.domain.Features.PointOfInterest;
using mytravels.domain.Features.Traceability;
using mytravels.storage;

var builder = WebApplication.CreateBuilder(args);

var otelServiceName = builder.Configuration["OTEL_SERVICE_NAME"] ?? "mytravels-api";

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
           .AddSource("MyTravels.RabbitMQ")
           .AddSource(AnthropicSearchTermRewriter.ActivitySourceName))
       .UseOtlpExporter();

builder.Configuration
       .SetBasePath(Directory.GetCurrentDirectory())
       .AddJsonFile("appsettings.json", optional: true)
       .AddEnvironmentVariables()
       .AddUserSecrets<Program>()
       .Build();

builder.Services
       .AddControllers(options =>
       {
           options.Conventions.Add(new RouteTokenTransformerConvention(new LowercaseParameterTransformer()));
       })
       .AddJsonOptions(options =>
       {
       });

builder.Services.AddRouting(options => options.LowercaseUrls = true);

builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "MyTravels API", Version = "v1" });
    options.TagActionsBy(apiDesc =>
    {
        var controllerName = apiDesc.ActionDescriptor.RouteValues["controller"];
        return new[] { controllerName?.ToLower() };
    });
});

string allowedOrigins = builder.Configuration.GetValue<string>("CorsHosts");

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowSpecificOrigin",
        builder => builder
            .WithOrigins(allowedOrigins.Split(';'))
            .AllowAnyHeader()
            .AllowAnyMethod());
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

builder.Services.AddTransient<IMessagePublisher, MessagePublisher>();
builder.Services.AddTransient<IMessageAuditLogger, MessageAuditLogger>();
builder.Services.AddTransient<ITraceabilityService, TraceabilityService>();
builder.Services.AddTransient<IFailedMessageService, FailedMessageService>();
builder.Services.AddTransient<IObjectStorageService, S3StorageService>();
builder.Services.AddTransient<IGeoService, ImageMetadataService>();
builder.Services.AddMapsService(builder.Configuration);
builder.Services.AddTransient<IImageDescriptionService, AnthropicImageDescriptionService>();
builder.Services.AddTransient<SolrClient>();
builder.Services.AddTransient<ISolrSearchService, SolrSearchService>();
builder.Services.AddTransient<ISolrIndexService, SolrIndexService>();
builder.Services.AddTransient<IEmbeddingService, TeiEmbeddingService>();
builder.Services.AddMemoryCache();
// Singleton so one AnthropicClient serves every request; it caches rewrites in IMemoryCache by normalised term.
builder.Services.AddSingleton<ISearchTermRewriter, AnthropicSearchTermRewriter>();
builder.Services.AddTransient<IPointOfInterestService, PointOfInterestService>();
builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();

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
builder.Services.AddSingleton(OpenFeature.Api.Instance.GetClient("mytravels-api"));

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "MyTravels API V1");
    options.DocumentTitle = "MyTravels API Docs";
});

if (app.Environment.IsProduction())
{
    app.Use(async (context, next) =>
    {
        context.Response.Headers.Append("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
        context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
        await next.Invoke();
    });
    app.UseHsts();
}

app.UseApiExceptionHandler();
app.UseHttpsRedirection();
app.UseCors("AllowSpecificOrigin");
app.UseRouting();
app.MapControllers();

CultureInfo ci = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = ci;
Thread.CurrentThread.CurrentUICulture = ci;

await app.RunAsync();
