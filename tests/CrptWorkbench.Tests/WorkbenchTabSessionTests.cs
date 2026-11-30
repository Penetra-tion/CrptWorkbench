using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using CrptWorkbench.Web;
using Microsoft.JSInterop;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class WorkbenchTabSessionTests
{
    [Fact]
    public async Task ReloadKeepsJobsButANewTabStartsEmptyAndScopesDoNotLeak()
    {
        var browser = new Storage();
        var profile = Guid.NewGuid();
        var job = Guid.NewGuid();
        var session = new WorkbenchTabSession(browser);
        Assert.False(session.IsReady);
        await session.RememberAsync(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [job]);
        Assert.True(session.IsReady);
        var reload = new WorkbenchTabSession(browser);
        await reload.InitializeAsync();
        Assert.Equal([job], reload.Ids(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes));
        Assert.Empty(reload.Ids(Guid.NewGuid(), CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes));
        Assert.Empty(reload.Ids(profile, CrptIntegrationMode.Production, BackgroundJobKind.BulkCodes));
        Assert.Empty(reload.Ids(profile, CrptIntegrationMode.Mock, BackgroundJobKind.SuzUtilisation));
        var newTab = new WorkbenchTabSession(new Storage());
        await newTab.InitializeAsync();
        Assert.Empty(newTab.Ids(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes));
    }

    [Fact]
    public async Task CorruptStorageStartsEmptyAndRepeatedRememberDoesNotDuplicate()
    {
        var storage = new Storage { Value = "broken JSON" };
        var session = new WorkbenchTabSession(storage);
        await session.InitializeAsync();
        var profile = Guid.NewGuid(); var job = Guid.NewGuid();
        await session.RememberAsync(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [job, job]);
        await session.RememberAsync(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [job]);
        Assert.Equal([job], session.Ids(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes));
        Assert.NotNull(JsonSerializer.Deserialize<Dictionary<string, Guid[]>>(storage.Value!));
    }

    [Fact]
    public async Task RestoredJobStaysAfterCompletionButHistoryOpeningDoesNotAttachItToSession()
    {
        var token = TestContext.Current.CancellationToken;
        var profile = Guid.NewGuid();
        var restored = Guid.NewGuid();
        var past = Guid.NewGuid();
        var session = new WorkbenchTabSession(new Storage());
        var repository = new Catalog(profile, restored);
        var pages = new SessionJobPages(session, new BackgroundJobService(repository, () => CrptIntegrationMode.Mock), new());
        var reads = 0;
        Task<IReadOnlyList<BulkCodeJob>> Read(IReadOnlyList<Guid> ids, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<IReadOnlyList<BulkCodeJob>>(ids.Select(id => new BulkCodeJob { Id = id, ProfileId = profile }).ToArray());
        }
        Assert.Empty((await pages.ListAsync(profile, BackgroundJobKind.BulkCodes, null, Read, x => x.Id, token)).Items);
        Assert.Equal(0, reads);
        await pages.InitializeAsync();
        Assert.Equal(restored, Assert.Single((await pages.ListAsync(profile, BackgroundJobKind.BulkCodes, null, Read, x => x.Id, token)).Items).Id);
        repository.Unfinished = false;
        Assert.Equal(restored, Assert.Single((await pages.ListAsync(profile, BackgroundJobKind.BulkCodes, null, Read, x => x.Id, token)).Items).Id);
        Assert.Equal(past, Assert.Single((await pages.ListAsync(profile, BackgroundJobKind.BulkCodes, null, Read, x => x.Id, token, requestedId: past)).Items).Id);
        Assert.DoesNotContain(past, session.Ids(profile, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes));
        Assert.Empty((await pages.ListAsync(profile, BackgroundJobKind.BulkCodes, null, Read, x => x.Id, token, requestedId: past, visible: _ => false)).Items);
    }

    private sealed class Catalog(Guid profile, Guid job) : IBackgroundJobRepository
    {
        public bool Unfinished { get; set; } = true;
        public Task<IReadOnlyList<Guid>> UnfinishedIdsAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(Unfinished ? [job] : []);
        public Task<RecordPage<BackgroundJobSummary>> VisiblePageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, IReadOnlyList<Guid> sessionIds, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecordPage<BackgroundJobSummary>(Unfinished || sessionIds.Contains(job) ? [new(job, profile, mode, kind, "job", Unfinished ? "Running" : "Completed", 1, false)] : [], null, 1));
        public Task<RecordPage<BackgroundJobSummary>> ListPageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind? kind = null, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Storage : IJSRuntime
    {
        public string? Value { get; set; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier.EndsWith("read", StringComparison.Ordinal)) return ValueTask.FromResult((TValue)(object?)Value!);
            if (identifier.EndsWith("write", StringComparison.Ordinal)) Value = (string)args![0]!;
            else throw new NotSupportedException(identifier);
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
