using CrptWorkbench.Domain;


namespace CrptWorkbench.Application;

public sealed class BackgroundJobService(IBackgroundJobRepository repository, Func<CrptIntegrationMode> mode)
{
    public Task<IReadOnlyList<Guid>> UnfinishedIdsAsync(Guid profileId, BackgroundJobKind kind, CancellationToken cancellationToken = default) =>
        repository.UnfinishedIdsAsync(profileId, mode(), kind, cancellationToken);

    public Task<RecordPage<BackgroundJobSummary>> ListPageAsync(Guid profileId, BackgroundJobKind? kind = null, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) =>
        repository.ListPageAsync(profileId, mode(), kind, cursor, cancellationToken);

    public Task<RecordPage<BackgroundJobSummary>> VisiblePageAsync(Guid profileId, BackgroundJobKind kind, IReadOnlyList<Guid> sessionIds, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) =>
        repository.VisiblePageAsync(profileId, mode(), kind, sessionIds, cursor, cancellationToken);
}

