using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioArchive;

internal sealed record Recording(string Id, string Title, string? Station, string? Show, string Date, string Started,
    string Format, long Bytes, double Seconds, string Version);

internal sealed record ReviewEntry(Recording Recording, string Relative, bool Approved);
internal sealed record LibrarySnapshot(bool Available, IReadOnlyDictionary<string, ReviewEntry> Entries);

[SupportedOSPlatform("windows")]
internal sealed partial class Catalog(ArchiveOptions options, ILogger<Catalog> logger) : BackgroundService
{
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device
    };
    private Dictionary<string, Observation> previous = [];
    private Dictionary<string, Recording?> metadata = [];
    private LibrarySnapshot published = new(false, new Dictionary<string, ReviewEntry>());
    private string? savedReview;
    internal LibrarySnapshot Published => Volatile.Read(ref published);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.ScanSeconds));
        do
        {
            Refresh(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Refresh(CancellationToken stoppingToken)
    {
        Dictionary<string, ReviewEntry> review = [];
        Dictionary<string, Observation> current = [];
        Dictionary<string, Recording?> nextMetadata = [];
        bool rootAvailable = false;
        try
        {
            var root = RecordingFiles.OpenRoot(options.RecordingDirectory);
            foreach (var path in Directory.EnumerateFiles(options.RecordingDirectory, "*", ScanOptions))
            {
                stoppingToken.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension is not (".mp3" or ".aac"))
                    continue;
                var relative = Path.GetRelativePath(options.RecordingDirectory, path);
                try
                {
                    using var stream = RecordingFiles.Open(options, root, relative, out var version);
                    var now = DateTimeOffset.UtcNow;
                    if (version.Bytes <= 0 || !current.TryAdd(version.Id, Observe(version, now)))
                        continue;
                    var observation = current[version.Id];
                    var quiet = TimeSpan.FromMinutes(options.QuietMinutes);
                    if (!observation.SeenBefore || now - version.Modified < quiet ||
                        (observation.Changed is { } changed && now - changed < quiet))
                        continue;
                    var cached = metadata.TryGetValue(version.Token, out var parsed) ? parsed :
                        ReadRecording(stream, relative, extension, version);
                    nextMetadata[version.Token] = cached;
                    if (cached is not null)
                        review.Add(version.Id, new ReviewEntry(cached, relative, IsApproved(options, version.Token)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked, removed, or inaccessible candidates stay out of both lists.
                }
            }
            rootAvailable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            review.Clear();
            current.Clear();
            nextMetadata.Clear();
            if (published.Available || savedReview is null)
                logger.LogWarning("Recording directory unavailable: {Reason}", ex.Message);
        }

        try
        {
            var json = JsonSerializer.Serialize(review.Values, ArchiveOptions.Json);
            if (json != savedReview)
            {
                WriteAtomic(Path.Combine(options.StateDirectory, "review.json"), json);
                savedReview = json;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot update the local review list: {Reason}", ex.Message);
        }
        if (rootAvailable && !published.Available)
            logger.LogInformation("Recording directory available.");
        Volatile.Write(ref published, new LibrarySnapshot(rootAvailable, review.Values.Where(x => x.Approved)
            .ToDictionary(x => x.Recording.Id, StringComparer.Ordinal)));
        previous = current;
        metadata = nextMetadata;
    }

    private Observation Observe(FileVersion version, DateTimeOffset now)
    {
        if (!previous.TryGetValue(version.Id, out var last))
            return new Observation(version.Token, null, false);
        return last.Token == version.Token
            ? last with { SeenBefore = true }
            : new Observation(version.Token, now, false);
    }

    private Recording? ReadRecording(Stream stream, string relative, string extension, FileVersion version)
    {
        try
        {
            using var tags = TagLib.File.Create(new ReadOnlyMedia(relative, stream));
            var seconds = tags.Properties.Duration.TotalSeconds;
            if (seconds <= 0)
                return null;
            var filename = Path.GetFileNameWithoutExtension(relative);
            var timestamp = FilenamePattern().Match(filename);
            var local = version.Modified.LocalDateTime;
            if (timestamp.Success && DateTime.TryParseExact(timestamp.Groups["time"].Value,
                "yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var started))
                local = started;
            var folders = relative.Split(Path.DirectorySeparatorChar);
            var station = Text(timestamp.Success ? timestamp.Groups["station"].Value : null)
                ?? (folders.Length >= 3 ? Text(folders[^3]) : null);
            var show = options.Shows.FirstOrDefault(rule =>
                string.Equals(station, rule.Station, StringComparison.OrdinalIgnoreCase) && InShow(rule, local))?.Show
                ?? (folders.Length >= 3 ? Text(folders[^2]) : null);
            var title = Text(tags.Tag.Title) ?? Text(show) ?? station ?? filename;
            return new Recording(version.Id, title, station, show, local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                local.ToString("s", CultureInfo.InvariantCulture), extension[1..], version.Bytes,
                Math.Round(seconds, 3), version.Token);
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or
            ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static bool InShow(ShowRule rule, DateTime local)
    {
        var time = TimeOnly.FromDateTime(local);
        return rule.Start < rule.End
            ? local.DayOfWeek == rule.Day && time >= rule.Start && time < rule.End
            : (local.DayOfWeek == rule.Day && time >= rule.Start) ||
              (local.AddDays(-1).DayOfWeek == rule.Day && time < rule.End);
    }

    private static string? Text(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed[..Math.Min(trimmed.Length, 256)];
    }

    internal static bool IsApproved(ArchiveOptions options, string version) =>
        File.Exists(Path.Combine(options.StateDirectory, "approved", version));

    internal static void WriteAtomic(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    [GeneratedRegex(@"^(?:##\.)?(?<station>.+)_(?<time>\d{4}-\d{2}-\d{2}_\d{6})$")]
    private static partial Regex FilenamePattern();

    private sealed record Observation(string Token, DateTimeOffset? Changed, bool SeenBefore);

    private sealed class ReadOnlyMedia(string name, Stream stream) : TagLib.File.IFileAbstraction
    {
        public string Name { get; } = name;
        public Stream ReadStream
        {
            get
            {
                stream.Position = 0;
                return stream;
            }
        }
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) { }
    }
}
