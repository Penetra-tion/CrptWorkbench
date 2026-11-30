using CrptWorkbench.Domain;

namespace CrptWorkbench.Application;

public enum CompositionStatus { Match, DifferentParent, OnlyTrace, OnlyTrueApi, Missing, Unavailable, Ambiguous }

public sealed record CompositionRow(string Code, string? TraceCode, string? TraceParent, string? TrueApiCode,
    string? TrueApiParent, CompositionStatus Status, string? Diagnostic);

public sealed record CompositionRoot(string Input, CompositionStatus Status, IReadOnlyList<string> TracePath,
    IReadOnlyList<string> TrueApiPath, IReadOnlyList<CompositionRow> Rows);

public sealed record CompositionReport(IReadOnlyList<CompositionRoot> Roots, int CheckedContents);

public sealed class CompositionLimitException(string message) : Exception(message);

public static class CompositionComparison
{
    public const int MaxInput = 10_000;
    public const int MaxCodes = 100_000;
    public const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxReportRows = 250_000;

    public static bool ValidCode(string value) => value.Length is >= 18 and <= 74 &&
        !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl) &&
        !MarkingCodeFormat.HasBracketedApplicationIdentifiers(value);

    public static string? ShortForm(string value)
    {
        if (value.Length is < 22 or > 38 || !value.StartsWith("01", StringComparison.Ordinal) ||
            !value.AsSpan(16).StartsWith("21", StringComparison.Ordinal)) return null;
        var shortCode = value.Substring(2, 14) + value[18..];
        return MarkingCodeInput.TryAddApplicationIdentifiers(shortCode) == value ? shortCode : null;
    }

    public static string Label(CompositionStatus status) => status switch
    {
        CompositionStatus.Match => "Совпадает",
        CompositionStatus.DifferentParent => "Разный родитель",
        CompositionStatus.OnlyTrace => "Только в TraceX",
        CompositionStatus.OnlyTrueApi => "Только в ЧЗ",
        CompositionStatus.Missing => "Не найден в обеих",
        CompositionStatus.Ambiguous => "Неоднозначный SGTIN",
        _ => "Не удалось проверить"
    };

    public static async Task<CompositionReport> CompareAsync(IReadOnlyList<string> inputs, ICompositionSource trace,
        ICompositionSource trueApi, Action<string> progress, CancellationToken ct)
    {
        var left = new Graph(trace, "TraceX", progress);
        var right = new Graph(trueApi, "ЧЗ", progress);
        await left.DiscoverAsync(inputs, ct);
        await right.DiscoverAsync(inputs, ct);
        var discovered = left.Codes.Concat(right.Codes).Distinct(StringComparer.Ordinal).ToArray();
        await left.FillAsync(discovered, ct);
        await right.FillAsync(discovered, ct);

        // A successful read of both spellings as distinct rows is evidence against merging them.
        var ambiguous = left.AmbiguousKeys().Concat(right.AmbiguousKeys()).ToHashSet(StringComparer.Ordinal);
        string MatchKey(string code) => ambiguous.Contains(Key(code)) ? code : Key(code);
        var roots = new List<CompositionRoot>(inputs.Count);
        var contents = new HashSet<string>(StringComparer.Ordinal);
        var rowsByInput = new Dictionary<string, CompositionRoot>(StringComparer.Ordinal);
        var reportRows = 0;
        progress("Сопоставление связей");
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (rowsByInput.TryGetValue(input, out var previous))
            {
                if ((reportRows += previous.Rows.Count) > MaxReportRows) throw ReportLimit();
                roots.Add(previous);
                continue;
            }
            var a = left.Scope(input, MatchKey, ct);
            var b = right.Scope(input, MatchKey, ct);
            contents.UnionWith(a.Contents.Select(MatchKey));
            contents.UnionWith(b.Contents.Select(MatchKey));
            var rows = new List<CompositionRow>();
            foreach (var codes in a.Codes.Concat(b.Codes).GroupBy(MatchKey, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (++reportRows > MaxReportRows) throw ReportLimit();
                var code = codes.First();
                var x = codes.Select(left.Get).FirstOrDefault(node => node is { Error: null }) ?? left.Get(code);
                var y = codes.Select(right.Get).FirstOrDefault(node => node is { Error: null }) ?? right.Get(code);
                var problem = a.Errors.GetValueOrDefault(codes.Key) ?? b.Errors.GetValueOrDefault(codes.Key)
                    ?? (x?.Error is { } xe ? "TraceX: " + xe : y?.Error is { } ye ? "ЧЗ: " + ye : null);
                if (problem is null && x?.Parent is { } xp && y?.Parent is { } yp && MatchKey(xp) == MatchKey(yp) &&
                    (a.ContentKeys.Contains(codes.Key) != b.ContentKeys.Contains(codes.Key)))
                    problem = "Связь с родителем указана в обоих источниках, но вложение отсутствует в одном из составов.";
                var aliasConflict = ambiguous.Contains(Key(code)) && (x is null || y is null || x.Code != y.Code);
                var status = problem is not null ? CompositionStatus.Unavailable : aliasConflict ? CompositionStatus.Ambiguous : (x, y) switch
                {
                    (null, null) => CompositionStatus.Missing,
                    (null, _) => CompositionStatus.OnlyTrueApi,
                    (_, null) => CompositionStatus.OnlyTrace,
                    _ when x.IsPackage != y.IsPackage => CompositionStatus.Unavailable,
                    _ when ParentKey(x.Parent) != ParentKey(y.Parent) => CompositionStatus.DifferentParent,
                    _ => CompositionStatus.Match
                };
                if (status == CompositionStatus.Unavailable && problem is null)
                    problem = "Источники по-разному определяют тип кода.";
                if (status == CompositionStatus.Ambiguous)
                    problem = "Найдены разные записи для короткой и полной формы.";
                rows.Add(new(code, x?.Error is null ? x?.Code : null, x?.Parent,
                    y?.Error is null ? y?.Code : null, y?.Parent, status, problem));
            }
            var overall = rows.Any(row => row.Status == CompositionStatus.Unavailable) ? CompositionStatus.Unavailable
                : rows.Any(row => row.Status == CompositionStatus.Ambiguous) ? CompositionStatus.Ambiguous
                : rows.Select(row => row.Status).FirstOrDefault(status => status != CompositionStatus.Match);
            var root = new CompositionRoot(input, overall, a.Path, b.Path, rows);
            roots.Add(root);
            rowsByInput.Add(input, root);
        }
        return new(roots, contents.Count);

        string? ParentKey(string? code) => code is null ? null : MatchKey(code);
    }

    private static string Key(string code) => MarkingCodeInput.TryAddApplicationIdentifiers(code) ?? code;
    private static CompositionLimitException ReportLimit() =>
        new("Отчёт превышает 250 000 строк. Разделите исходный список и повторите сверку.");

    private sealed class Graph(ICompositionSource source, string name, Action<string> progress)
    {
        private readonly Dictionary<string, CompositionNode?> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>?> _children = new(StringComparer.Ordinal);
        private long _edges;
        public IEnumerable<string> Codes => _nodes.Keys.Concat(_nodes.Values.OfType<CompositionNode>().Select(node => node.Code));
        public CompositionNode? Get(string code) => _nodes[code];

        public IEnumerable<string> AmbiguousKeys() => _nodes.Values
            .Where(node => node is { Error: null })
            .Select(node => node!.Code).Distinct(StringComparer.Ordinal)
            .GroupBy(Key, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key)
            .Concat(_nodes.Values.Where(node => node is { HasDistinctAlternative: true }).Select(node => Key(node!.Code)));

        public async Task FillAsync(IEnumerable<string> codes, CancellationToken ct)
        {
            foreach (var group in codes.Distinct(StringComparer.Ordinal).Chunk(100))
            {
                ct.ThrowIfCancellationRequested();
                var batch = group.Where(code => !_nodes.ContainsKey(code)).ToArray();
                if (batch.Length == 0) continue;
                if (_nodes.Count + batch.Length > MaxCodes)
                    throw new CompositionLimitException("Сверка превысила 100 000 кодов. Разделите исходный список.");
                var found = await source.ReadAsync(batch, ct);
                CountEdges(found.Values.Sum(node => (long)node.Children.Count));
                foreach (var code in batch) _nodes.Add(code, found.GetValueOrDefault(code));
                foreach (var node in found.Values.Where(node => node is { Error: null }))
                    if (_nodes.Count < MaxCodes) _nodes.TryAdd(node.Code, node);
                progress($"{name}: проверено кодов — {_nodes.Count}");
            }
        }

        public async Task DiscoverAsync(IReadOnlyList<string> inputs, CancellationToken ct)
        {
            await WalkAsync(inputs, expandContents: false);
            await WalkAsync(inputs, expandContents: true);

            async Task WalkAsync(IReadOnlyList<string> frontier, bool expandContents)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (frontier.Count > 0)
                {
                    var batch = frontier.Where(visited.Add).ToArray();
                    if (batch.Length == 0) break;
                    await FillAsync(batch, ct);
                    if (expandContents) await FillChildrenAsync(batch, ct);
                    var following = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var code in batch)
                        if (Get(code) is { Error: null } node)
                            foreach (var related in expandContents
                                ? (node.IsPackage ? Children(node) ?? [] : [])
                                : (node.Parent is { } parent ? [parent] : []))
                            {
                                following.Add(related);
                                if (following.Count > MaxCodes)
                                    throw new CompositionLimitException("Состав упаковки превышает 100 000 кодов.");
                            }
                    frontier = following.ToArray();
                }
            }
        }

        private async Task FillChildrenAsync(string[] codes, CancellationToken ct)
        {
            var pending = codes.Select(Get).Where(node => node is { IsPackage: true, Error: null, CompositionKnown: false })
                .Select(node => node!.Code).Distinct(StringComparer.Ordinal).Where(code => !_children.ContainsKey(code)).ToArray();
            foreach (var batch in pending.Chunk(100))
            {
                var result = await source.ReadChildrenAsync(batch, ct);
                CountEdges(result.Values.Sum(children => (long)children.Count));
                foreach (var code in batch) _children.Add(code, result.GetValueOrDefault(code));
            }
        }

        private IReadOnlyList<string>? Children(CompositionNode node) =>
            node.CompositionKnown ? node.Children : _children.GetValueOrDefault(node.Code);

        private void CountEdges(long edges)
        {
            if ((_edges += edges) > MaxReportRows)
                throw new CompositionLimitException("Сверка превысила 250 000 связей в источнике. Разделите исходный список.");
        }

        public TreeScope Scope(string input, Func<string, string> key, CancellationToken ct)
        {
            var codes = new HashSet<string>(StringComparer.Ordinal) { input };
            var contents = new HashSet<string>(StringComparer.Ordinal);
            var path = new List<string>();
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            for (string? code = input; code is not null;)
            {
                ct.ThrowIfCancellationRequested();
                codes.Add(code);
                var node = Get(code);
                if (node is null && code == input) break;
                path.Add(node?.Code ?? code);
                if (node is null || node.Error is not null)
                {
                    if (node is null) Error(code, "Не найдена родительская упаковка");
                    else Error(code, node.Error!);
                    break;
                }
                if (code != input && !node.IsPackage)
                {
                    Error(code, "Родительский код не является упаковкой");
                    break;
                }
                if (!ancestors.Add(node.Code))
                {
                    Error(code, "Цикл в цепочке упаковок");
                    break;
                }
                code = node.Parent;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(input);
            while (queue.TryDequeue(out var code))
            {
                ct.ThrowIfCancellationRequested();
                if (Get(code) is not { IsPackage: true, Error: null } node || !visited.Add(node.Code)) continue;
                var children = Children(node);
                if (children is null) Error(code, "Источник не вернул состав упаковки");
                foreach (var child in children ?? [])
                {
                    codes.Add(child);
                    if (key(child) != key(input)) contents.Add(child);
                    var item = Get(child);
                    if (item is null) Error(child, "Вложение указано в составе, но не найдено");
                    else if (item.Error is null && (item.Parent is null || key(item.Parent) != key(code)))
                        Error(child, "Родитель вложения противоречит составу упаковки");
                    else if (ancestors.Contains(item.Code)) Error(child, "Цикл в составе упаковки");
                    if (item is { IsPackage: true } && !visited.Contains(item.Code)) queue.Enqueue(child);
                }
            }
            return new(path, codes, contents, contents.Select(key).ToHashSet(StringComparer.Ordinal), errors);

            void Error(string code, string message) => errors.TryAdd(key(code), $"{name}: {message} ({code}).");
        }
    }

    private sealed record TreeScope(List<string> Path, HashSet<string> Codes, HashSet<string> Contents, HashSet<string> ContentKeys,
        Dictionary<string, string> Errors);
}
