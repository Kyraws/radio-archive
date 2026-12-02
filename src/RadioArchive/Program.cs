using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using RadioArchive;

if (args is not [("serve" or "review" or "approve" or "revoke" or "export"), _, ..] ||
    (args[0] is "approve" or "revoke" or "export" ? args.Length != 3 : args.Length != 2))
{
    Console.Error.WriteLine("Usage: RadioArchive serve|review <config.json>, approve|revoke <config.json> <version>, or export <config.json> <snapshot.zip>");
    return 2;
}

try
{
    var options = ArchiveOptions.Load(args[1]);
    Directory.CreateDirectory(options.StateDirectory);
    if (args[0] == "export")
        return PagesExport.Write(options, args[2], ReadReview(options));
    if (args[0] != "serve")
        return ReviewCommand(options, args[0], args.ElementAtOrDefault(2));
    await Serve(options);
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int ReviewCommand(ArchiveOptions options, string command, string? version)
{
    var approvalDirectory = Path.Combine(options.StateDirectory, "approved");
    if (command != "review" && (version is null || version.Length != 64 ||
        version.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
        throw new ArgumentException("Supply the exact version shown by review.");
    if (command == "revoke")
    {
        File.Delete(Path.Combine(approvalDirectory, version!));
        Console.WriteLine("Approval revoked.");
        return 0;
    }

    var items = ReadReview(options);
    if (command == "review")
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (items.Length == 0)
            Console.WriteLine("No playable recording versions are ready for review.");
        foreach (var item in items.OrderByDescending(item => item.Recording.Date))
        {
            var status = Catalog.IsApproved(options, item.Recording.Version) ? "approved" : "pending";
            Console.WriteLine($"{status}  {item.Recording.Version}  {item.Recording.Date}  {item.Relative}");
        }
        return 0;
    }
    var candidate = items.SingleOrDefault(item => item.Recording.Version == version)
        ?? throw new IOException("That version is no longer ready for approval.");
    var root = RecordingFiles.OpenRoot(options.RecordingDirectory);
    using var file = RecordingFiles.Open(options, root, candidate.Relative, out var actual);
    if (actual.Token != version || DateTimeOffset.UtcNow - actual.Modified < TimeSpan.FromMinutes(options.QuietMinutes))
        throw new IOException("The recording changed. Wait for a new review entry.");
    Directory.CreateDirectory(approvalDirectory);
    Catalog.WriteAtomic(Path.Combine(approvalDirectory, version!), "");
    Console.WriteLine("Recording version approved. The library will update on the next scan.");
    return 0;
}

static ReviewEntry[] ReadReview(ArchiveOptions options)
{
    var snapshot = Path.Combine(options.StateDirectory, "review.json");
    if (!File.Exists(snapshot))
        throw new IOException("Start the server and allow it to scan the recording directory first.");
    using var stream = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    return JsonSerializer.Deserialize<ReviewEntry[]>(stream, ArchiveOptions.Json) ?? [];
}

static async Task Serve(ArchiveOptions options)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = [],
        ContentRootPath = AppContext.BaseDirectory,
        EnvironmentName = Environments.Production
    });
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.AddServerHeader = false;
        server.Limits.MaxConcurrentConnections = Math.Max(64, options.MaxStreams * 4);
        server.Listen(System.Net.IPAddress.Loopback, options.Port);
    });
    builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
    builder.Logging.AddProvider(new ArchiveLog(options.StateDirectory));
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton<Catalog>();
    builder.Services.AddHostedService(services => services.GetRequiredService<Catalog>());
    builder.Services.AddRateLimiter(limits =>
    {
        limits.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limits.AddConcurrencyLimiter("audio", limit =>
        {
            limit.PermitLimit = options.MaxStreams;
            limit.QueueLimit = 0;
        });
        limits.AddFixedWindowLimiter("catalog", limit =>
        {
            limit.PermitLimit = 120;
            limit.Window = TimeSpan.FromSeconds(1);
            limit.QueueLimit = 0;
        });
    });
    var app = builder.Build();
    app.Use(async (http, next) =>
    {
        var host = http.Request.Host.Host;
        if (host is not ("127.0.0.1" or "localhost"))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        await next();
    });
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.UseRateLimiter();
    app.MapGet("/api/library", Library).RequireRateLimiting("catalog");
    app.MapMethods("/api/audio/{id}/{version}", ["GET", "HEAD"], Audio).RequireRateLimiting("audio");
    app.MapMethods("/api/download/{id}/{version}", ["GET", "HEAD"], Download).RequireRateLimiting("audio");
    await app.RunAsync();
}

