using System.Text.Json;
using DicomArchive.Server.Data;
using DicomArchive.Server.Endpoints;
using DicomArchive.Server.Middleware;
using DicomArchive.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

// ── Host ──────────────────────────────────────────────────────────────────────
// As a Windows Service the process starts in C:\Windows\System32, so the content
// root (wwwroot, appsettings.json) must be pinned to the install folder.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
builder.Services.AddWindowsService(o => o.ServiceName = "DicomArchiveServer"); // no-op unless run by the SCM

// Site configuration lives outside the install folder so updates never overwrite it.
// Precedence: appsettings.json < site settings file < environment variables.
var siteSettings = builder.Configuration["DICOMARCHIVE_SETTINGS"];
if (string.IsNullOrWhiteSpace(siteSettings) && OperatingSystem.IsWindows())
    siteSettings = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DicomArchive", "server", "server.settings.json");
if (!string.IsNullOrWhiteSpace(siteSettings))
{
    builder.Configuration.AddJsonFile(siteSettings, optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
    // Listen addresses from the site file, e.g. "http://0.0.0.0:8080"
    if (builder.Configuration["Urls"] is { Length: > 0 } urls)
        builder.WebHost.UseUrls(urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

// ── Aspire service defaults ───────────────────────────────────────────────────
// Adds OpenTelemetry tracing + metrics, health checks, service discovery,
// and structured logging. This is the line that lights up the Aspire dashboard.
builder.AddServiceDefaults();

// ── Database ──────────────────────────────────────────────────────────────────
// When running under Aspire, the connection string is injected automatically
// from the AppHost's postgres resource reference.
// When running standalone, it reads from CONNECTIONSTRINGS__dicom-archive
// or DATABASE_URL in the environment.
//
// We register both:
//  - AddNpgsqlDbContext  → scoped ArchiveDbContext for Minimal API endpoints
//  - AddDbContextFactory → IDbContextFactory for RouterService + QueueProcessorService
//    (background services need to create their own scopes)
builder.AddNpgsqlDbContext<ArchiveDbContext>("dicom-archive");
builder.Services.AddDbContextFactory<ArchiveDbContext>(lifetime: ServiceLifetime.Scoped);

// ── Authentication ────────────────────────────────────────────────────────────
builder.Services
    .AddAuthentication(ApiKeyAuthHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthHandler>(
        ApiKeyAuthHandler.SchemeName, _ => { });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AgentPolicy", policy =>
        policy.RequireAuthenticatedUser()
              .AddAuthenticationSchemes(ApiKeyAuthHandler.SchemeName));

// ── Application services ──────────────────────────────────────────────────────
builder.Services.AddSingleton(RoutingOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<RoutingQueueSignal>();
builder.Services.AddScoped<RouterService>();
builder.Services.AddScoped<PriorRoutingService>();
builder.Services.AddSingleton(DicomArchive.Server.Services.Hl7.Hl7Options.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<DicomArchive.Server.Services.Hl7.Hl7OrderService>();
builder.Services.AddHostedService<DicomArchive.Server.Services.Hl7.MllpListenerService>();
builder.Services.AddSingleton(DicomArchive.Server.Services.QueryRetrieve.QrOptions.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<DicomArchive.Server.Services.QueryRetrieve.ArchiveQueryService>();
builder.Services.AddHostedService<DicomArchive.Server.Services.QueryRetrieve.QrScpService>();
builder.Services.AddSingleton<StorageVolumeRegistry>();
builder.Services.AddSingleton<StorageLocationRegistry>();
builder.Services.AddScoped<StorageService>();
builder.Services.AddHostedService<QueueProcessorService>();
builder.Services.AddHostedService<StorageMigrationService>();
builder.Services.AddHostedService<RelayStagingService>();
builder.Services.AddSingleton<RetentionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetentionService>());
builder.Services.AddHostedService<DicomArchive.Server.Services.Import.ImportService>();
builder.Services.AddHealthChecks().AddCheck<StorageHealthCheck>("storage");
builder.Services.AddHttpClient();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

// Register the DicomArchive.Router ActivitySource for OpenTelemetry tracing
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("DicomArchive.Router"));

var app = builder.Build();

// ── Middleware ────────────────────────────────────────────────────────────────
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();   // serves wwwroot/index.html
app.MapDefaultEndpoints(); // Aspire health + liveness probes (Development only)
// Container / load-balancer readiness in every environment: database reachable and
// storage writable. Returns only Healthy/Unhealthy, no details.
app.MapHealthChecks("/healthz");
app.UseAuthentication();
app.UseAuthorization();

// ── Schema initialization ─────────────────────────────────────────────────────
// Run DDL on startup so the .NET server can work with a fresh Aspire Postgres
// container. All statements are CREATE TABLE IF NOT EXISTS — safe on existing DBs.
using (var scope = app.Services.CreateScope())
{
    var initLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    await SchemaInitializer.RunAsync(scope.ServiceProvider, initLogger);
    await RetentionService.RecoverInterruptedAsync(scope.ServiceProvider, initLogger);
}

// ── API routes ────────────────────────────────────────────────────────────────
StudyEndpoints.Map(app);
DestinationEndpoints.Map(app);
RuleEndpoints.Map(app);
AgentEndpoints.Map(app);
IngestEndpoints.Map(app);
WadoEndpoints.Map(app);
DicomHeaderEndpoints.Map(app);
MetricsEndpoints.Map(app);
TopologyEndpoints.Map(app);
TestPacsEndpoints.Map(app);
ImportEndpoints.Map(app);
StorageEndpoints.Map(app);
PriorEndpoints.Map(app);
Hl7Endpoints.Map(app);

app.Run();
