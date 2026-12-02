using System.IO.Compression;
using System.Text.Json;

namespace RadioArchive;

internal static class PagesExport
{
    private const long AudioBudget = 800_000_000;

    internal static int Write(ArchiveOptions options, string destination, ReviewEntry[] review)
    {
        var root = RecordingFiles.OpenRoot(options.RecordingDirectory);
        var output = Path.GetFullPath(destination);
        if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(options.RecordingDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a .zip output outside the recording directory.");

        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var published = new List<Recording>();
        long bytes = 0;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "index.html", "style.css", "archive.js" })
                    zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, "wwwroot", name), name);
                foreach (var entry in review.OrderByDescending(item => item.Recording.Started)
                    .ThenBy(item => item.Recording.Id, StringComparer.Ordinal))
                {
                    var item = entry.Recording;
                    if (item.Format != "mp3" || !Catalog.IsApproved(options, item.Version))
                        continue;
                    using var audio = RecordingFiles.Open(options, root, entry.Relative, out var actual);
                    if (actual.Token != item.Version)
                        continue;
                    if (actual.Bytes > AudioBudget)
                    {
                        Console.Error.WriteLine($"Skipping oversized MP3: {entry.Relative}");
                        continue;
                    }
                    if (actual.Bytes > AudioBudget - bytes)
                        break;

                    using (var target = zip.CreateEntry($"audio/{actual.Token}.mp3", CompressionLevel.NoCompression).Open())
                        audio.CopyTo(target);
                    published.Add(item);
                    bytes += actual.Bytes;
                }
                if (published.Any(item => !Catalog.IsApproved(options, item.Version)))
                    throw new IOException("An approval changed during export. Export again.");

                using var catalog = zip.CreateEntry("catalog.json").Open();
                JsonSerializer.Serialize(catalog, new { version = 1, items = published }, ArchiveOptions.Json);
            }
            File.Move(temporary, output);
        }
        finally
        {
            File.Delete(temporary);
        }
        Console.WriteLine($"Exported {published.Count} recordings ({bytes:N0} audio bytes).");
        return 0;
    }
}
