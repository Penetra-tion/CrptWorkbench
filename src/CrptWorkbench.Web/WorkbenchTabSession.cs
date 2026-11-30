using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using Microsoft.JSInterop;

namespace CrptWorkbench.Web;

// Browser storage contains identifiers only. Every server read still checks profile and mode.
public sealed class WorkbenchTabSession(IJSRuntime javascript)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, Guid[]> _jobs = [];
    public bool IsReady { get; private set; }

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (IsReady) return;
            var json = await javascript.InvokeAsync<string?>("crptWorkbench.jobSession.read");
            try { _jobs = json is null ? [] : JsonSerializer.Deserialize<Dictionary<string, Guid[]>>(json) ?? []; }
            catch (JsonException) { _jobs = []; }
            IsReady = true;
        }
        finally { _gate.Release(); }
    }

    public IReadOnlyList<Guid> Ids(Guid profile, CrptIntegrationMode mode, BackgroundJobKind kind) =>
        _jobs.GetValueOrDefault(Key(profile, mode, kind)) ?? [];

    public async Task RememberAsync(Guid profile, CrptIntegrationMode mode, BackgroundJobKind kind, IEnumerable<Guid> ids)
    {
        if (!IsReady) await InitializeAsync();
        await _gate.WaitAsync();
        try
        {
            var key = Key(profile, mode, kind);
            var previous = Ids(profile, mode, kind);
            var merged = previous.Concat(ids).Distinct().ToArray();
            if (merged.Length == previous.Count) return;
            _jobs[key] = merged;
            await javascript.InvokeVoidAsync("crptWorkbench.jobSession.write", JsonSerializer.Serialize(_jobs));
        }
        finally { _gate.Release(); }
    }

    private static string Key(Guid profile, CrptIntegrationMode mode, BackgroundJobKind kind) => $"{profile:N}:{mode}:{kind}";
}

public sealed class SessionJobPages(WorkbenchTabSession session, BackgroundJobService catalog, CrptIntegrationOptions options)
{
    public bool IsReady => session.IsReady;
    public Task InitializeAsync() => session.InitializeAsync();
    public Task RememberAsync(Guid profile, BackgroundJobKind kind, params Guid[] ids) =>
        session.RememberAsync(profile, options.Mode, kind, ids);

    public async Task<RecordPage<T>> ListAsync<T>(Guid profile, BackgroundJobKind kind, RecordPageCursor? cursor,
        Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyList<T>>> read,
        Func<T, Guid> id, CancellationToken cancellationToken = default, Guid? requestedId = null, Func<T, bool>? visible = null)
    {
        if (!session.IsReady) return new([], null, 0);
        if (requestedId is { } requested)
        {
            var selected = await read([requested], cancellationToken);
            var items = selected.Where(x => visible?.Invoke(x) ?? true).ToArray();
            return new(items, null, items.Length);
        }
        var unfinished = await catalog.UnfinishedIdsAsync(profile, kind, cancellationToken);
        await session.RememberAsync(profile, options.Mode, kind, unfinished);
        var page = await catalog.VisiblePageAsync(profile, kind, session.Ids(profile, options.Mode, kind), cursor, cancellationToken);
        // Also remember a job which became runnable between the two queries.
        await session.RememberAsync(profile, options.Mode, kind, page.Items.Select(x => x.Id));
        var rows = await read(page.Items.Select(x => x.Id).ToArray(), cancellationToken);
        var lookup = rows.Where(x => visible?.Invoke(x) ?? true).ToDictionary(id);
        return new(page.Items.Where(x => lookup.ContainsKey(x.Id)).Select(x => lookup[x.Id]).ToArray(), page.NextCursor, page.TotalCount);
    }
}
