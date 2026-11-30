using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using Microsoft.AspNetCore.DataProtection;

namespace CrptWorkbench.Web;

public sealed class CompositionDownloads(IDataProtectionProvider provider)
{
    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector("composition-comparison-download-v1").ToTimeLimitedDataProtector();

    public string Url(ComparisonScope scope, Guid id)
    {
        var ticket = _protector.Protect(JsonSerializer.Serialize(new Download(scope, id)), TimeSpan.FromHours(24));
        return "/composition-comparison-download?ticket=" + Uri.EscapeDataString(ticket);
    }

    private CompositionReport? Open(CompositionJobs jobs, string ticket)
    {
        try
        {
            var data = JsonSerializer.Deserialize<Download>(_protector.Unprotect(ticket));
            return data is null ? null : jobs.Read(data.Scope, data.Id);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or ArgumentException) { return null; }
    }

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/composition-comparison-download", (string ticket, CompositionDownloads downloads,
            CompositionJobs jobs, CancellationToken ct) =>
        {
            var report = downloads.Open(jobs, ticket);
            return report is null ? Results.NotFound() : Results.Stream(output => WriteAsync(report, output, ct),
                "text/csv; charset=utf-8", "composition-comparison.csv");
        });
    }

    internal static async Task WriteAsync(CompositionReport report, Stream output, CancellationToken ct)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(true), leaveOpen: true);
        await writer.WriteLineAsync("Входной код,Код строки,Результат,Код TraceX,Родитель TraceX,Код ЧЗ,Родитель ЧЗ,Примечание".AsMemory(), ct);
        foreach (var root in report.Roots)
        {
            foreach (var row in root.Rows)
            {
                string?[] fields = [root.Input, row.Code, CompositionComparison.Label(row.Status), row.TraceCode,
                    row.TraceParent, row.TrueApiCode, row.TrueApiParent, row.Diagnostic];
                await writer.WriteLineAsync(string.Join(',', fields.Select(Field)).AsMemory(), ct);
            }
        }
    }

    private static string Field(string? text)
    {
        text ??= "";
        var visible = text.AsSpan().TrimStart();
        if (!visible.IsEmpty && "=+-@".Contains(visible[0])) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private sealed record Download(ComparisonScope Scope, Guid Id);
}
