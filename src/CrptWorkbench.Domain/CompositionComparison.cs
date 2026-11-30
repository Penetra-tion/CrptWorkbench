namespace CrptWorkbench.Domain;

public interface ICompositionSource
{
    // Keys are the requested codes. Code is the value as stored by the source.
    // Omitted keys are confirmed misses. A failed or incomplete lookup returns an error.
    Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken cancellationToken);

    // Providers returning membership separately look it up only for expanded packages.
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadChildrenAsync(string[] packages, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(new Dictionary<string, IReadOnlyList<string>>());
}

public sealed record CompositionNode(string Code, string? Parent, bool IsPackage,
    IReadOnlyList<string> Children, bool CompositionKnown = true, string? Error = null)
{
    public bool HasDistinctAlternative { get; init; }
    public static CompositionNode Unavailable(string code, string reason) => new(code, null, false, [], Error: reason);
}
