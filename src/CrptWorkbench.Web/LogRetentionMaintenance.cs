using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrptWorkbench.Web;

/// <summary>Owns only daily server/client log names in the configured sink directories.</summary>
public sealed class LogRetentionMaintenance(IConfiguration configuration, string dataDirectory, ILogger<LogRetentionMaintenance> logger)
{
    private const string ManifestName = ".workbench-log-manifest.json";
    private readonly object gate = new();
    private readonly int plainDays = configuration.GetValue("WorkbenchLogging:Retention:PlainDays", 7);
    private readonly int totalDays = configuration.GetValue("WorkbenchLogging:Retention:TotalDays", 30);
    private readonly string[] configuredPaths = SinkPaths(configuration, dataDirectory);

    public void Run(DateOnly today, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (plainDays < 1 || totalDays <= plainDays)
            {
                logger.LogWarning("Invalid log retention settings; maintenance skipped");
                return;
            }
            foreach (var path in configuredPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryMaintain(path, today, plainDays, totalDays, cancellationToken);
            }
        }
    }

    private static string[] SinkPaths(IConfiguration configuration, string dataDirectory)
    {
        // Match Serilog: paths and rotation settings are fixed until the next process start.
        var paths = configuration.GetSection("Serilog").AsEnumerable()
            .Where(p => p.Key.EndsWith(":path", StringComparison.OrdinalIgnoreCase) && p.Value is not null)
            .Select(p => WorkbenchLogging.ResolvePath(p.Value!, dataDirectory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return paths.Length > 0 ? paths : [Path.Combine(dataDirectory, "logs", "server", "server-.log"), Path.Combine(dataDirectory, "logs", "client", "client-.log")];
    }

    private void TryMaintain(string sinkPath, DateOnly today, int plainDays, int totalDays, CancellationToken token)
    {
        var prefix = Path.GetFileNameWithoutExtension(sinkPath);
        if (prefix is not ("server-" or "client-") || Path.GetExtension(sinkPath) != ".log") return;
        var directory = Path.GetDirectoryName(sinkPath)!;
        if (!Directory.Exists(directory) || HasLink(directory)) return;
        var pattern = new Regex("^" + Regex.Escape(prefix) + @"(?<date>\d{8})(?:(?:_\d{3,})?\.log|\.zip(?:\.tmp)?)$", RegexOptions.CultureInvariant);
        try
        {
            var files = Directory.EnumerateFiles(directory).Where(p => !HasLink(p))
                .Select(p => (Path: p, Match: pattern.Match(Path.GetFileName(p))))
                .Where(p => p.Match.Success)
                .Select(p => (p.Path, Date: ParseDate(p.Match.Groups["date"].Value)))
                .Where(p => p.Date.HasValue).ToArray();
            foreach (var group in files.GroupBy(p => p.Date!.Value))
            {
                token.ThrowIfCancellationRequested();
                var age = today.DayNumber - group.Key.DayNumber;
                if (age < plainDays) continue;
                try
                {
                    if (age >= totalDays)
                    {
                        foreach (var file in group) DeleteClosed(file.Path);
                        continue;
                    }
                    var zipPath = Path.Combine(directory, $"{prefix}{group.Key:yyyyMMdd}.zip");
                    var sources = group.Where(p => p.Path.EndsWith(".log", StringComparison.Ordinal)).Select(p => p.Path).ToArray();
                    if (sources.Length > 0) Archive(sources, zipPath, prefix, group.Key, token);
                    else if (File.Exists(zipPath + ".tmp")) DeleteClosed(zipPath + ".tmp");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    // No paths or content enter logs; keep properties in the safe logger's allowlist.
                    logger.LogWarning("Log retention postponed: {ExceptionType}", exception.GetType().Name);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Log retention directory unavailable: {ExceptionType}", exception.GetType().Name);
        }
    }

    private static DateOnly? ParseDate(string value) => DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static bool HasLink(string path)
    {
        for (var current = new FileInfo(Path.GetFullPath(path)) as FileSystemInfo; current is not null; current = Directory.GetParent(current.FullName))
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static void DeleteClosed(string path)
    {
        if (HasLink(path)) return;
        // Sharing delete permits our own unlink while excluding an active Serilog writer.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
        File.Delete(path);
    }

    private static void Archive(string[] sources, string zipPath, string prefix, DateOnly date, CancellationToken token)
    {
        var opened = new Dictionary<string, FileStream>(StringComparer.Ordinal);
        var temporary = zipPath + ".tmp";
        try
        {
            foreach (var path in sources)
            {
                token.ThrowIfCancellationRequested();
                if (HasLink(path)) throw new IOException("Linked source");
                opened.Add(Path.GetFileName(path), new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete));
            }
            if (File.Exists(temporary)) DeleteClosed(temporary);
            if (File.Exists(zipPath) && HasLink(zipPath)) throw new IOException("Linked archive");
            var manifest = new Dictionary<string, Fingerprint>(StringComparer.Ordinal);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var destination = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    if (File.Exists(zipPath))
                    {
                        using var existing = ZipFile.OpenRead(zipPath);
                        var known = Verify(existing, prefix, date, token);
                        foreach (var entry in existing.Entries.Where(e => e.FullName != ManifestName))
                        {
                            using var input = entry.Open();
                            using var target = destination.CreateEntry(entry.FullName, CompressionLevel.Optimal).Open();
                            Copy(input, target, token);
                            manifest.Add(entry.FullName, known[entry.FullName]);
                        }
                    }
                    foreach (var (name, stream) in opened)
                    {
                        token.ThrowIfCancellationRequested();
                        var fingerprint = Digest(stream, token);
                        if (manifest.TryGetValue(name, out var previous))
                        {
                            if (previous != fingerprint) throw new InvalidDataException("Conflicting source");
                            continue; // Published ZIP with undeleted originals after a crash.
                        }
                        stream.Position = 0;
                        using var target = destination.CreateEntry(name, CompressionLevel.Optimal).Open();
                        Copy(stream, target, token);
                        manifest.Add(name, fingerprint);
                    }
                    using var metadata = destination.CreateEntry(ManifestName).Open();
                    JsonSerializer.Serialize(metadata, manifest);
                }
                output.Flush(true);
            }
            using (var check = ZipFile.OpenRead(temporary)) Verify(check, prefix, date, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, zipPath, true);
            foreach (var stream in opened.Values)
            {
                token.ThrowIfCancellationRequested();
                File.Delete(stream.Name);
            }
        }
        finally
        {
            foreach (var stream in opened.Values) stream.Dispose();
            // A leftover temp is safe: next pass recreates it from the originals and published ZIP.
        }
    }

    private sealed record Fingerprint(long Length, string Sha256);

    private static Dictionary<string, Fingerprint> Verify(ZipArchive archive, string prefix, DateOnly date, CancellationToken token)
    {
        var metadata = archive.GetEntry(ManifestName) ?? throw new InvalidDataException("Missing manifest");
        if (metadata.Length > 16 * 1024 * 1024) throw new InvalidDataException("Oversized manifest");
        using var input = metadata.Open();
        var manifest = JsonSerializer.Deserialize<Dictionary<string, Fingerprint>>(input) ?? throw new InvalidDataException("Missing manifest");
        if (archive.Entries.Count != manifest.Count + 1) throw new InvalidDataException("Unexpected entries");
        var pattern = new Regex("^" + Regex.Escape(prefix + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)) + @"(?:_\d{3,})?\.log$", RegexOptions.CultureInvariant);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries.Where(e => e.FullName != ManifestName))
        {
            token.ThrowIfCancellationRequested();
            if (!pattern.IsMatch(entry.FullName) || !seen.Add(entry.FullName) || !manifest.TryGetValue(entry.FullName, out var expected) || expected is null || entry.Length != expected.Length)
                throw new InvalidDataException("Invalid entry");
            using var stream = entry.Open();
            if (Digest(stream, token) != expected) throw new InvalidDataException("Entry verification failed");
        }
        return manifest;
    }

    private static Fingerprint Digest(Stream source, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long length = 0;
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, count);
            length += count;
        }
        return new(length, Convert.ToHexString(digest.GetHashAndReset()));
    }

    private static void Copy(Stream source, Stream target, CancellationToken token)
    {
        var buffer = new byte[81920];
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            target.Write(buffer, 0, count);
        }
    }
}

public sealed class LogRetentionHostedService(LogRetentionMaintenance maintenance, IConfiguration configuration, ILogger<LogRetentionHostedService> logger) : BackgroundService
{
    private readonly TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("WorkbenchLogging:Retention:MaintenanceIntervalMinutes", 60), 1, 1440));
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // BackgroundService executes entirely on a background thread in .NET 10.
        while (!stoppingToken.IsCancellationRequested)
        {
            try { maintenance.Run(DateOnly.FromDateTime(DateTime.Now), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning("Log retention maintenance failed: {ExceptionType}", exception.GetType().Name); }
            await Task.Delay(interval, stoppingToken);
        }
    }
}
