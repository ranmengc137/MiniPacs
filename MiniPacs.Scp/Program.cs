using FellowOakDicom;
using FellowOakDicom.Network;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniPacs.Scp.Dicom;
using MiniPacs.Scp.Services;
using Serilog;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// -----------------------------------------------------------------------------
// MODERN .NET HOSTING MODEL
// -----------------------------------------------------------------------------
// We use 'Host.CreateApplicationBuilder' which is the standard way to build 
// console apps, worker services, and web APIs in .NET 8+.
// It provides built-in support for Configuration (appsettings.json), 
// Dependency Injection (DI), and Logging.
var builder = Host.CreateApplicationBuilder(args);

// -----------------------------------------------------------------------------
// 1. CONFIGURE LOGGING (Serilog)
// -----------------------------------------------------------------------------
// We replace the default .NET logger with Serilog.
// WHY? Serilog supports "Structured Logging". Instead of just text, it logs 
// JSON objects. This allows us to query logs by properties like "StudyInstanceUID" 
// or "TraceId" later in tools like Elasticsearch or Seq.
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration) // Reads settings from appsettings.json
    .Enrich.FromLogContext() // Allows us to push properties (like Correlation IDs) into the log context dynamically
    .WriteTo.Console() // Outputs to the console/terminal
    .CreateLogger();

// Clear default providers (like the basic Console logger) to avoid duplicate logs
builder.Logging.ClearProviders();
builder.Logging.AddSerilog();

// -----------------------------------------------------------------------------
// 2. CONFIGURE OBSERVABILITY (OpenTelemetry)
// -----------------------------------------------------------------------------
// OpenTelemetry is the industry standard for "Distributed Tracing".
// It tracks a request as it flows through multiple services (e.g., Modality -> SCP -> S3).
builder.Services.AddOpenTelemetry()
    .WithTracing(tracerProviderBuilder =>
    {
        tracerProviderBuilder
            .AddSource("MiniPacs.Scp") // Listen for traces created by our specific ActivitySource name
            .SetResourceBuilder(
                ResourceBuilder.CreateDefault()
                    .AddService("MiniPacs.Scp")) // Identify this service name in the trace output
            .AddConsoleExporter(); // For now, print traces to console. In prod, this goes to Jaeger/Zipkin/OtelCollector.
    });

// -----------------------------------------------------------------------------
// 3. REGISTER SERVICES (Dependency Injection)
// -----------------------------------------------------------------------------
// DI allows us to write loosely coupled code. We ask for an interface (IBlobStorageService),
// and the container provides the implementation (BlobStorageService).

// 'Singleton': Created ONCE and shared for the entire lifetime of the app.
// Good for stateless services or connections that are expensive to create.
builder.Services.AddSingleton<IBlobStorageService, BlobStorageService>();
builder.Services.AddSingleton<IMetadataService, MetadataService>();
builder.Services.AddSingleton<PacsOrchestrator>();

// Register AWS S3
builder.Services.AddDefaultAWSOptions(builder.Configuration.GetAWSOptions());
builder.Services.AddAWSService<Amazon.S3.IAmazonS3>();

// Register fo-dicom internal services (needed for DicomServiceDependencies)
builder.Services.AddFellowOakDicom();

// 'Transient': Created NEW every time it is requested.
// CRITICAL: DICOM Services (CStoreScp) MUST be Transient or Scoped because `fo-dicom`
// creates a new instance of this class for every single TCP connection (Association).
// If this were Singleton, one connection's state might leak into another!
builder.Services.AddTransient<CStoreScp>();

// Build the host (compiles the DI container).
var host = builder.Build();

// -----------------------------------------------------------------------------
// 4. BRIDGE FO-DICOM WITH MICROSOFT DI
// -----------------------------------------------------------------------------
// `fo-dicom` is an older library that pre-dates modern Microsoft DI.
// It has its own internal dependency resolution.
// This line tells `fo-dicom` to look into our modern .NET `host.Services` 
// whenever it needs to resolve dependencies (like ILogger or our PacsOrchestrator).
DicomSetupBuilder.UseServiceProvider(host.Services);

// 5. START THE SERVER
var logger = host.Services.GetRequiredService<ILogger<Program>>();
var port = 11112; // Standard DICOM Port is 104, but requires root. 11112 is common for dev.

logger.LogInformation("Starting DICOM Server on port {Port}...", port);

// Create the DICOM Server.
// We use 'IDicomServerFactory' (resolved from DI) to instantiate the server.
// <CStoreScp>: Specifies the class that handles the network events.
// The library will instantiate CStoreScp (using DI) whenever a Modality connects.
var serverFactory = host.Services.GetRequiredService<IDicomServerFactory>();
var server = serverFactory.Create<CStoreScp>(port);

// -----------------------------------------------------------------------------
// 6. GRACEFUL SHUTDOWN
// -----------------------------------------------------------------------------
// We hook into the ApplicationStopping event. When you press Ctrl+C or Docker stops the container,
// this ensures we close the network socket and finish processing pending requests cleanly.
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() => 
{
    logger.LogInformation("Stopping DICOM Server...");
    server.Dispose(); // Closes the listening socket
});

// Run the application (blocks here until stopped)
await host.RunAsync();
