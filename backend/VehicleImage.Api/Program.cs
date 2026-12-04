using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Data;
using VehicleImage.Api.DTOs.Images;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.ImageProcessing;
using VehicleImage.Api.Retrieval;
using VehicleImage.Api.Security;
using VehicleImage.Api.Services;
using VehicleImage.Api.Storage;

var builder = WebApplication.CreateBuilder(args);

// 1. Bind and validate configuration options on startup
builder.Services.AddOptions<StorageOptions>()
    .Bind(builder.Configuration.GetSection(StorageOptions.SectionName))
    .PostConfigure(options =>
    {
        if (!string.IsNullOrWhiteSpace(options.RootPath) && !Path.IsPathRooted(options.RootPath))
        {
            options.RootPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, options.RootPath));
        }
    })
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<RetrievalOptions>()
    .Bind(builder.Configuration.GetSection(RetrievalOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<ImageValidationOptions>()
    .Bind(builder.Configuration.GetSection(ImageValidationOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<HtmlExtractionOptions>()
    .Bind(builder.Configuration.GetSection(HtmlExtractionOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<RetryOptions>()
    .Bind(builder.Configuration.GetSection(RetryOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<BulkImportOptions>()
    .Bind(builder.Configuration.GetSection(BulkImportOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<GoogleDriveOptions>()
    .Bind(builder.Configuration.GetSection(GoogleDriveOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<IngressOptions>()
    .Bind(builder.Configuration.GetSection(IngressOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<WorkbookCleaningOptions>()
    .Bind(builder.Configuration.GetSection(WorkbookCleaningOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<AiWorkerOptions>()
    .Bind(builder.Configuration.GetSection(AiWorkerOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<AwsS3Options>()
    .Bind(builder.Configuration.GetSection(AwsS3Options.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// 2. Database registration (SQL Server primary; supports Sqlite provider with dedicated EF migrations)
string dbProvider = builder.Configuration.GetValue<string>("DatabaseProvider") ?? "SqlServer";

if (string.Equals(dbProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDbContext<SqliteApplicationDbContext>((sp, options) =>
    {
        string connStr = sp.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
        options.UseSqlite(connStr);
    });
    builder.Services.AddScoped<ApplicationDbContext>(sp =>
        sp.GetRequiredService<SqliteApplicationDbContext>());
}
else
{
    builder.Services.AddDbContext<ApplicationDbContext>((sp, options) =>
    {
        string connStr = sp.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
        options.UseSqlServer(connStr);
    });
}

// 3. Controllers, Validation error shaping (400 VALIDATION_FAILED), ProblemDetails, and GlobalExceptionHandler
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            string detail = string.Join("; ", context.ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => e.ErrorMessage)
                .Where(m => !string.IsNullOrWhiteSpace(m)));

            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = "One or more request validation errors occurred.";
            }

            string traceId = Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
            var failure = new ImageFailureResponse(
                Code: ErrorCodes.ValidationFailed,
                Title: "Validation Failed",
                Detail: detail,
                Status: StatusCodes.Status400BadRequest,
                TraceId: traceId,
                Retryable: false,
                RetryAfterSeconds: null,
                StatusType: "https://tools.ietf.org/html/rfc9110#section-15.5.1");

            return new BadRequestObjectResult(failure)
            {
                ContentTypes = { "application/problem+json" }
            };
        };
    });

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// 4. Validation, storage singletons and HttpClient
builder.Services.AddSingleton<UrlValidator>();
builder.Services.AddSingleton<ImageValidator>();
builder.Services.AddSingleton<IImageStorage, LocalFileStorage>();

builder.Services.AddHttpClient(DirectImageRetriever.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan; // Enforced per-request by DirectImageRetriever
})
.ConfigurePrimaryHttpMessageHandler(sp =>
{
    var retrievalOptions = sp.GetRequiredService<IOptions<RetrievalOptions>>().Value;
    return new System.Net.Http.SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(retrievalOptions.ConnectTimeoutSeconds),
        PooledConnectionLifetime = TimeSpan.FromSeconds(retrievalOptions.PooledConnectionLifetimeSeconds),
        MaxResponseHeadersLength = 64
    };
});

builder.Services.AddHttpClient(GoogleDriveApiRetriever.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan; // Enforced per-request by GoogleDriveApiRetriever
})
.ConfigurePrimaryHttpMessageHandler(sp =>
{
    var retrievalOptions = sp.GetRequiredService<IOptions<RetrievalOptions>>().Value;
    return new System.Net.Http.SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(retrievalOptions.ConnectTimeoutSeconds),
        PooledConnectionLifetime = TimeSpan.FromSeconds(retrievalOptions.PooledConnectionLifetimeSeconds),
        MaxResponseHeadersLength = 64
    };
});

builder.Services.AddHttpClient(IngressSourceResolver.SsrfGuardedHttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.ConfigurePrimaryHttpMessageHandler(sp =>
{
    var retrievalOptions = sp.GetRequiredService<IOptions<RetrievalOptions>>().Value;
    return new System.Net.Http.SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(retrievalOptions.ConnectTimeoutSeconds),
        PooledConnectionLifetime = TimeSpan.FromSeconds(retrievalOptions.PooledConnectionLifetimeSeconds),
        MaxResponseHeadersLength = 64,
        ConnectCallback = async (context, cancellationToken) =>
        {
            System.Net.IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(
                context.DnsEndPoint.Host,
                cancellationToken);

            System.Net.IPAddress? safeIp = addresses.FirstOrDefault(ip => !IngressSourceResolver.IsNonPublicIpAddress(ip));
            if (safeIp is null)
            {
                throw ImageIngestionException.UnsafeDestination(
                    "Resolved destination IP address is loopback, private, or link-local and is not permitted.");
            }

            var socket = new System.Net.Sockets.Socket(safeIp.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new System.Net.IPEndPoint(safeIp, context.DnsEndPoint.Port), cancellationToken);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };
});

// 5. Retrieval and application services
builder.Services.AddScoped<DirectImageRetriever>();
builder.Services.AddScoped<HtmlImageRetriever>();
builder.Services.AddScoped<GoogleDriveApiRetriever>();
builder.Services.AddScoped<RetrievalOrchestrator>();
builder.Services.AddScoped<ImageIngestionService>();
builder.Services.AddScoped<IImageIngestionService>(sp => sp.GetRequiredService<ImageIngestionService>());
builder.Services.AddScoped<ImageDeliveryService>();
builder.Services.AddScoped<IImageDeliveryService>(sp => sp.GetRequiredService<ImageDeliveryService>());
builder.Services.AddScoped<VehicleService>();
builder.Services.AddScoped<IVehicleService>(sp => sp.GetRequiredService<VehicleService>());
builder.Services.AddScoped<IVehicleImportService, VehicleImportService>();
builder.Services.AddScoped<IIngressSourceResolver, IngressSourceResolver>();
builder.Services.AddSingleton<IOpenXmlArchiveValidator, OpenXmlArchiveValidator>();
builder.Services.AddScoped<IWorkbookCleanerService, WorkbookCleanerService>();
builder.Services.AddScoped<IVehicleRowGrouperService, VehicleRowGrouperService>();
builder.Services.AddScoped<IStagingMediaStorage, S3StagingMediaStorage>();
builder.Services.AddScoped<IPhase3StagingOrchestrator, Phase3StagingOrchestrator>();
builder.Services.AddScoped<IPhase5CommitService, Phase5CommitService>();
builder.Services.AddScoped<IVehicleExportService, VehicleExportService>();

builder.Services.AddSingleton<Amazon.S3.IAmazonS3>(sp =>
{
    var s3Options = sp.GetRequiredService<IOptions<AwsS3Options>>().Value;
    var region = Amazon.RegionEndpoint.GetBySystemName(s3Options.Region);
    return new Amazon.S3.AmazonS3Client(region);
});

builder.Services.AddHttpClient<IAiSchemaMapperClient, AiSchemaMapperClient>((sp, client) =>
{
    var aiOptions = sp.GetRequiredService<IOptions<AiWorkerOptions>>().Value;
    string normalizedBaseUrl = aiOptions.BaseUrl.TrimEnd('/') + "/";
    client.BaseAddress = new Uri(normalizedBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(aiOptions.TimeoutSeconds);
});

builder.Services.AddHttpClient<IAiDescriptionClient, AiDescriptionClient>((sp, client) =>
{
    var aiOptions = sp.GetRequiredService<IOptions<AiWorkerOptions>>().Value;
    string normalizedBaseUrl = aiOptions.BaseUrl.TrimEnd('/') + "/";
    client.BaseAddress = new Uri(normalizedBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(aiOptions.TimeoutSeconds);
});

// 6. CORS for React Vite dashboard and health checks
builder.Services.AddCors(options =>
{
    options.AddPolicy("DashboardCors", policy =>
    {
        policy.WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

builder.Services.AddHealthChecks();
builder.Services.AddOpenApi();

var app = builder.Build();

// 7. Startup storage root verification: outside web root, created, and writable
InitializeAndVerifyStorageRoot(app.Services, app.Environment);

if (string.Equals(builder.Configuration.GetValue<string>("DatabaseProvider"), "Sqlite", StringComparison.OrdinalIgnoreCase) &&
    !builder.Configuration.GetValue<bool>("SkipStartupMigrate"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<SqliteApplicationDbContext>();
    db.Database.Migrate();
}

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseCors("DashboardCors");
app.UseAuthorization();
app.MapHealthChecks("/health");
app.MapControllers();

app.Run();

static void InitializeAndVerifyStorageRoot(IServiceProvider services, IWebHostEnvironment env)
{
    var storageOptions = services.GetRequiredService<IOptions<StorageOptions>>().Value;
    string fullStorageRoot = Path.GetFullPath(storageOptions.RootPath);

    string webRoot = !string.IsNullOrWhiteSpace(env.WebRootPath)
        ? Path.GetFullPath(env.WebRootPath)
        : Path.GetFullPath(Path.Combine(env.ContentRootPath, "wwwroot"));

    StringComparison pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    string webRootWithSep = webRoot.EndsWith(Path.DirectorySeparatorChar)
        ? webRoot
        : webRoot + Path.DirectorySeparatorChar;

    if (string.Equals(fullStorageRoot, webRoot, pathComparison) ||
        fullStorageRoot.StartsWith(webRootWithSep, pathComparison))
    {
        throw new InvalidOperationException(
            $"Storage:RootPath ('{fullStorageRoot}') must be outside the web root ('{webRoot}').");
    }

    Directory.CreateDirectory(fullStorageRoot);
    VerifyStorageRootWritable(fullStorageRoot);
}

static void VerifyStorageRootWritable(string storageRoot)
{
    string probePath = Path.Combine(
        storageRoot,
        $".vehicle-image-write-check-{Guid.NewGuid():N}.tmp");
    Exception? writeFailure = null;

    try
    {
        using var probe = new FileStream(
            probePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 256,
            options: FileOptions.WriteThrough);
        probe.Write([0x56, 0x49]);
        probe.Flush(flushToDisk: true);
    }
    catch (Exception ex)
    {
        writeFailure = ex;
    }

    try
    {
        if (File.Exists(probePath))
        {
            File.Delete(probePath);
        }
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            "Storage:RootPath verification temporary file could not be removed.",
            ex);
    }

    if (writeFailure is not null)
    {
        throw new InvalidOperationException(
            "Storage:RootPath could not be verified as writable.",
            writeFailure);
    }
}

public partial class Program;
