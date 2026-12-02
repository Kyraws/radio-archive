using System.Text.Json;

namespace RadioArchive;

internal sealed record ShowRule(string Station, DayOfWeek Day, TimeOnly Start, TimeOnly End, string Show);

internal sealed class ArchiveOptions
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public required string RecordingDirectory { get; set; }
    public int Port { get; init; } = 8787;
    public int ScanSeconds { get; init; } = 30;
    public double QuietMinutes { get; init; } = 15;
    public int MaxStreams { get; init; } = 16;
    public string? PublicHostname { get; init; }
    public ShowRule[] Shows { get; init; } = [];
    internal string StateDirectory { get; private set; } = "";

    internal static ArchiveOptions Load(string path)
    {
        var options = JsonSerializer.Deserialize<ArchiveOptions>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Config must be a JSON object.");
        if (string.IsNullOrWhiteSpace(options.RecordingDirectory) ||
            !Path.IsPathFullyQualified(options.RecordingDirectory))
            throw new InvalidDataException("Set recordingDirectory to an absolute Windows folder path.");
        options.RecordingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RecordingDirectory));
        if (options.RecordingDirectory.StartsWith(@"\\", StringComparison.Ordinal) ||
            options.RecordingDirectory == Path.GetPathRoot(options.RecordingDirectory))
            throw new InvalidDataException("Use a folder on a local drive.");
        if (options.Port is < 1024 or > 65535 || options.ScanSeconds is < 1 or > 3600 ||
            options.QuietMinutes is < 0 or > 1440 || options.MaxStreams is < 1 or > 256)
            throw new InvalidDataException("Check port, scanSeconds, quietMinutes and maxStreams.");
        if (options.PublicHostname is { } host && Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new InvalidDataException("publicHostname must be a DNS hostname.");
        if (options.Shows is null || options.Shows.Any(rule => rule is null ||
            string.IsNullOrWhiteSpace(rule.Station) || string.IsNullOrWhiteSpace(rule.Show) ||
            !Enum.IsDefined(rule.Day) || rule.Start == rule.End))
            throw new InvalidDataException("Each show needs a station, day, distinct start/end times, and a name.");
        options.StateDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "state");
        if ((options.StateDirectory + Path.DirectorySeparatorChar).StartsWith(
            options.RecordingDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Keep the config and its state directory outside the recording directory.");
        return options;
    }
}
