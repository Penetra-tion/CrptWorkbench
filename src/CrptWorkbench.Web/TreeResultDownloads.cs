using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using Microsoft.Extensions.Caching.Memory;

namespace CrptWorkbench.Web;

internal sealed class TreeResultDownloads : IDisposable
{
    internal sealed record Download(Guid ProfileId, CrptIntegrationMode Mode, AggregationTreeResult Result,
        AggregationExportOptions Options);

    private readonly MemoryCache _pending = new(new MemoryCacheOptions { SizeLimit = 32 });
    private readonly object _gate = new();

    public string Issue(Download download)
    {
        var ticket = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _pending.Set(ticket, download, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2)
        });
        return ticket;
    }

    public Download? Take(string ticket, CrptIntegrationMode mode)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue<Download>(ticket, out var download) || download?.Mode != mode)
                return null;
            _pending.Remove(ticket);
            return download;
        }
    }

    public void Dispose() => _pending.Dispose();
}
