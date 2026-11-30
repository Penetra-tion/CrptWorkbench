using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Clients;
using CrptWorkbench.Domain;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class SgtinLookupTests
{
    private const string Raw = "046000000000005ABCDE";
    private const string Full = "0104600000000000215ABCDE";
    private static readonly ApiOperationContext Context = new(new(), "sgtin-lookup-test");

    [Fact]
    public async Task ResolvedCodeIsUsedForDocumentHistoryAndRawAttemptsRemainSeparate()
    {
        var client = new RecordingMockClient();
        var full = CodeInfoTests.First;
        var raw = full.Substring(2, 14) + full[18..];
        var exchange = await new TrueApiCodeInfoHandler(client).ExecuteAsync(new Dictionary<string, string>
        {
            ["codes"] = raw, ["loadDocuments"] = "true"
        }, Context, TestContext.Current.CancellationToken);
        var item = Assert.Single(CodeInfoResults.Parse(exchange.ResponseBody)!.Items);
        Assert.Equal(full, item.CisInfo!.RequestedCis);
        Assert.Equal(raw, item.OriginalCode);
        Assert.NotNull(item.DocumentHistory);
        Assert.Contains(client.Requests, request => request.Url.Contains("/cises/history?cis=" + Uri.EscapeDataString(full), StringComparison.Ordinal));
        Assert.Equal(2, client.Requests.Count(request => request.Url.EndsWith("/cises/info", StringComparison.Ordinal)));
        Assert.All(exchange.Exchanges!, attempt => Assert.Null(attempt.Exchanges));
        Assert.All(exchange.Exchanges!, attempt => Assert.Equal("true", attempt.ResponseHeaders["X-CRPT-Workbench-Mock"]));
    }

    private sealed class RecordingMockClient : ITrueApiClient
    {
        private readonly MockTrueApiClient _inner = new();
        public Uri BaseAddress => _inner.BaseAddress;
        public System.Collections.Concurrent.ConcurrentBag<IntegrationRequest> Requests { get; } = [];
        public Task<IntegrationExchange> ExecuteAsync(IntegrationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _inner.ExecuteAsync(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingSgtinIsResolvedOnceAndOriginalIsPreserved(bool bulk)
    {
        var client = new Client(code => code == Full);
        var exchange = await Run(client, Raw, bulk);
        var item = Assert.Single(CodeInfoResults.Parse(exchange.ResponseBody)!.Items);
        Assert.True(CodeInfoResults.IsFound(item));
        Assert.Equal(Full, item.CisInfo!.RequestedCis);
        using var json = JsonDocument.Parse(exchange.ResponseBody!);
        Assert.Equal(Raw, json.RootElement[0].GetProperty("originalCode").GetString());
        Assert.Equal(new[] { Raw, Full }, client.Requests.SelectMany(Codes));
        Assert.Equal(2, exchange.Exchanges!.Count);
        Assert.All(client.Requests, request => Assert.Equal(Context.CorrelationId, request.CorrelationId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingNativeCodeDoesNotTriggerFallback(bool bulk)
    {
        var client = new Client(_ => true);
        var exchange = await Run(client, Raw, bulk);
        Assert.Equal(Raw, Assert.Single(CodeInfoResults.Parse(exchange.ResponseBody)!.Items).CisInfo!.RequestedCis);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task ReusesFoundCanonicalCodeAndReconstructsDuplicatesInInputOrder()
    {
        var client = new Client(code => code == Full, reverse: true, unique: true);
        var exchange = await Run(client, string.Join('\n', Raw, Full, Raw), true);
        var items = CodeInfoResults.Parse(exchange.ResponseBody)!.Items;
        Assert.Equal(3, items.Count);
        Assert.All(items, item => Assert.Equal(Full, item.CisInfo!.RequestedCis));
        Assert.Equal(string.Join('\n', Full, Full, Full), BulkCodeInfoSelection.CopyCodes(items));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task TwoMissesProduceOnlyOneOriginalResult()
    {
        var client = new Client(_ => false);
        var exchange = await Run(client, Raw, false);
        var item = Assert.Single(CodeInfoResults.Parse(exchange.ResponseBody)!.Items);
        Assert.Equal("404", item.ErrorCode);
        Assert.Equal(Raw, item.CisInfo!.RequestedCis);
        Assert.Equal(2, client.Requests.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task FailedFallbackIsNotReportedAsNotFound(int status)
    {
        var client = new Client(_ => false, secondStatus: status);
        var exchange = await Run(client, Raw, true);
        Assert.Equal(status, exchange.StatusCode);
        Assert.Null(CodeInfoResults.Parse(exchange.ResponseBody));
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task AlreadyNormalizedMissingCodeIsNotChanged()
    {
        var client = new Client(_ => false);
        await Run(client, Full, true);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task FallbackRateLimitUsesOnlyTwoRetries()
    {
        var client = new Client(_ => false, secondStatus: 429, subsequentStatus: 429);
        var exchange = await Run(client, Raw, true);
        Assert.Equal(429, exchange.StatusCode);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(Raw, Assert.Single(Codes(client.Requests[0])));
        Assert.All(client.Requests.Skip(1), request => Assert.Equal(Full, Assert.Single(Codes(request))));
        Assert.Equal(4, exchange.Exchanges!.Count);
    }

    [Fact]
    public async Task ContradictoryPrimaryCanonicalAnswerCannotResolveSgtin()
    {
        var client = new Client(code => code == Full, contradictory: true);
        var exchange = await Run(client, string.Join('\n', Raw, Full), true);
        Assert.Equal(502, exchange.StatusCode);
        Assert.Single(client.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedOrContradictoryFallbackAnswerIsRejected(bool unexpected)
    {
        var client = new Client(code => code == Full, contradictory: !unexpected, unexpected: unexpected);
        var exchange = await Run(client, Raw, true);
        Assert.Equal(502, exchange.StatusCode);
        Assert.Equal(2, client.Requests.Count);
    }

    private static Task<IntegrationExchange> Run(ITrueApiClient client, string codes, bool bulk)
    {
        var values = new Dictionary<string, string> { ["codes"] = codes };
        return bulk
            ? new TrueApiBulkCodeInfoHandler(client).ExecuteAsync(values, Context, TestContext.Current.CancellationToken)
            : new TrueApiCodeInfoHandler(client).ExecuteAsync(values, Context, TestContext.Current.CancellationToken);
    }

    private static string[] Codes(IntegrationRequest request) => JsonSerializer.Deserialize<string[]>(request.Body!)!;

    private sealed class Client(Func<string, bool> found, bool reverse = false, bool unique = false,
        int? secondStatus = null, int? subsequentStatus = null, bool contradictory = false, bool unexpected = false) : ITrueApiClient
    {
        public Uri BaseAddress { get; } = new("https://production.trueapi.mock.invalid");
        public List<IntegrationRequest> Requests { get; } = [];
        public Task<IntegrationExchange> ExecuteAsync(IntegrationRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            IEnumerable<string> codes = Codes(request);
            if (unique) codes = codes.Distinct(StringComparer.Ordinal);
            if (reverse) codes = codes.Reverse();
            var items = codes.Select(code => found(code)
                ? new CodeInfoItem(new CisInfo { RequestedCis = unexpected ? code + "X" : code, Cis = contradictory ? code + "X" : code, Status = "INTRODUCED" })
                : new CodeInfoItem(new CisInfo { RequestedCis = code, Cis = code }, "404", "КИ не найден")).ToArray();
            var status = Requests.Count >= 3 && subsequentStatus is { } later ? later : Requests.Count == 2 && secondStatus is { } failure ? failure : items.Any(CodeInfoResults.IsFound) ? 200 : 404;
            return Task.FromResult(new IntegrationExchange(status, request.Method, request.Url, request.Headers,
                request.Body, new Dictionary<string, string>(), status is 200 or 404 ? JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : "{}", TimeSpan.FromMilliseconds(1)));
        }
    }
}