static IResult Library(HttpContext http, Catalog catalog, string? q, string? station, string? show,
    string? from, string? to, string? sort, int? page)
{
    const int pageSize = 40;
    if (q?.Length > 256 || station?.Length > 256 || show?.Length > 256 ||
        (from is not null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", out _)) ||
        (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", out _)))
        return Results.BadRequest();

    var snapshot = catalog.Snapshot;
    var recordings = snapshot.Entries.Values.Where(entry => entry.Approved).Select(entry => entry.Recording).ToArray();
    var filtered = recordings.Where(item =>
        (string.IsNullOrWhiteSpace(q) || Matches(item.Title, q) || Matches(item.Station, q) || Matches(item.Show, q)) &&
        (station is null || string.Equals(item.Station, station, StringComparison.OrdinalIgnoreCase)) &&
        (show is null || string.Equals(item.Show, show, StringComparison.OrdinalIgnoreCase)) &&
        (from is null || string.CompareOrdinal(item.Date, from) >= 0) &&
        (to is null || string.CompareOrdinal(item.Date, to) <= 0));
    var ordered = sort switch
    {
        "oldest" => filtered.OrderBy(item => item.Started),
        "title" => filtered.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase),
        _ => filtered.OrderByDescending(item => item.Started)
    };
    var rows = ordered.ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
    var pages = Math.Max(1, (rows.Length + pageSize - 1) / pageSize);
    var currentPage = Math.Clamp(page ?? 1, 1, pages);
    http.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new
    {
        available = snapshot.Available,
        items = rows.Skip((currentPage - 1) * pageSize).Take(pageSize),
        pending = snapshot.Entries.Values.Where(entry => !entry.Approved).Select(entry => entry.Recording)
            .OrderByDescending(item => item.Started).ThenBy(item => item.Id, StringComparer.Ordinal),
        stations = Facets(recordings.Select(item => item.Station)),
        shows = Facets(recordings.Select(item => item.Show)),
        total = rows.Length,
        page = currentPage,
        pages
    });
}

static string[] Facets(IEnumerable<string?> labels) => labels.OfType<string>()
    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

static bool Matches(string? text, string query) => text is not null &&
    System.Globalization.CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, query.Trim(),
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;

static IResult Audio(HttpContext http, ArchiveOptions options, Catalog catalog, string id, string version) =>
    SendRecording(http, options, catalog, id, version, false);

static IResult Download(HttpContext http, ArchiveOptions options, Catalog catalog, string id, string version) =>
    SendRecording(http, options, catalog, id, version, true);

static IResult SendRecording(HttpContext http, ArchiveOptions options, Catalog catalog, string id, string version, bool download)
{
    if (!catalog.Snapshot.Entries.TryGetValue(id, out var entry) || !entry.Approved || entry.Recording.Version != version ||
        !Catalog.IsApproved(options, version))
        return Results.NotFound();
    try
    {
        var root = RecordingFiles.OpenRoot(options.RecordingDirectory);
        var stream = RecordingFiles.Open(options, root, entry.Relative, out var actual);
        if (actual.Token != version)
        {
            stream.Dispose();
            return Results.NotFound();
        }
        http.Response.Headers.CacheControl = "no-store";
        return Results.File(stream, entry.Recording.Format == "mp3" ? "audio/mpeg" : "audio/aac",
            download ? Path.GetFileName(entry.Relative) : null, actual.Modified,
            new EntityTagHeaderValue("\"" + version + "\""), enableRangeProcessing: true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.NotFound();
    }
}
