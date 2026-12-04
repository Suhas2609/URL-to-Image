using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace VehicleImage.IntegrationTests;

public sealed class MockSupplierServer : IAsyncDisposable
{
    private WebApplication? _app;
    private readonly ConcurrentDictionary<string, int> _requestCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentBag<string> _requestMethods = [];
    private readonly HashSet<string> _disabledRoutes = new(StringComparer.OrdinalIgnoreCase);

    public Uri BaseUri { get; private set; } = null!;
    public int Port => BaseUri.Port;

    public byte[] ValidJpegBytes { get; private set; } = null!;
    public byte[] ValidLargeJpegBytes { get; private set; } = null!;
    public byte[] ValidMediumPngBytes { get; private set; } = null!;
    public byte[] ValidPngBytes { get; private set; } = null!;
    public byte[] ValidWebPBytes { get; private set; } = null!;
    public byte[] ValidMinimalXlsxBytes { get; private set; } = null!;
    public byte[] CorruptedJpegBytes { get; private set; } = null!;
    public byte[] UnsupportedGifBytes { get; private set; } = null!;
    public byte[] UnsupportedBmpBytes { get; private set; } = null!;
    public byte[] TooSmallPngBytes { get; private set; } = null!;
    public byte[] DecompressionBombPngBytes { get; private set; } = null!;

    public static async Task<MockSupplierServer> StartAsync()
    {
        var server = new MockSupplierServer();
        await server.InitializeAsync();
        return server;
    }

    public int GetRequestCount(string path)
        => _requestCounts.TryGetValue(path, out int count) ? count : 0;

    public int TotalRequests => _requestCounts.Values.Sum();

    public IReadOnlyCollection<string> RequestMethods => _requestMethods.ToArray();

    public void DisableRoute(string path) => _disabledRoutes.Add(path);

    public void ResetCounters()
    {
        _requestCounts.Clear();
        _requestMethods.Clear();
    }

    public string Url(string relativePath)
    {
        string clean = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        // Use a realistic public-looking hostname "supplier.test" that resolves to 127.0.0.1 in our test resolver
        return $"http://supplier.test:{Port}{clean}";
    }

    private async Task InitializeAsync()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        await GenerateFixtureBytesAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            string path = context.Request.Path.Value ?? "/";
            _requestMethods.Add(context.Request.Method);
            _requestCounts.AddOrUpdate(path, 1, (_, count) => count + 1);

