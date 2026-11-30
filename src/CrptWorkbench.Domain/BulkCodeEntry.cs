namespace CrptWorkbench.Domain;

public sealed record BulkCodeEntry(string Status, string Code, string? OwnerInn = null, bool OwnerKnown = false, string? OriginalCode = null);
public sealed record BulkCodeEntryPage(IReadOnlyList<BulkCodeEntry> Items, FilePageCursor? NextCursor);
