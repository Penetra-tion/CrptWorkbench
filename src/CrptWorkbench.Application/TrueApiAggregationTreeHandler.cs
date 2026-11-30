using System.Diagnostics;
using System.Text.Json;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Application;

public sealed class TrueApiAggregationTreeHandler(ITrueApiClient client, AggregationTreeJobService? jobs = null) : IApiOperationHandler
{
    public const string OperationId = "true-api.aggregation-tree";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ApiOperationDescriptor Descriptor { get; } = new(OperationId, "Получение полного дерева агрегации",
        ApiSystem.TrueApi, "POST", "Фоновая загрузка деревьев списка кодов и выгрузка выбранных типов упаковки.",
        typeof(AggregationTreeRequest), typeof(AggregationTreeResult),
        [new("code", "Код", "КИ, КиЗ, КИГУ, КИН, КИТУ или АТК", HelpText:
            "Один код от 18 до 74 символов. Mock: 010460000000000021TREE000000001 или 000000000000000201."),
         new("includeSiblings", "Загружать соседние ветви", Required: false, CheckedValue: "true",
             HelpText: "Загрузить все ветви верхней упаковки. Без галки — вложения введённого кода и его родители.")]);

    public static AggregationTreeRequest Parse(IReadOnlyDictionary<string, string> values)
    {
        var code = MarkingCodeInput.TrimAfterGroupSeparator(values.GetValueOrDefault("code") ?? "");
        if (!ValidCode(code)) throw new ArgumentException("Укажите один код от 18 до 74 символов без управляющих символов и скобок вокруг 01 и 21.");
        var flag = values.GetValueOrDefault("includeSiblings") ?? "";
        if (flag is not ("" or "true" or "false")) throw new ArgumentException("Некорректное значение выбора соседних ветвей.");
        return new(code, flag == "true");
    }

    public async Task<IntegrationExchange> ExecuteAsync(IReadOnlyDictionary<string, string> values,
        ApiOperationContext context, CancellationToken cancellationToken)
    {
        if (jobs is not null)
        {
            AggregationTreeJob job;
            if (Guid.TryParse(values.GetValueOrDefault("sourceJobId"), out var prepared))
                job = await jobs.GetAsync(context.Profile.Id, prepared, cancellationToken) ?? throw new ArgumentException("Задание не найдено.");
            else
            {
                var parsed = Parse(values);
                using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(parsed.Code));
                job = await jobs.PrepareAsync(context.Profile.Id, "Введённый код", source, cancellationToken);
            }
            var siblings = values.GetValueOrDefault("includeSiblings") == "true";
            if (!await jobs.StartAsync(context.Profile.Id, job.Id, siblings, cancellationToken))
                throw new ArgumentException("Задание уже запущено или остановлено.");
            return new(202, "POST", "aggregation-tree-job", new Dictionary<string, string>(), null,
                new Dictionary<string, string>(), JsonSerializer.Serialize(new { kind = "aggregation-tree-job", jobId = job.Id, state = "Queued" }, JsonOptions), TimeSpan.Zero);
        }
        var input = Parse(values);
        var watch = Stopwatch.StartNew();
        var states = new Dictionary<string, NodeState>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        string Resolve(string code) => aliases.GetValueOrDefault(code) ?? code;
        var links = new Dictionary<(string Parent, string Child), AggregationTreeLink>();
        var exchanges = new List<IntegrationExchange>();
        var diagnostics = new HashSet<string>(StringComparer.Ordinal);
        var processed = 0;
        var stop = false;
        var root = input.Code;
        var ascent = new HashSet<string>(StringComparer.Ordinal);

        NodeState Reserve(string code)
        {
            code = Resolve(code);
            if (states.TryGetValue(code, out var existing)) return existing;
            var state = new NodeState(code);
            states.Add(code, state);
            return state;
        }

        void AddLink(string parent, string child)
        {
            parent = Resolve(parent); child = Resolve(child);
            links.TryAdd((parent, child), new(parent, child, true));
        }