            if (_disabledRoutes.Contains(path))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next();
        });

        // 1. Image fixtures
        app.MapGet("/fixtures/images/valid-car.jpg", () => Results.Bytes(ValidJpegBytes, "image/jpeg"));
        app.MapGet("/fixtures/images/large-car.jpg", () => Results.Bytes(ValidLargeJpegBytes, "image/jpeg"));
        app.MapGet("/fixtures/images/medium-car.png", () => Results.Bytes(ValidMediumPngBytes, "image/png"));
        app.MapGet("/fixtures/images/valid-car.png", () => Results.Bytes(ValidPngBytes, "image/png"));
        app.MapGet("/fixtures/images/valid-car.webp", () => Results.Bytes(ValidWebPBytes, "image/webp"));

        // 1b. Mock Google Drive API v3 endpoints (requires X-Goog-Api-Key header)
        app.MapGet("/drive/v3/files/{fileId}", (string fileId, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(ctx.Request.Headers["X-Goog-Api-Key"]))
            {
                return Results.Json(new { error = new { code = 403, message = "API key missing" } }, statusCode: 403);
            }

            string? alt = ctx.Request.Query["alt"];
            if (string.Equals(alt, "media", StringComparison.OrdinalIgnoreCase))
            {
                return fileId switch
                {
                    "drive-file-valid-jpg-12345" => Results.Bytes(ValidLargeJpegBytes, "image/jpeg"),
                    "drive-file-valid-png-12345" => Results.Bytes(ValidMediumPngBytes, "image/png"),
                    "drive-file-valid-webp-12345" => Results.Bytes(ValidWebPBytes, "image/webp"),
                    "drive-file-corrupted-12345" => Results.Bytes(CorruptedJpegBytes, "image/jpeg"),
                    "drive-xlsx-file-12345" => Results.Bytes(ValidMinimalXlsxBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
                    _ => Results.StatusCode(404)
                };
            }

            return fileId switch
            {
                "drive-file-valid-jpg-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "front-angle.jpg",
                    mimeType = "image/jpeg",
                    size = ValidLargeJpegBytes.Length.ToString(),
                    trashed = false,
                    capabilities = new { canDownload = true }
                }),
                "drive-file-valid-png-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "side-angle.png",
                    mimeType = "image/png",
                    size = ValidMediumPngBytes.Length.ToString(),
                    trashed = false,
                    capabilities = new { canDownload = true }
                }),
                "drive-file-valid-webp-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "rear-angle.webp",
                    mimeType = "image/webp",
                    size = ValidWebPBytes.Length.ToString(),
                    trashed = false,
                    capabilities = new { canDownload = true }
                }),
                "drive-file-corrupted-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "broken.jpg",
                    mimeType = "image/jpeg",
                    size = CorruptedJpegBytes.Length.ToString(),
                    trashed = false,
                    capabilities = new { canDownload = true }
                }),
                "drive-file-nodownload-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "restricted.jpg",
                    mimeType = "image/jpeg",
                    size = "1000",
                    trashed = false,
                    capabilities = new { canDownload = false }
                }),
                "drive-file-trashed-12345" => Results.Json(new
                {
                    id = fileId,
                    name = "deleted.jpg",
                    mimeType = "image/jpeg",
                    size = "1000",
                    trashed = true,
                    capabilities = new { canDownload = true }
                }),
                "drive-file-private-12345" => Results.Json(
                    new { error = new { code = 404, message = "File not found" } },
                    statusCode: 404),
                _ => Results.StatusCode(404)
            };
        });

        app.MapGet("/drive/v3/files", (HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(ctx.Request.Headers["X-Goog-Api-Key"]))
            {
                return Results.Json(new { error = new { code = 403, message = "API key missing" } }, statusCode: 403);
            }

            string q = ctx.Request.Query["q"].ToString();
            string? pageToken = ctx.Request.Query["pageToken"];

            if (q.Contains("drive-folder-paginated-12345", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(pageToken))
                {
                    return Results.Json(new
                    {
                        nextPageToken = "page-2",
                        files = new object[]
                        {
                            new { id = "drive-file-valid-png-12345", name = "01-side.png", mimeType = "image/png", size = ValidMediumPngBytes.Length.ToString(), trashed = false, capabilities = new { canDownload = true } },
                            new { id = "drive-doc-ignored-12345", name = "spec-sheet.pdf", mimeType = "application/pdf", size = "5000", trashed = false, capabilities = new { canDownload = true } },
                            new { id = "drive-subfolder-ignored", name = "nested-folder", mimeType = "application/vnd.google-apps.folder", size = "0", trashed = false },
                            new { id = "drive-file-corrupted-12345", name = "02-corrupted.jpg", mimeType = "image/jpeg", size = CorruptedJpegBytes.Length.ToString(), trashed = false, capabilities = new { canDownload = true } }
                        }
                    });
                }

                return Results.Json(new
                {
                    nextPageToken = (string?)null,
                    files = new object[]
                    {
                        new { id = "drive-file-valid-jpg-12345", name = "03-front.jpg", mimeType = "image/jpeg", size = ValidLargeJpegBytes.Length.ToString(), trashed = false, capabilities = new { canDownload = true } },
                        new { id = "drive-file-valid-webp-12345", name = "04-rear.webp", mimeType = "image/webp", size = ValidWebPBytes.Length.ToString(), trashed = false, capabilities = new { canDownload = true } }
                    }
                });
            }

            if (q.Contains("drive-folder-large-12345", StringComparison.Ordinal))
            {
                var files = Enumerable.Range(1, 12).Select(i => new
                {
                    id = "drive-file-valid-webp-12345",
                    name = $"img-{i:D2}.webp",
                    mimeType = "image/webp",
                    size = ValidWebPBytes.Length.ToString(),
                    trashed = false,
                    capabilities = new { canDownload = true }
                }).ToArray();

                return Results.Json(new { nextPageToken = (string?)null, files });
            }

            if (q.Contains("drive-folder-mixed-ingress-12345", StringComparison.Ordinal))
            {
                return Results.Json(new
                {
                    nextPageToken = (string?)null,
                    files = new object[]
                    {
                        new { id = "drive-xlsx-file-12345", name = "vehicles.xlsx", mimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", size = "512", trashed = false, capabilities = new { canDownload = true } },
                        new { id = "drive-gsheet-file-12345", name = "inventory-sheet", mimeType = "application/vnd.google-apps.spreadsheet", size = "0", trashed = false, capabilities = new { canDownload = true } },
                        new { id = "drive-file-valid-jpg-12345", name = "hero.jpg", mimeType = "image/jpeg", size = ValidLargeJpegBytes.Length.ToString(), trashed = false, capabilities = new { canDownload = true } },
                        new { id = "drive-csv-ignored-12345", name = "legacy.csv", mimeType = "text/csv", size = "100", trashed = false, capabilities = new { canDownload = true } },
                        new { id = "drive-subfolder-ignored", name = "subfolder", mimeType = "application/vnd.google-apps.folder", size = "0", trashed = false }
                    }
                });
            }

            return Results.Json(new { nextPageToken = (string?)null, files = Array.Empty<object>() });
        });

        // 1c. Mock Python ai-worker POST /map-columns endpoint
        app.MapPost("/map-columns", async (HttpContext ctx) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
            if (!doc.RootElement.TryGetProperty("headers", out var headersElement) ||
                headersElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return Results.BadRequest(new { detail = "headers is required." });
            }

            List<string> headers = headersElement.EnumerateArray()
                .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToList();

            string? Match(params string[] aliases) => headers.FirstOrDefault(h =>
                aliases.Any(a => string.Equals(h, a, StringComparison.OrdinalIgnoreCase)));

            string? make = Match("Make", "Brand", "OEM", "Manufacturer");
            string? model = Match("Model", "Car Name");
            string? variant = Match("Variant", "Trim", "Grade", "Submodel");
            string? year = Match("Year", "Mfg Year", "Model Year");
            string? vin = Match("VinOrStockNumber", "VIN", "Stock Number", "Stock ID", "Chassis");
            string? kmRan = Match("KmRan", "Odometer", "Mileage", "Km Ran");
            string? fuelType = Match("FuelType", "Fuel", "Fuel Type");
            string? transmission = Match("Transmission", "Gearbox");
            string? askingPrice = Match("AskingPrice", "Asking Price", "Price");
            string? description = Match("Description", "Notes", "Summary");

            var claimed = new HashSet<string?>(StringComparer.Ordinal)
            {
                make, model, variant, year, vin, kmRan, fuelType, transmission, askingPrice, description
            };

            List<string> imageUrlColumns = headers.Where(h =>
                !claimed.Contains(h) &&
                (h.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                 h.Contains("photo", StringComparison.OrdinalIgnoreCase) ||
                 h.Contains("gallery", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (string col in imageUrlColumns)
            {
                claimed.Add(col);
            }

            List<string> unmappedHeaders = headers.Where(h => !claimed.Contains(h)).ToList();

            return Results.Json(new
            {
                make,
                model,
                variant,
                year,
                vin_or_stock_number = vin,
                km_ran = kmRan,
                fuel_type = fuelType,
                transmission,
                asking_price = askingPrice,
                description,
                image_url_columns = imageUrlColumns,
                unmapped_headers = unmappedHeaders
            });
        });

        // 1d. Mock Python ai-worker POST /generate-descriptions endpoint
        app.MapPost("/generate-descriptions", async (HttpContext ctx) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
            if (!doc.RootElement.TryGetProperty("vehicles", out var vehiclesElement) ||
                vehiclesElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return Results.BadRequest(new { detail = "vehicles is required." });
            }

            var results = new List<object>();
            foreach (var v in vehiclesElement.EnumerateArray())
            {
                if (v.TryGetProperty("image_urls", out _) || v.TryGetProperty("ImageUrls", out _))
                {
                    return Results.BadRequest(new { detail = "image_urls must not be sent to /generate-descriptions." });
                }

                string candidateId = v.TryGetProperty("candidate_id", out var cid) ? cid.GetString() ?? "" : "";
                string make = v.TryGetProperty("make", out var mk) && mk.ValueKind == System.Text.Json.JsonValueKind.String ? mk.GetString() ?? "" : "Vehicle";
                string model = v.TryGetProperty("model", out var md) && md.ValueKind == System.Text.Json.JsonValueKind.String ? md.GetString() ?? "" : "";
                string existing = v.TryGetProperty("existing_description", out var ed) && ed.ValueKind == System.Text.Json.JsonValueKind.String ? ed.GetString() ?? "" : "";

                if (string.Equals(make, "FailDescMake", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new
                    {
                        candidate_id = candidateId,
                        description = existing,
                        was_generated = false,
                        error = "Simulated description failure"
                    });
                    continue;
                }

                if (existing.Trim().Length >= 40)
                {
                    results.Add(new
                    {
                        candidate_id = candidateId,
                        description = existing.Trim(),
                        was_generated = false,
                        error = (string?)null
                    });
                    continue;
                }

                results.Add(new
                {
                    candidate_id = candidateId,
                    description = $"Verified {make} {model} listing prepared from dealership inventory specs. Ready for showroom review.",
                    was_generated = true,
                    error = (string?)null
                });
            }

            return Results.Json(new { results });
        });

        app.MapGet("/drive/v3/files/{fileId}/export", (string fileId, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(ctx.Request.Headers["X-Goog-Api-Key"]))
            {
                return Results.Json(new { error = new { code = 403, message = "API key missing" } }, statusCode: 403);
            }

            return Results.Bytes(ValidMinimalXlsxBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        });

        app.MapGet("/spreadsheets/d/{sheetId}/export", (string sheetId, HttpContext ctx) =>
        {
            if (string.Equals(sheetId, "public-sheet-valid-12345", StringComparison.Ordinal))
            {
                return Results.Bytes(ValidMinimalXlsxBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
            }

            return Results.StatusCode(404);
        });
        app.MapGet("/fixtures/images/corrupted.jpg", () => Results.Bytes(CorruptedJpegBytes, "image/jpeg"));
        app.MapGet("/fixtures/images/unsupported.gif", () => Results.Bytes(UnsupportedGifBytes, "image/gif"));
        app.MapGet("/fixtures/images/unsupported.bmp", () => Results.Bytes(UnsupportedBmpBytes, "image/bmp"));
        app.MapGet("/fixtures/images/too-small.png", () => Results.Bytes(TooSmallPngBytes, "image/png"));
        app.MapGet("/fixtures/images/decompression-bomb.png", () => Results.Bytes(DecompressionBombPngBytes, "image/png"));
        app.MapGet("/fixtures/images/vector.svg", () => Results.Content(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"300\"><rect width=\"100%\" height=\"100%\" fill=\"red\"/></svg>",
            "image/svg+xml"));
        app.MapGet("/fixtures/images/html-masquerade.jpg", () => Results.Content(
            "<!DOCTYPE html><html><body><h1>Hotlink protection error</h1></body></html>",
            "text/html"));
        app.MapGet("/photo.jpg", () => Results.Content(
            "<!DOCTYPE html><html><head><title>404 Not Found</title></head><body><h1>Page Not Found</h1></body></html>",
            "text/html"));
        app.MapGet("/vehicle", () => Results.Bytes(ValidJpegBytes, "image/jpeg"));
        app.MapGet("/resource", () => Results.Bytes(ValidJpegBytes, "text/html"));
        app.MapGet("/resource-no-ct", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.Body.WriteAsync(ValidJpegBytes, ctx.RequestAborted);
        });
        app.MapGet("/download", (HttpContext ctx) =>
        {
            string? id = ctx.Request.Query["id"];
            if (string.Equals(id, "123", StringComparison.Ordinal))
            {
                return Results.Bytes(ValidJpegBytes, "image/jpeg");
            }

            return Results.Content(
                "<!DOCTYPE html><html><head><meta property=\"og:image\" content=\"/fixtures/images/valid-car.png\" /></head><body><h1>Download</h1></body></html>",
                "text/html");
        });
        app.MapGet("/gallery/123", () => Results.Content(
            "<!DOCTYPE html><html><head><meta property=\"og:image\" content=\"/fixtures/images/valid-car.webp\" /></head><body><h1>Gallery 123</h1></body></html>",
            "text/html"));
        app.MapGet("/image.webp", () => Results.Content(
            "<!DOCTYPE html><html><head><meta property=\"og:image\" content=\"/fixtures/images/valid-car.jpg\" /></head><body><h1>Vehicle Preview</h1></body></html>",
            "text/html"));

        // 2. Redirect endpoints
        app.MapGet("/redirect/chain-start", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            ctx.Response.Headers.Location = "/redirect/chain-mid";
            return Task.CompletedTask;
        });
        app.MapGet("/redirect/chain-mid", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = $"http://supplier.test:{Port}/fixtures/images/valid-car.jpg";
            return Task.CompletedTask;
        });
        app.MapGet("/redirect/to-private", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = "http://169.254.169.254/latest/meta-data/";
            return Task.CompletedTask;
        });
        app.MapGet("/redirect/to-localhost", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = $"http://localhost:{Port}/fixtures/images/valid-car.jpg";
            return Task.CompletedTask;
        });
        app.MapGet("/redirect/loop/{step:int}", (int step, HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = $"/redirect/loop/{step + 1}";
            return Task.CompletedTask;
        });

        // 3. Upstream HTTP status & flaky retry endpoints
        app.MapGet("/status/404", () => Results.StatusCode(StatusCodes.Status404NotFound));
        app.MapGet("/status/401", () => Results.StatusCode(StatusCodes.Status401Unauthorized));
        app.MapGet("/status/403", () => Results.StatusCode(StatusCodes.Status403Forbidden));
        app.MapGet("/status/429-long", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.Response.Headers.RetryAfter = "60";
            return Task.CompletedTask;
        });
        app.MapGet("/status/500", () => Results.StatusCode(StatusCodes.Status500InternalServerError));
        app.MapGet("/flaky/transient-503", (HttpContext ctx) =>
        {
            int count = GetRequestCount("/flaky/transient-503");
            if (count == 1)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            }
            return Results.Bytes(ValidJpegBytes, "image/jpeg").ExecuteAsync(ctx);
        });

        // 4. Streaming limit & timeout endpoints
        app.MapGet("/stream/oversize-no-length", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "image/jpeg";
            byte[] block = new byte[32 * 1024];
            block[0] = 0xFF;
            block[1] = 0xD8;
            block[2] = 0xFF;

            for (int i = 0; i < 64; i++) // 2 MB total (test configures MaxDownloadBytes = 512 KB)
            {
                await ctx.Response.Body.WriteAsync(block, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        app.MapGet("/stream/oversize-misleading-length", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "image/jpeg";
            // Claim a tiny Content-Length or chunked body while sending > cap
            byte[] payload = new byte[800 * 1024]; // 800 KB
            payload[0] = 0xFF;
            payload[1] = 0xD8;
            payload[2] = 0xFF;
            await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
        });

        app.MapGet("/stream/oversize-non-image", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/pdf";
            byte[] block = new byte[32 * 1024];
            Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(block, 0);

            for (int i = 0; i < 64; i++) // 2 MB total (> 512 KB cap; prefix check aborts before hitting size cap)
            {
                await ctx.Response.Body.WriteAsync(block, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        app.MapGet("/stream/oversize-gif", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "image/gif";
            byte[] block = new byte[32 * 1024];
            Encoding.ASCII.GetBytes("GIF89a").CopyTo(block, 0);

            for (int i = 0; i < 64; i++) // 2 MB total (> 512 KB cap; prefix check rejects GIF before hitting size cap)
            {
                await ctx.Response.Body.WriteAsync(block, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        app.MapGet("/stream/oversize-html", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/html";
            byte[] block = new byte[32 * 1024];
            Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body><p>").CopyTo(block, 0);

            for (int i = 0; i < 64; i++) // 2 MB total HTML
            {
                await ctx.Response.Body.WriteAsync(block, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        app.MapGet("/slow/timeout", async (HttpContext ctx) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
            await Results.Bytes(ValidJpegBytes, "image/jpeg").ExecuteAsync(ctx);
        });

        // 5. HTML fixture endpoints
        string htmlDir = ResolveFixturesHtmlDir();
        app.MapGet("/fixtures/html/{name}", async (string name, HttpContext ctx) =>
        {
            if (string.Equals(name, "candidate-returns-oversize-html.html", StringComparison.OrdinalIgnoreCase))
            {
                string candidateHtml = """
                    <!DOCTYPE html>
                    <html>
                    <head><meta property="og:image" content="/stream/oversize-html" /></head>
                    <body><img src="/fixtures/images/valid-car.jpg" width="640" height="400" alt="Vehicle" /></body>
                    </html>
                    """;
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(candidateHtml);
                return;
            }

            if (string.Equals(name, "charset-iso.html", StringComparison.OrdinalIgnoreCase))
            {
                string isoHtml = $"<html><head><meta charset=\"iso-8859-1\"></head><body><h1>Citroën</h1><img src=\"/fixtures/images/valid-car.jpg\" width=\"640\" height=\"400\" alt=\"Citroën Coupé\"/></body></html>";
                byte[] isoBytes = Encoding.GetEncoding("iso-8859-1").GetBytes(isoHtml);
                ctx.Response.ContentType = "text/html; charset=iso-8859-1";
                await ctx.Response.Body.WriteAsync(isoBytes);
                return;
            }

            string filePath = Path.Combine(htmlDir, name);
            if (!File.Exists(filePath))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string html = await File.ReadAllTextAsync(filePath);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(html);
        });

        await app.StartAsync();
        _app = app;

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        BaseUri = new Uri(addresses.First());
    }

    private async Task GenerateFixtureBytesAsync()
    {
        ValidJpegBytes = await CreateImageBytesAsync(640, 400, "jpeg");
        ValidLargeJpegBytes = await CreateImageBytesAsync(1280, 800, "jpeg");
        ValidMediumPngBytes = await CreateImageBytesAsync(800, 500, "png");
        ValidPngBytes = await CreateImageBytesAsync(640, 400, "png");
        ValidWebPBytes = await CreateImageBytesAsync(640, 400, "webp");
        using (var zipMs = new MemoryStream())
        {
            using (var archive = new System.IO.Compression.ZipArchive(zipMs, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("[Content_Types].xml");
                await using var entryStream = entry.Open();
                await using var writer = new StreamWriter(entryStream);
                await writer.WriteAsync("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
            }
            ValidMinimalXlsxBytes = zipMs.ToArray();
        }
        CorruptedJpegBytes = ValidJpegBytes[..(ValidJpegBytes.Length / 2)];
        UnsupportedGifBytes = await CreateImageBytesAsync(300, 200, "gif");
        UnsupportedBmpBytes = await CreateImageBytesAsync(300, 200, "bmp");
        TooSmallPngBytes = await CreateImageBytesAsync(60, 60, "png");

        byte[] baseBomb = (byte[])ValidPngBytes.Clone();
        baseBomb[16] = 0x00;
        baseBomb[17] = 0x00;
        baseBomb[18] = 0x3A;
        baseBomb[19] = 0x98; // 15000
        baseBomb[20] = 0x00;
        baseBomb[21] = 0x00;
        baseBomb[22] = 0x3A;
        baseBomb[23] = 0x98; // 15000
        DecompressionBombPngBytes = baseBomb;

    }

    private static async Task<byte[]> CreateImageBytesAsync(int width, int height, string format)
    {
        using var image = new Image<Rgba32>(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image[x, y] = new Rgba32((byte)((x * 5) % 256), (byte)((y * 9) % 256), 180, 255);
            }
        }

        using var ms = new MemoryStream();
        switch (format)
        {
            case "jpeg":
                await image.SaveAsJpegAsync(ms);
                break;
            case "png":
                await image.SaveAsPngAsync(ms);
                break;
            case "webp":
                await image.SaveAsWebpAsync(ms);
                break;
            case "gif":
                await image.SaveAsGifAsync(ms);
                break;
            case "bmp":
                await image.SaveAsBmpAsync(ms);
                break;
        }
        return ms.ToArray();
    }

    private static string ResolveFixturesHtmlDir() => Path.Combine(ResolveFixturesRootDir(), "Html");

    private static string ResolveFixturesRootDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VehicleImage.IntegrationTests.csproj")))
        {
            dir = dir.Parent;
        }
        string projectRoot = dir?.FullName ?? AppContext.BaseDirectory;
        return Path.Combine(projectRoot, "Fixtures");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
