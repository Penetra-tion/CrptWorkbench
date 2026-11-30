using System.Text.Json;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Application;

public sealed class TrueApiCompositionSource(ITrueApiClient client, CrptProfile profile, Guid comparisonId) : ICompositionSource
{
    private bool _denied;

    public async Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct)
    {
        var result = new Dictionary<string, CompositionNode>(StringComparer.Ordinal);
        var sink = new BatchSink();
        var error = await ReadBatchAsync(codes, sink, ct);
        if (error is not null)
            return codes.ToDictionary(code => code, code => CompositionNode.Unavailable(code, error), StringComparer.Ordinal);

        var retry = codes.Where(code => sink.Nodes.GetValueOrDefault(code)?.ErrorCode == "404")
            .Select(code => (Code: code, Full: MarkingCodeInput.TryAddApplicationIdentifiers(code)))
            .Where(item => item.Full is not null).ToDictionary(item => item.Code, item => item.Full!, StringComparer.Ordinal);
        var pending = retry.Values.Distinct(StringComparer.Ordinal).Where(code => !sink.Nodes.ContainsKey(code)).ToArray();
        var retryError = pending.Length == 0 ? null : await ReadBatchAsync(pending, sink, ct);
        foreach (var code in codes)
        {
            var actual = retry.GetValueOrDefault(code) ?? code;
            if (retryError is not null && pending.Contains(actual, StringComparer.Ordinal))
            {
                result.Add(code, CompositionNode.Unavailable(code, retryError));
                continue;
            }
            if (sink.Nodes.TryGetValue(actual, out var item))
            {
                if (item.ErrorCode == "404") continue;
                var children = sink.Children.GetValueOrDefault(actual) ?? [];
                if (item.Error is null && item.PackageType is not null &&
                    (item.PackageType != "UNIT" || children.Count == 0) &&
                    (item.Parent is null || CompositionComparison.ValidCode(item.Parent)) &&
                    children.All(CompositionComparison.ValidCode))
                {
                    result.Add(code, new(actual, item.Parent, item.PackageType != "UNIT", children));
                    continue;
                }
                result.Add(code, CompositionNode.Unavailable(code, item.Error ?? "Ответ не подтверждает корректные связи кода."));
            }
            else result.Add(code, CompositionNode.Unavailable(code, "В ответе отсутствует результат по коду."));
        }
        return result;
    }

    private async Task<string?> ReadBatchAsync(string[] codes, BatchSink sink, CancellationToken ct)
    {
        if (_denied) return "Доступ к сведениям о кодах отклонён.";
        var correlation = comparisonId.ToString("N");
        var request = new IntegrationRequest(TrueApiAggregationTreeHandler.OperationId, "POST",
            client.BaseAddress.AbsoluteUri.TrimEnd('/') + "/cises/info",
            new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/json",
                ["X-Correlation-Id"] = correlation },
            JsonSerializer.Serialize(codes), correlation, new(profile.Id, profile.Inn, profile.CertificateThumbprint));
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"crpt-composition-{Guid.NewGuid():N}.tmp");
            await using var response = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            for (var attempt = 0; ; attempt++)
            {
                response.SetLength(0);
                response.Position = 0;
                var exchange = await client.ExecuteToStreamAsync(request, response, ct);
                if (exchange.StatusCode == 429 && attempt < 2)
                {
                    await ApiReadRetry.WaitAsync(exchange.ResponseHeaders, attempt, ct);
                    continue;
                }
                if (exchange.StatusCode is 401 or 403) _denied = true;
                if (exchange.StatusCode is not (>= 200 and < 300 or 404))
                    return $"Запрос сведений завершился с HTTP {exchange.StatusCode}.";
                response.Position = 0;
                await AggregationTreeResponseReader.ReadAsync(response, codes.ToHashSet(StringComparer.Ordinal), sink, ct);
                return null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (CompositionLimitException) { throw; }
        catch (InvalidDataException) { return "Получен неполный или неоднозначный ответ."; }
        catch (Exception) { return "Запрос сведений о кодах не выполнен."; }
    }

    private sealed class BatchSink : IAggregationTreeResponseSink
    {
        private int _edges;
        public Dictionary<string, AggregationResponseNode> Nodes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Children { get; } = new(StringComparer.Ordinal);

        public ValueTask AddNodeAsync(AggregationResponseNode node, CancellationToken ct)
        {
            Nodes.Add(node.Code, node);
            return ValueTask.CompletedTask;
        }

        public ValueTask AddChildrenAsync(string code, IReadOnlyList<string> children, CancellationToken ct)
        {
            if ((_edges += children.Count) > CompositionComparison.MaxCodes)
                throw new CompositionLimitException("ЧЗ вернул более 100 000 связей за одну выборку.");
            if (!Children.TryGetValue(code, out var list)) Children.Add(code, list = []);
            list.AddRange(children);
            return ValueTask.CompletedTask;
        }
    }
}
