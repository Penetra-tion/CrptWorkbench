using System.IO.Compression;
using Xunit;
using CrptWorkbench.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrptWorkbench.Tests;

public sealed class LogRetentionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "workbench-retention-" + Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Today = new(2026, 11, 28);
    private LogRetentionMaintenance Maintenance() => new(new ConfigurationBuilder().Build(), root, NullLogger<LogRetentionMaintenance>.Instance);
    private string Log(string kind, int age, string suffix = "", string content = "event")
    {
        var path = Path.Combine(root, "logs", kind, $"{kind}-{Today.AddDays(-age):yyyyMMdd}{suffix}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void BoundariesUseLogDateAndKeepKindsAndRollsSeparate()
    {
        var recent = Log("server", 6);
        var old = Log("server", 7);
        var roll = Log("server", 7, "_001", "rolled");
        Log("client", 7);
        var expired = Log("server", 30);
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(recent));
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(roll));
        Assert.False(File.Exists(expired));
        var archives = Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories);
        Assert.Equal(2, archives.Length);
        using var archive = ZipFile.OpenRead(archives.Single(p => p.Contains("server")));
        Assert.Equal(2, archive.Entries.Count(e => e.Name.EndsWith(".log")));
        Assert.Contains(archive.Entries, e => e.Name.EndsWith("_001.log"));
    }

    [Fact]
    public void RestartMergesLateRollAndExpiresArchiveByOriginalDate()
    {
        Log("server", 7);
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Log("server", 7, "_001", "late");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        var zip = Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories).Single();
        using (var archive = ZipFile.OpenRead(zip)) Assert.Equal(2, archive.Entries.Count(e => e.Name.EndsWith(".log")));
        Maintenance().Run(Today.AddDays(23), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(zip));
    }

    [Fact]
    public void CorruptArchiveAndLockedSourceArePreservedForRetry()
    {
        var log = Log("server", 7);
        using (var locked = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(log));
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        var zip = Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories).Single();
        File.WriteAllText(zip, "corrupt");
        var late = Log("server", 7, "_001");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(late));
        Assert.Equal("corrupt", File.ReadAllText(zip));
    }

    [Fact]
    public void UnrelatedFilesAndFutureDatesAreUntouched()
    {
        var future = Log("server", -1);
        var unrelated = Path.Combine(Path.GetDirectoryName(future)!, "operator.txt");
        File.WriteAllText(unrelated, "keep");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(future));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void StaleTemporaryArchiveIsRecreatedAndPublishedOriginalsAreIdempotent()
    {
        var source = Log("server", 7, content: "original");
        File.WriteAllText(Path.ChangeExtension(source, ".zip.tmp"), "interrupted write");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        var zip = Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories).Single();
        // Simulate a restart after publishing but before unlinking source logs.
        Log("server", 7, content: "original");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(zip + ".tmp"));
        using var archive = ZipFile.OpenRead(zip);
        var entry = Assert.Single(archive.Entries, e => e.Name.EndsWith(".log"));
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("original", reader.ReadToEnd());
    }

    [Fact]
    public void ArchiveContentTamperingAndConflictingOriginalNeverDiscardSources()
    {
        var source = Log("server", 7, content: "original");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        var zip = Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories).Single();
        Log("server", 7, content: "changed");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(source));
        File.Delete(source);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            var entry = archive.Entries.Single(e => e.Name.EndsWith(".log"));
            var name = entry.FullName;
            entry.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write("tampered");
        }
        var late = Log("server", 7, "_001");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(late));
    }

    [Fact]
    public void ManyDailyRollsAreRetainedAndArchivedWithoutCountLimit()
    {
        for (var i = 0; i < 40; i++) Log("server", 7, $"_{i:000}", $"event-{i}");
        Maintenance().Run(Today, TestContext.Current.CancellationToken);
        using var archive = ZipFile.OpenRead(Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories).Single());
        Assert.Equal(40, archive.Entries.Count(e => e.Name.EndsWith(".log")));
    }

    [Fact]
    public void ConfiguredSerilogSinkDoesNotPruneRollsBeforeMaintenance()
    {
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "logging-appsettings.json")).Build();
        foreach (var setting in configuration.AsEnumerable().Where(p => p.Key.EndsWith(":fileSizeLimitBytes")).ToArray())
            configuration[setting.Key] = "256";
        using (var logger = WorkbenchLogging.CreateLogger(configuration, root))
            for (var i = 0; i < 40; i++)
                logger.ForContext("SourceContext", "CrptWorkbench.Tests").Information("Retention marker {Action}", new string('x', 512));
        Assert.True(Directory.GetFiles(Path.Combine(root, "logs", "server"), "*.log").Length > 31);
    }

    [Fact]
    public void CancellationLeavesOriginalsAvailable()
    {
        var source = Log("server", 7);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => Maintenance().Run(Today, cancellation.Token));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void ConfiguredSinkPathAndCustomBoundariesAreHonored()
    {
        var directory = Path.Combine(root, "custom");
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, $"server-{Today.AddDays(-2):yyyyMMdd}.log");
        File.WriteAllText(source, "custom");
        var untouched = Log("server", 7);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:WriteTo:0:Args:path"] = "custom/server-.log",
            ["WorkbenchLogging:Retention:PlainDays"] = "2",
            ["WorkbenchLogging:Retention:TotalDays"] = "10"
        }).Build();
        new LogRetentionMaintenance(configuration, root, NullLogger<LogRetentionMaintenance>.Instance).Run(Today, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(untouched));
        Assert.Single(Directory.GetFiles(directory, "*.zip"));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
