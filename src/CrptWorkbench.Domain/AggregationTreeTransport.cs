namespace CrptWorkbench.Domain;

public sealed record AggregationResponseNode(string Code, string? Cis, string? Parent, string? PackageType,
    string? Status, bool ChildrenKnown, long ChildCount, string? Error)
{
    public string? ErrorCode { get; init; }
}

public sealed record AggregationCodeAlias(string OriginalCode, string ResolvedCode);

// Another batch owns the canonical node. Retry the original batch after that claim drains.
public sealed class AggregationAliasPendingException : Exception { }

public interface IAggregationTreeResponseSink
{
    ValueTask AddChildrenAsync(string code, IReadOnlyList<string> children, CancellationToken cancellationToken);
    ValueTask AddNodeAsync(AggregationResponseNode node, CancellationToken cancellationToken);
}