        async Task Fetch(string[] codes, string stage)
        {
            if (codes.Length == 0 || stop) return;
            var batches = codes.Chunk(1000).ToArray();
            var results = new BatchResult?[batches.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, batches.Length),
                new ParallelOptions { CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = 4 },
                async (index, token) =>
                {
                    if (Volatile.Read(ref stop)) return;
                    results[index] = await FetchBatch(batches[index], context, token, () => Volatile.Read(ref stop));
                    if (results[index]!.StatusCode is 401 or 403) Volatile.Write(ref stop, true);
                    var count = Interlocked.Add(ref processed, batches[index].Length);
                    context.Progress?.Report(new(stage, count));
                });
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < batches.Length; i++)
            {
                var batch = results[i];
                if (batch is not null) exchanges.AddRange(batch.Exchanges);
                foreach (var code in batches[i])
                {
                    var state = states[code];
                    state.Attempted = true;
                    if (batch is null) { state.Error = "Загрузка остановлена из-за ошибки доступа."; continue; }
                    if (batch.Items is null) { state.Error = batch.Error; continue; }
                    var matches = batch.Items.GetValueOrDefault(code);
                    if (matches is null || matches.Length == 0) { state.Error = "Ответ по коду отсутствует."; continue; }
                    if (matches.Length != 1) { state.Error = "Неоднозначный ответ: по коду получено несколько результатов."; continue; }
                    var item = matches[0];
                    if (!CodeInfoResults.IsFound(item)) { state.Error = item.ErrorMessage ?? "Код недоступен или не найден."; continue; }
                    var info = item.CisInfo!;
                    if (item.OriginalCode is not null && info.RequestedCis is { } resolved)
                    {
                        aliases[code] = resolved;
                        if (states.TryGetValue(resolved, out var canonical)) state = canonical;
                        state.Code = resolved;
                        state.Attempted = true;
                        states[code] = state;
                        states[resolved] = state;
                    }
                    if (!string.IsNullOrEmpty(info.Cis) && info.Cis != Resolve(code))
                    {
                        state.Error = "Ответ содержит другой КИ; связь с запрошенным кодом не подтверждена.";
                        continue;
                    }
                    state.Loaded = true;
                    state.Type = info.GeneralPackageType ?? info.PackageType;
                    state.Status = info.Status;
                    state.Parent = string.IsNullOrEmpty(info.Parent) ? null : info.Parent;
                    state.ChildrenKnown = info.Child is not null;
                    var children = info.Child ?? [];
                    if ((state.Parent is not null && !ValidCode(state.Parent)) || children.Any(c => c is null || !ValidCode(c)))
                    {
                        state.Error = "Ответ содержит некорректный код связи.";
                        state.Parent = null;
                        state.Children = [];
                        continue;
                    }
                    state.Children = children.Distinct(StringComparer.Ordinal).ToArray();
                    state.ChildSet = state.Children.ToHashSet(StringComparer.Ordinal);
                    if (!state.ChildrenKnown && state.Type != "UNIT")
                        state.Error = "Состав упаковки отсутствует в ответе; конечный код нельзя определить.";
                }
                if (batch?.UnexpectedItems == true)
                    foreach (var code in batches[i]) states[code].Error = "Ответ содержит неожиданные или неидентифицируемые элементы.";
            }
            if (stop) diagnostics.Add("Дальнейшая загрузка остановлена: сервис отклонил доступ (HTTP 401/403).");
        }

        // Parent chain is read first, and its cached nodes are reused during descent.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = Reserve(root)!;
            if (!state.Attempted) await Fetch([root], "Поиск верхней упаковки");
            root = Resolve(root);
            state = states[root];
            if (!ascent.Add(root)) { state.Error = "Цикл в цепочке родителей."; break; }
            if (!state.Loaded || state.Error is not null || stop || state.Parent is null) break;
            Reserve(state.Parent);
            AddLink(state.Parent, root);
            root = state.Parent;
        }

        var queue = new Queue<string>();
        queue.Enqueue(input.IncludeSiblings ? root : Resolve(input.Code));
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0 && !stop)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wave = new List<string>();
            while (queue.TryDequeue(out var code))
                if (expanded.Add(code)) wave.Add(code);
            await Fetch(wave.Where(c => !states[c].Attempted).ToArray(), "Загрузка вложений");
            foreach (var code in wave)
            {
                var state = states[code];
                if (!state.Loaded || state.Error is not null) continue;
                foreach (var child in state.Children)
                {
                    Reserve(child);
                    AddLink(code, child);
                    if (!expanded.Contains(child)) queue.Enqueue(child);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Both observations may be optional, but they must not contradict each other.
        foreach (var state in states.Values.Distinct())
        {
            if (state.Parent is not null) state.Parent = Resolve(state.Parent);
            state.Children = state.Children.Select(Resolve).Distinct(StringComparer.Ordinal).ToArray();
            state.ChildSet = state.Children.ToHashSet(StringComparer.Ordinal);
        }
        var resolvedLinks = links.Values.Select(link => link with { Parent = Resolve(link.Parent), Child = Resolve(link.Child) }).ToArray();
        links.Clear();
        foreach (var link in resolvedLinks) links.TryAdd((link.Parent, link.Child), link);
        foreach (var entry in links.ToArray())
        {
            var link = entry.Value;
            var parent = states[link.Parent];
            var child = states[link.Child];
            if (!parent.Loaded || !child.Loaded || parent.Error is not null || child.Error is not null)
                links[entry.Key] = link with { Confirmed = false, Error = "Связь не подтверждена: сведения по узлу недоступны." };
            else if ((child.Parent is not null && child.Parent != parent.Code) ||
                (parent.ChildrenKnown && !parent.ChildSet.Contains(child.Code)))
            {
                child.Error = "Противоречие между родителем и составом упаковки.";
                links[entry.Key] = link with { Confirmed = false, Error = child.Error };
            }
        }
        foreach (var group in links.Values.GroupBy(l => l.Child).Where(g => g.Select(l => l.Parent).Distinct().Count() > 1))
        {
            states[group.Key].Error = "Код указан у нескольких родителей.";
            foreach (var link in group) links[(link.Parent, link.Child)] = link with { Confirmed = false, Error = states[group.Key].Error };
        }
        MarkCycles(states, links);
        var nodes = states.Values.Distinct().Select(s => new AggregationTreeNode(s.Code, s.Type, s.Status, s.Loaded,
            s.Error ?? (!s.Loaded ? "Узел не загружен." : null), s.Children.Length,
            s.Children.Count(c => !links.ContainsKey((s.Code, c))))).ToArray();
        var complete = !stop && nodes.All(n => n.Loaded && n.Error is null) && links.Values.All(l => l.Confirmed);
        if (nodes.Any(n => n.Error is not null)) diagnostics.Add("Часть узлов недоступна или содержит противоречивые сведения. Проблемные пути исключены из TXT.");
        var tree = new AggregationTreeResult(input.Code, input.IncludeSiblings, root, nodes, links.Values.ToArray(), complete, diagnostics.ToArray());
        watch.Stop();
        var first = exchanges[0];
        return first with { StatusCode = 200, ResponseBody = JsonSerializer.Serialize(tree, JsonOptions),
            Duration = watch.Elapsed, Exchanges = exchanges };
    }

    private async Task<BatchResult> FetchBatch(string[] codes, ApiOperationContext context, CancellationToken token,
        Func<bool> shouldStop)
    {
        var exchanges = new List<IntegrationExchange>();
        var request = new IntegrationRequest(OperationId, "POST", client.BaseAddress.AbsoluteUri.TrimEnd('/') + "/cises/info",
            new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/json",
                ["X-Correlation-Id"] = context.CorrelationId }, JsonSerializer.Serialize(codes, JsonOptions), context.CorrelationId,
            new(context.Profile.Id, context.Profile.Inn, context.Profile.CertificateThumbprint))
        {
            CanDispatchAsync = _ => Task.FromResult(!shouldStop())
        };
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (shouldStop()) return new(null, exchanges, 403, "Загрузка остановлена из-за ошибки доступа.", false);
            IntegrationExchange exchange;
            try { exchange = await CodeInfoLookup.ExecuteAsync(client, request, token, preserveTreePartialResults: true); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) when (ApiDispatchNotStartedException.IsPresent(exception))
            { return new(null, exchanges, 403, "Загрузка остановлена из-за ошибки доступа.", false); }
            catch (Exception)
            {
                // Never expose raw transport text, credentials or response fragments as diagnostics.
                exchange = new(502, request.Method, request.Url, request.Headers, request.Body,
                    new Dictionary<string, string>(), null, TimeSpan.Zero);
                exchanges.AddRange(exchange.Exchanges ?? [exchange]);
                return new(null, exchanges, 502, "Не удалось получить сведения по партии кодов.", false);
            }
            exchanges.AddRange(exchange.Exchanges ?? [exchange]);
            if (exchange.StatusCode == 429 && attempt < 2)
            {
                if (!await ApiReadRetry.WaitAsync(exchange.ResponseHeaders, attempt, token, _ => Task.FromResult(!shouldStop())))
                    return new(null, exchanges, 403, "Загрузка остановлена из-за ошибки доступа.", false);
                continue;
            }
            if (exchange.StatusCode is not (>= 200 and < 300) and not 404)
                return new(null, exchanges, exchange.StatusCode, $"Сервис вернул HTTP {exchange.StatusCode}.", false);
            var parsed = CodeInfoResults.Parse(exchange.ResponseBody);
            if (parsed is null) return new(null, exchanges, 502, "Некорректный формат ответа по партии кодов.", false);
            var requested = codes.ToHashSet(StringComparer.Ordinal);
            var unexpected = parsed.Items.Any(i => (i.OriginalCode ?? i.CisInfo?.RequestedCis) is not { } code || !requested.Contains(code));
            var grouped = parsed.Items.Where(i => i.CisInfo?.RequestedCis is not null)
                .GroupBy(i => i.OriginalCode ?? i.CisInfo!.RequestedCis!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            return new(grouped, exchanges, exchange.StatusCode, null, unexpected);
        }
        throw new UnreachableException();
    }

    private static void MarkCycles(Dictionary<string, NodeState> states,
        Dictionary<(string Parent, string Child), AggregationTreeLink> links)
    {
        var parents = links.Values.GroupBy(l => l.Child).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Parent, StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in states.Keys)
        {
            if (done.Contains(start)) continue;
            var path = new List<string>();
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            var code = start;
            while (!done.Contains(code))
            {
                if (positions.TryGetValue(code, out var position))
                {
                    foreach (var cyclic in path.Skip(position))
                    {
                        states[cyclic].Error = "Цикл в связях агрегации.";
                        var parent = parents[cyclic];
                        links[(parent, cyclic)] = links[(parent, cyclic)] with { Confirmed = false, Error = states[cyclic].Error };
                    }
                    break;
                }
                positions.Add(code, path.Count);
                path.Add(code);
                if (!parents.TryGetValue(code, out var next)) break;
                code = next;
            }
            done.UnionWith(path);
        }
    }

    private static bool ValidCode(string code) => code.Length is >= 18 and <= 74 && !code.Any(char.IsControl) &&
        !MarkingCodeFormat.HasBracketedApplicationIdentifiers(code);

    private sealed class NodeState(string code)
    {
        public string Code { get; set; } = code;
        public bool Attempted { get; set; }
        public bool Loaded { get; set; }
        public string? Type { get; set; }
        public string? Status { get; set; }
        public string? Parent { get; set; }
        public string[] Children { get; set; } = [];
        public HashSet<string> ChildSet { get; set; } = new(StringComparer.Ordinal);
        public bool ChildrenKnown { get; set; }
        public string? Error { get; set; }
    }
    private sealed record BatchResult(Dictionary<string, CodeInfoItem[]>? Items,
        IReadOnlyList<IntegrationExchange> Exchanges, int StatusCode, string? Error, bool UnexpectedItems);
}
