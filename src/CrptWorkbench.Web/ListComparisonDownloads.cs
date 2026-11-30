using System.Security.Cryptography;
using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using Microsoft.AspNetCore.DataProtection;

namespace CrptWorkbench.Web;

public sealed class ListComparisonDownloads(IDataProtectionProvider provider)
{
    private readonly ITimeLimitedDataProtector _protector = provider.CreateProtector("list-comparison-download-v1").ToTimeLimitedDataProtector();
    public sealed record Ticket(ComparisonScope Scope, Guid Id, ComparisonGroup Group, bool Csv);
    public string Issue(ComparisonScope scope, Guid jobId, ComparisonGroup group, bool csv) => _protector.Protect(JsonSerializer.Serialize(new Ticket(scope, jobId, group, csv)), TimeSpan.FromMinutes(5));
    public Ticket? Read(string ticket)
    {
        try
        {
            var result = JsonSerializer.Deserialize<Ticket>(_protector.Unprotect(ticket));
            return result is not null && result.Scope is not null && result.Id != Guid.Empty && Enum.IsDefined(result.Group) ? result : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or ArgumentException) { return null; }
    }
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/list-comparison-download", async (string ticket, ListComparisonDownloads tickets, ListComparisonService service, CancellationToken ct) =>
        {
            var payload = tickets.Read(ticket);
            if (payload is null) return Results.NotFound();
            try
            {
                var status = await service.GetAsync(payload.Scope, payload.Id, ct);
                if (status?.State != "Completed") return Results.NotFound();
            }
            catch (InvalidOperationException) { return Results.NotFound(); }
            return Results.Stream(output => service.WriteExportAsync(payload.Scope, payload.Id, payload.Group, payload.Csv, output, ct),
                payload.Csv ? "text/csv; charset=utf-8" : "text/plain; charset=utf-8", $"comparison-{payload.Group}-{payload.Id:N}.{(payload.Csv ? "csv" : "txt")}");
        });
    }
}
