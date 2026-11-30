namespace CrptWorkbench.Domain;

public enum BackgroundJobKind { BulkCodes, AggregationTree, PackageAggregation, PackageTransformation, CodeCorrection, SuzUtilisation }

public sealed record BackgroundJobSummary(Guid Id, Guid ProfileId, CrptIntegrationMode Mode, BackgroundJobKind Kind,
    string Name, string State, long CreatedAtUnixMs, bool RequiresAttention);

public interface IBackgroundJobRepository
{
    Task<IReadOnlyList<Guid>> UnfinishedIdsAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, CancellationToken cancellationToken = default);
    Task<RecordPage<BackgroundJobSummary>> ListPageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind? kind = null, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default);
    Task<RecordPage<BackgroundJobSummary>> VisiblePageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, IReadOnlyList<Guid> sessionIds, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default);
}
