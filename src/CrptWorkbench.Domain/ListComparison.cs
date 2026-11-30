namespace CrptWorkbench.Domain;

public enum ComparisonMode { Exact, BeforeGs }
public enum ComparisonGroup { OnlyA, OnlyB, Common, DifferentCount }
public sealed record ComparisonScope(Guid ProfileId, CrptIntegrationMode Mode, string TabId);
public sealed record ComparisonSourceOptions(string Format = "txt", string? Sheet = null, int Column = 1, bool SkipHeader = false, char Delimiter = ';');
public sealed record ComparisonSource(Guid Id, string Name, string Format);
public sealed record ComparisonColumn(int Number, string Label);
public sealed record ComparisonInspection(IReadOnlyList<string> Sheets, IReadOnlyList<ComparisonColumn> Columns, IReadOnlyList<string> Preview, string? Error = null);
public sealed record ComparisonRow(string Key, long CountA, long CountB)
{
    public long Difference => CountA - CountB;
}
public sealed record ComparisonPage(IReadOnlyList<ComparisonRow> Items, string? NextCursor, long Total);
public sealed record ComparisonStatus(Guid Id, string State, string Stage, long RowsA, long RowsB, long SkippedA,
    long SkippedB, DateTimeOffset? ExpiresAt, string? Error, IReadOnlyDictionary<ComparisonGroup, long> Counts, bool Equal, ComparisonMode Mode = ComparisonMode.Exact);

public interface IListComparisonStore
{
    Task<ComparisonSource> UploadAsync(ComparisonScope scope, string name, Stream source, CancellationToken cancellationToken);
    Task<ComparisonInspection> InspectAsync(ComparisonScope scope, Guid sourceId, ComparisonSourceOptions options, CancellationToken cancellationToken);
    Task<Guid> StartAsync(ComparisonScope scope, Guid sourceA, ComparisonSourceOptions optionsA, Guid sourceB, ComparisonSourceOptions optionsB, ComparisonMode mode, CancellationToken cancellationToken);
    Task<ComparisonStatus?> GetAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken);
    Task<ComparisonPage> PageAsync(ComparisonScope scope, Guid id, ComparisonGroup group, string? cursor, CancellationToken cancellationToken);
    Task WriteExportAsync(ComparisonScope scope, Guid id, ComparisonGroup group, bool csv, Stream output, CancellationToken cancellationToken);
    Task CancelAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken);
    Task ClearAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken);
    Task ProcessNextAsync(CancellationToken cancellationToken);
    Task MaintainAsync(CancellationToken cancellationToken);
}
