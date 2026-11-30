using System.Diagnostics;
using System.Text.Json;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Application;

/// <summary>One original lookup and, only after an explicit per-code miss, one AI-restored lookup.</summary>
public static class CodeInfoLookup
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<IntegrationExchange> ExecuteAsync(ITrueApiClient client, IntegrationRequest request,
        CancellationToken cancellationToken = default, bool retryInitialRateLimit = false, bool preserveTreePartialResults = false)
    {
        var watch = Stopwatch.StartNew();
        var exchanges = new List<IntegrationExchange>();
        IntegrationExchange first;
        for (var attempt = 0; ; attempt++)
        {
            first = await client.ExecuteAsync(request, cancellationToken);
            exchanges.Add(first);
            if (!retryInitialRateLimit || first.StatusCode != 429 || attempt == 2) break;
            if (!await ApiReadRetry.WaitAsync(first.ResponseHeaders, attempt, cancellationToken, request.CanDispatchAsync))
                throw new ApiDispatchNotStartedException(new OperationCanceledException(cancellationToken));
        }
        var initialExchanges = exchanges.Count > 1 ? exchanges.ToArray() : null;
        first = first with { Exchanges = initialExchanges, Duration = initialExchanges is null ? first.Duration : watch.Elapsed };
        if (first.StatusCode is not (>= 200 and < 300) and not 404) return first;
        var codes = JsonSerializer.Deserialize<string[]>(request.Body!);
        var parsed = CodeInfoResults.Parse(first.ResponseBody);
        if (codes is null || parsed is null) return first;
        // OriginalCode belongs to the application, never trust it as a service correlation key.
        parsed = new(parsed.Items.Select(item => item with { OriginalCode = null }).ToArray());
        if (preserveTreePartialResults && parsed.Items.GroupBy(item => item.CisInfo?.RequestedCis, StringComparer.Ordinal).Any(group => group.Count() != 1)) return first;
        var original = OrderItems(codes, parsed);
        if (original is null) return preserveTreePartialResults ? first : Invalid(first);
        var candidates = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < codes.Length; index++)
            if (original[index].ErrorCode == "404" && MarkingCodeInput.TryAddApplicationIdentifiers(codes[index]) is { } candidate)
                candidates[codes[index]] = candidate;
        if (candidates.Count == 0) return first with { ResponseBody = JsonSerializer.Serialize(original, JsonOptions) };

        var found = original.Where(CodeInfoResults.IsFound).GroupBy(item => item.CisInfo!.RequestedCis!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (candidates.Values.Any(candidate => found.TryGetValue(candidate, out var item) &&
            item.CisInfo!.Cis is { Length: > 0 } cis && cis != candidate))
            return Invalid(first);
        var pending = candidates.Values.Distinct(StringComparer.Ordinal).Where(candidate => !found.ContainsKey(candidate)).ToArray();
        foreach (var batch in pending.Chunk(1000))
        {
            var retryRequest = request with { Body = JsonSerializer.Serialize(batch, JsonOptions) };
            IntegrationExchange? retry = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.CanDispatchAsync is not null && !await request.CanDispatchAsync(cancellationToken))
                    throw new ApiDispatchNotStartedException(new OperationCanceledException(cancellationToken));
                try { retry = await client.ExecuteAsync(retryRequest, cancellationToken); }
                catch (Exception exception) when (preserveTreePartialResults &&
                    !ApiDispatchNotStartedException.IsPresent(exception) &&
                    !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    return TreePartialFailure(first, original, candidates, exchanges, watch.Elapsed,
                        "Не удалось выполнить дополнительный поиск кода.");
                }
                exchanges.Add(retry);
                if (retry.StatusCode != 429 || attempt == 2) break;
                if (!await ApiReadRetry.WaitAsync(retry.ResponseHeaders, attempt, cancellationToken, request.CanDispatchAsync))
                    throw new ApiDispatchNotStartedException(new OperationCanceledException(cancellationToken));
            }
            if (retry!.StatusCode is not (>= 200 and < 300) and not 404)
            {
                if (preserveTreePartialResults && retry.StatusCode is not (401 or 403))
                    return TreePartialFailure(first, original, candidates, exchanges, watch.Elapsed,
                        $"Дополнительный поиск завершился ошибкой HTTP {retry.StatusCode}.");
                return retry with { Exchanges = exchanges, Duration = watch.Elapsed };
            }
            var retryParsed = CodeInfoResults.Parse(retry.ResponseBody);
            var ordered = retryParsed is null || (preserveTreePartialResults &&
                retryParsed.Items.GroupBy(item => item.CisInfo?.RequestedCis, StringComparer.Ordinal).Any(group => group.Count() != 1)) ? null : OrderItems(batch,
                new(retryParsed.Items.Select(item => item with { OriginalCode = null }).ToArray()));
            if (ordered is null) return preserveTreePartialResults
                ? TreePartialFailure(first, original, candidates, exchanges, watch.Elapsed, "Дополнительный поиск вернул неполный или неоднозначный ответ.")
                : Invalid(retry) with { Exchanges = exchanges, Duration = watch.Elapsed };
            foreach (var item in ordered)
            {
                if (CodeInfoResults.IsFound(item))
                {
                    if (item.CisInfo!.Cis is { Length: > 0 } cis && cis != item.CisInfo.RequestedCis)
                        return Invalid(retry) with { Exchanges = exchanges, Duration = watch.Elapsed };
                    found[item.CisInfo.RequestedCis!] = item;
                }
                else if (item.ErrorCode != "404")
                    return Invalid(retry) with { Exchanges = exchanges, Duration = watch.Elapsed };
            }
        }
        var merged = codes.Select((code, index) => candidates.TryGetValue(code, out var candidate) && found.TryGetValue(candidate, out var item)
            ? item with { OriginalCode = code } : original[index]).ToArray();
        return first with { StatusCode = merged.Any(CodeInfoResults.IsFound) ? 200 : first.StatusCode,
            ResponseBody = JsonSerializer.Serialize(merged, JsonOptions), Exchanges = exchanges, Duration = watch.Elapsed };
    }

    private static IntegrationExchange TreePartialFailure(IntegrationExchange first, CodeInfoItem[] original,
        IReadOnlyDictionary<string, string> candidates, IReadOnlyList<IntegrationExchange> exchanges, TimeSpan duration, string error) =>
        first with
        {
            StatusCode = 200, Exchanges = exchanges, Duration = duration,
            ResponseBody = JsonSerializer.Serialize(original.Select(item => candidates.ContainsKey(item.CisInfo!.RequestedCis!)
                ? item with { ErrorCode = "502", ErrorMessage = error } : item), JsonOptions)
        };
    /// <summary>Checks answer membership and ambiguity, then restores original order and multiplicity.</summary>
    public static CodeInfoItem[]? OrderItems(IReadOnlyList<string> codes, CodeInfoResults results)
    {
        var requested = codes.ToHashSet(StringComparer.Ordinal);
        var received = new Dictionary<string, CodeInfoItem>(StringComparer.Ordinal);
        foreach (var item in results.Items)
        {
            var code = item.OriginalCode ?? item.CisInfo?.RequestedCis;
            if (code is null || !requested.Contains(code)) return null;
            if (received.TryGetValue(code, out var prior) && JsonSerializer.Serialize(prior, JsonOptions) != JsonSerializer.Serialize(item, JsonOptions))
                return null;
            received[code] = item;
        }
        if (requested.Count != received.Count) return null;
        return codes.Select(code => received[code]).ToArray();
    }

    private static IntegrationExchange Invalid(IntegrationExchange exchange) => exchange with
    {
        StatusCode = 502, ResponseBody = "ЧЗ вернул неполный или неоднозначный ответ по партии кодов."
    };
}
