using CrptWorkbench.Domain;

namespace CrptWorkbench.Application;

public sealed class ListComparisonService(IListComparisonStore store, CrptIntegrationOptions options)
{
    private ComparisonScope Check(ComparisonScope scope)
    {
        if (scope.ProfileId == Guid.Empty || scope.Mode != options.Mode || string.IsNullOrWhiteSpace(scope.TabId) || scope.TabId.Length > 128)
            throw new InvalidOperationException("Сверка недоступна в выбранном профиле или вкладке.");
        return scope;
    }
    public Task<ComparisonSource> UploadAsync(ComparisonScope scope, string name, Stream source, CancellationToken cancellationToken = default) => store.UploadAsync(Check(scope), name, source, cancellationToken);
    public Task<ComparisonInspection> InspectAsync(ComparisonScope scope, Guid sourceId, ComparisonSourceOptions options, CancellationToken cancellationToken = default) => store.InspectAsync(Check(scope), sourceId, options, cancellationToken);
    public Task<Guid> StartAsync(ComparisonScope scope, Guid sourceA, ComparisonSourceOptions optionsA, Guid sourceB, ComparisonSourceOptions optionsB, ComparisonMode mode, CancellationToken cancellationToken = default) => store.StartAsync(Check(scope), sourceA, optionsA, sourceB, optionsB, mode, cancellationToken);
    public Task<ComparisonStatus?> GetAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken = default) => store.GetAsync(Check(scope), id, cancellationToken);
    public Task<ComparisonPage> PageAsync(ComparisonScope scope, Guid id, ComparisonGroup group, string? cursor = null, CancellationToken cancellationToken = default) => store.PageAsync(Check(scope), id, group, cursor, cancellationToken);
    public Task WriteExportAsync(ComparisonScope scope, Guid id, ComparisonGroup group, bool csv, Stream output, CancellationToken cancellationToken = default) => store.WriteExportAsync(Check(scope), id, group, csv, output, cancellationToken);
    public Task CancelAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken = default) => store.CancelAsync(Check(scope), id, cancellationToken);
    public Task ClearAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken = default) => store.ClearAsync(Check(scope), id, cancellationToken);
}
