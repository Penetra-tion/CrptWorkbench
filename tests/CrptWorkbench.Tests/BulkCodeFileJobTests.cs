using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using CrptWorkbench.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class BulkCodeFileJobTests
{
    [Fact]
    public async Task SgtinFallbackPersistsCanonicalCodesOriginalsAndDuplicateCounts()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        const string raw = "046000000000005ABCDE";
        const string full = "0104600000000000215ABCDE";
        var payload = Encoding.UTF8.GetBytes(raw + "\u001D91CRYPTO\n" + full + "\n" + raw);
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "sgtin.txt", payload.Length, source, ct);
        var client = new SgtinClient(raw);
        await fixture.Processor(client).ProcessNextAsync(ct);
        var completed = (await fixture.Service.GetAsync(DemoProfile, job.Id, ct))!;
        Assert.Equal("Completed", completed.State);
        Assert.Equal(3, completed.CodesCompleted);
        Assert.Equal(3, completed.CodesFound);
        Assert.Equal(0, completed.CodeErrors);
        Assert.Single(client.Requests); // The complete KI was found in the first response and reused.
        var entries = await fixture.Files.ReadEntriesPageAsync(job.Id, completed.NextBatchNumber, null, cancellationToken: ct);
        Assert.Equal(new[] { full, full, full }, entries.Items.Select(entry => entry.Code));
        Assert.Equal(new string?[] { raw, null, raw }, entries.Items.Select(entry => entry.OriginalCode));
        Assert.All(entries.Items, entry => Assert.True(entry.OwnerKnown));
        var reopened = new BulkCodeFileStore(fixture.DirectoryPath);
        var persisted = await reopened.ReadEntriesPageAsync(job.Id, completed.NextBatchNumber, null, cancellationToken: ct);
        Assert.Equal(entries.Items, persisted.Items);
        var exported = new List<string>();
        await foreach (var code in reopened.ReadCodesAsync(job.Id, completed.NextBatchNumber, new HashSet<string>(), ct)) exported.Add(code);
        Assert.Equal(new[] { full, full, full }, exported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SgtinFallbackPauseOrAccessDenialKeepsBatchResumable(bool denyAccess)
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        const string raw = "046000000000005ABCDE";
        var bytes = Encoding.UTF8.GetBytes(raw);
        await using var source = new MemoryStream(bytes);
        var job = await fixture.Service.UploadAsync(DemoProfile, "sgtin-pause.txt", bytes.Length, source, ct);
        var client = new SgtinClient(raw, secondStatus: denyAccess ? 401 : null,
            afterFirst: denyAccess ? null : () => fixture.Service.PauseAsync(DemoProfile, job.Id, ct));
        await fixture.Processor(client).ProcessNextAsync(ct);
        var paused = (await fixture.Service.GetAsync(DemoProfile, job.Id, ct))!;
        Assert.Equal("Paused", paused.State);
        Assert.Equal(0, paused.CodesCompleted);
        Assert.Equal(0, paused.FailedBatches);
        Assert.False(fixture.Files.FragmentExists(job.Id, 0));
        Assert.Equal(denyAccess ? 2 : 1, client.Requests.Count);
        await fixture.Service.ResumeAsync(DemoProfile, job.Id, ct);
        await fixture.Processor(new SgtinClient(raw)).ProcessNextAsync(ct);
        Assert.Equal("Completed", (await fixture.Service.GetAsync(DemoProfile, job.Id, ct))!.State);
        Assert.Equal(1, fixture.Files.FragmentSummary(job.Id, 0).Found);
    }

    private sealed class SgtinClient(string raw, int? secondStatus = null, Func<Task>? afterFirst = null) : ITrueApiClient
    {
        public Uri BaseAddress { get; } = new("https://production.trueapi.mock.invalid");
        public List<IntegrationRequest> Requests { get; } = [];
        public async Task<IntegrationExchange> ExecuteAsync(IntegrationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var codes = JsonSerializer.Deserialize<string[]>(request.Body!)!;
            var items = codes.Select(code => code == raw
                ? new CodeInfoItem(new CisInfo { RequestedCis = code, Cis = code }, "404", "КИ не найден")
                : new CodeInfoItem(new CisInfo { RequestedCis = code, Cis = code, Status = "INTRODUCED", OwnerInn = "7700000000" })).ToArray();
            if (Requests.Count == 1 && afterFirst is not null) await afterFirst();
            return new(Requests.Count == 2 && secondStatus is { } status ? status : items.Any(CodeInfoResults.IsFound) ? 200 : 404,
                request.Method, request.Url, request.Headers, request.Body, new Dictionary<string, string>(),
                JsonSerializer.Serialize(items, new JsonSerializerOptions(JsonSerializerDefaults.Web)), TimeSpan.FromMilliseconds(1));
        }
    }

    [Fact]
    public async Task SerialNumberBracketSequencesAreSentWithoutRejection()
    {
        await using var fixture = await Fixture.CreateAsync();
        string[] codes = ["0104607167620070215ZsCJggFr(01)", "0104607167626157215a9rD(21)KcO*"];
        var payload = Encoding.UTF8.GetBytes(string.Join('\n', codes));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "serial-brackets.txt", payload.Length, source, TestContext.Current.CancellationToken);
        var client = new FakeClient();
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(codes, client.Requests.SelectMany(request => JsonSerializer.Deserialize<string[]>(request.Body!)!));
        Assert.Empty((await fixture.Service.RejectedPageAsync(DemoProfile, job.Id, cancellationToken: TestContext.Current.CancellationToken)).Items);
    }

    private static readonly Guid DemoProfile = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherProfile = Guid.NewGuid();
    private static readonly CrptIntegrationOptions MockOptions = new() { Mode = CrptIntegrationMode.Mock };
    private static string Code(int number) => $"010460000000000021{number:D12}";

    [Fact]
    public async Task AddingPreparedBatchPreservesCancellationRequest()
    {
        await using var fixture = await Fixture.CreateAsync();
        var payload = Encoding.UTF8.GetBytes(Code(1));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "cancel-during-prepare.txt", payload.Length, source, TestContext.Current.CancellationToken);
        await fixture.Service.CancelAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken);
        await fixture.Jobs.AddBatchAsync(new BulkCodeBatch
        {
            JobId = job.Id, Number = 0, StartOffset = 0, EndOffset = payload.Length, CodeCount = 1
        }, 1, TestContext.Current.CancellationToken);

        Assert.Equal("CancelRequested", (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!.State);
        var client = new FakeClient();
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Empty(client.Requests);
        Assert.Equal("Canceled", (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task StatusCountsAddLateFragmentsExactlyOnce()
    {
        await using var fixture = await Fixture.CreateAsync();
        var payload = Encoding.UTF8.GetBytes(Code(1) + "\n" + Code(2));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "out-of-order.txt", payload.Length, source, TestContext.Current.CancellationToken);
        for (var number = 0; number < 2; number++)
            await fixture.Jobs.AddBatchAsync(new BulkCodeBatch
            {
                JobId = job.Id, Number = number, StartOffset = number, EndOffset = number + 1, CodeCount = 1
            }, number + 1, TestContext.Current.CancellationToken);
        await fixture.Files.WriteFragmentAsync(job.Id, 1, [("INTRODUCED", Code(2))], 1, 0, TestContext.Current.CancellationToken);
        Assert.Equal(1, (await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken)).GetValueOrDefault("INTRODUCED"));
        await fixture.Files.WriteFragmentAsync(job.Id, 0, [("APPLIED_NOT_PAID", Code(1))], 1, 0, TestContext.Current.CancellationToken);
        var counts = await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken);
        Assert.Equal(1, counts.GetValueOrDefault("INTRODUCED"));
        Assert.Equal(1, counts.GetValueOrDefault("APPLIED_NOT_PAID"));
        Assert.Equal(counts, await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StatusCountsMatchExportAndStayWithinProfile()
    {
        await using var fixture = await Fixture.CreateAsync();
        var payload = Encoding.UTF8.GetBytes(Code(1) + "\n" + Code(2) + "\n" + Code(3));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "count.txt", payload.Length, source, TestContext.Current.CancellationToken);
        await fixture.Jobs.AddBatchAsync(new BulkCodeBatch
        {
            JobId = job.Id, Number = 0, StartOffset = 0, EndOffset = payload.Length, CodeCount = 3
        }, 3, TestContext.Current.CancellationToken);
        await fixture.Files.WriteFragmentAsync(job.Id, 0,
            [("INTRODUCED", Code(1)), ("APPLIED_NOT_PAID", Code(2)), ("INTRODUCED", Code(3))],
            3, 0, TestContext.Current.CancellationToken);
        await fixture.Jobs.CompleteBatchAsync(job.Id, 0, 3, 0, TestContext.Current.CancellationToken);
        await fixture.Jobs.SetJobStateAsync(DemoProfile, job.Id, "Completed", null, TestContext.Current.CancellationToken);

        var counts = await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken);
        foreach (var statuses in new[]
        {
            new HashSet<string>(), new HashSet<string> { "INTRODUCED" },
            new HashSet<string> { "INTRODUCED", "APPLIED_NOT_PAID" }, new HashSet<string> { "EMITTED" }
        })
        {
            var exported = new List<string>();
            await foreach (var code in fixture.Service.ExportAsync(DemoProfile, job.Id, statuses, TestContext.Current.CancellationToken))
                exported.Add(code);
            var expectedCount = statuses.Count == 0 ? counts.Values.Sum() : statuses.Sum(status => counts.GetValueOrDefault(status));
            Assert.Equal(expectedCount, exported.Count);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.CountCodesByStatusAsync(OtherProfile, job.Id, TestContext.Current.CancellationToken));
        Assert.Equal([Code(1), Code(3)], await fixture.Service.PreviewAsync(DemoProfile, job.Id,
            new HashSet<string> { "INTRODUCED" }, TestContext.Current.CancellationToken));
        Assert.Equal([Code(1), Code(2), Code(3)], await fixture.Service.PreviewAsync(DemoProfile, job.Id,
            new HashSet<string>(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PreviewAsync(OtherProfile, job.Id,
            new HashSet<string> { "INTRODUCED" }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PreparedSqlJobDoesNotRunUntilExplicitStart()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bytes = Encoding.UTF8.GetBytes(Code(1) + "\n");
        await using var source = new MemoryStream(bytes);
        var job = await fixture.Service.PrepareAsync(DemoProfile, bytes.Length, source, TestContext.Current.CancellationToken);
        Assert.Equal("Ready", job.State);
        Assert.Null(await fixture.Jobs.NextRunnableAsync(CrptIntegrationMode.Mock, TestContext.Current.CancellationToken));
        Assert.False(await fixture.Service.StartReadyAsync(OtherProfile, job.Id, TestContext.Current.CancellationToken));
        Assert.True(await fixture.Service.StartReadyAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken));
        Assert.False(await fixture.Service.StartReadyAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken));
        Assert.NotNull(await fixture.Jobs.NextRunnableAsync(CrptIntegrationMode.Mock, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LargeFileUploadStaysOutOfTheFormAndIsProfileScoped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var line = Encoding.UTF8.GetBytes(Code(1) + "\n");
        const long size = 64_000_000;
        await using var source = new PatternStream(line, size);
        var job = await fixture.Service.UploadAsync(DemoProfile, "codes.txt", size, source, TestContext.Current.CancellationToken);

        Assert.True(job.FileBytes > 10_000_000);
        Assert.InRange(source.LargestRead, 1, 1024 * 1024);
        Assert.Equal(size, fixture.Files.SourceLength(job.Id));
        Assert.Null(await fixture.Service.GetAsync(OtherProfile, job.Id, TestContext.Current.CancellationToken));
        Assert.Empty(await fixture.Service.ListAsync(OtherProfile, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in fixture.Service.ExportAsync(OtherProfile, job.Id, new HashSet<string> { "INTRODUCED" }, TestContext.Current.CancellationToken)) { }
        });
    }

    [Fact]
    public async Task FailedBatchCanBeRetriedWithoutResendingCompletedBatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var codes = Enumerable.Range(1, 1001).Select(Code).ToArray();
        var payload = Encoding.UTF8.GetBytes(string.Join('\n', codes));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "batch.txt", payload.Length, source, TestContext.Current.CancellationToken);
        var client = new FakeClient(failSecondOnce: true);

        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        var partial = (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Partial", partial.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PreviewAsync(DemoProfile, job.Id,
            new HashSet<string> { "INTRODUCED" }, TestContext.Current.CancellationToken));
        Assert.Equal(1000, partial.CodesCompleted);
        Assert.Equal(1, partial.FailedBatches);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(1000, (await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken)).GetValueOrDefault("INTRODUCED"));

        await fixture.Service.RetryAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken);
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        var completed = (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Completed", completed.State);
        Assert.Equal(1001, completed.CodesCompleted);
        var preview = new List<string>();
        FilePageCursor? cursor = null;
        do
        {
            var page = await fixture.Service.PreviewPageAsync(DemoProfile, job.Id,
                new HashSet<string> { "INTRODUCED" }, cursor, TestContext.Current.CancellationToken);
            Assert.InRange(page.Items.Count, 1, 100);
            preview.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(codes, preview);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PreviewPageAsync(Guid.NewGuid(), job.Id,
            new HashSet<string> { "INTRODUCED" }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal(1001, (await fixture.Service.CountCodesByStatusAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken)).GetValueOrDefault("INTRODUCED"));
        Assert.All(client.Requests, request => Assert.InRange(JsonSerializer.Deserialize<string[]>(request.Body!)!.Length, 1, 1000));
        Assert.All(client.Requests, request =>
        {
            Assert.Equal(TrueApiBulkCodeInfoHandler.OperationId, request.OperationId);
            Assert.EndsWith("/cises/info", request.Url);
            Assert.Equal(DemoProfile, request.Authentication?.ProfileId);
            Assert.Equal(request.CorrelationId, request.Headers["X-Correlation-Id"]);
        });
        var exported = new List<string>();
        await foreach (var code in fixture.Service.ExportAsync(DemoProfile, job.Id, new HashSet<string> { "INTRODUCED" }, TestContext.Current.CancellationToken)) exported.Add(code);
        Assert.Equal(codes, exported);

        var summary = await new ApiRequestLogRepository(fixture.Factory).GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(summary);
        Assert.DoesNotContain(Code(1), summary.ResponseBody);
        Assert.Null(summary.ExchangesJson);
    }

    [Fact]
    public async Task CompletedFragmentSurvivesRestartAndCancellationIsScoped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var payload = Encoding.UTF8.GetBytes(Code(1));
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "one.txt", payload.Length, source, TestContext.Current.CancellationToken);
        var batch = new BulkCodeBatch { JobId = job.Id, Number = 0, StartOffset = 0, EndOffset = payload.Length, CodeCount = 1 };
        await fixture.Jobs.AddBatchAsync(batch, 1, TestContext.Current.CancellationToken);
        await fixture.Files.WriteFragmentAsync(job.Id, 0, [("INTRODUCED", Code(1))], 1, 0, TestContext.Current.CancellationToken);
        var client = new FakeClient();

        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Empty(client.Requests);
        Assert.Equal("Completed", (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!.State);

        await using var another = new MemoryStream(payload);
        var toCancel = await fixture.Service.UploadAsync(DemoProfile, "cancel.txt", payload.Length, another, TestContext.Current.CancellationToken);
        await fixture.Service.CancelAsync(OtherProfile, toCancel.Id, TestContext.Current.CancellationToken);
        Assert.Equal("Queued", (await fixture.Service.GetAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken))!.State);
        await fixture.Service.CancelAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken);
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Canceled", (await fixture.Service.GetAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken))!.State);
        await fixture.Service.DeleteAsync(OtherProfile, toCancel.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(await fixture.Service.GetAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken));
        await fixture.Service.DeleteAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken);
        Assert.Null(await fixture.Service.GetAsync(DemoProfile, toCancel.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidRowsAreSkippedBeforeNetworkAndConcurrentBatchesStayBounded()
    {
        await using var fixture = await Fixture.CreateAsync();
        var invalid = Encoding.UTF8.GetBytes(Code(1) + "\n010460000000000021DEMO#00000001\n");
        await using var invalidSource = new MemoryStream(invalid);
        var badJob = await fixture.Service.UploadAsync(DemoProfile, "bad.txt", invalid.Length, invalidSource, TestContext.Current.CancellationToken);
        var client = new FakeClient();
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Completed", (await fixture.Service.GetAsync(DemoProfile, badJob.Id, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(new[] { Code(1) }, JsonSerializer.Deserialize<string[]>(Assert.Single(client.Requests).Body!));
        client.Requests.Clear();
        var rejected = await fixture.Service.RejectedPageAsync(DemoProfile, badJob.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("Строка 2:", Assert.Single(rejected.Items));
        Assert.Contains("DEMO#", rejected.Items[0]);

        var codes = Enumerable.Range(1, 5000).Select(Code);
        var data = Encoding.UTF8.GetBytes(string.Join('\n', codes));
        await using var source = new MemoryStream(data);
        var job = await fixture.Service.UploadAsync(DemoProfile, "five-thousand.txt", data.Length, source, TestContext.Current.CancellationToken);
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Completed", (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(5, client.Requests.Count);
        Assert.InRange(client.PeakConcurrent, 1, 4);
        Assert.All(client.Requests, request => Assert.InRange(JsonSerializer.Deserialize<string[]>(request.Body!)!.Length, 1, 1000));
    }

    [Fact]
    public async Task RejectedRowsArePagedDurableAndProfileScopedWithoutLosingValidCodes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var rows = Enumerable.Range(1, 250).Select(i => "bad#" + i).ToList();
        rows.Insert(100, Code(1));
        rows.Add(new string('X', 10000));
        rows.Add(Code(2));
        var bytes = Encoding.UTF8.GetBytes("\uFEFF" + string.Join("\r\n", rows));
        await using var source = new MemoryStream(bytes);
        var job = await fixture.Service.UploadAsync(DemoProfile, "invalid.txt", bytes.Length, source, TestContext.Current.CancellationToken);
        var client = new FakeClient();
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        var completed = (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Completed", completed.State);
        Assert.Equal(rows.Count, completed.LinesRead);
        Assert.Equal(bytes.Length, completed.NextOffset);
        Assert.Equal(2, completed.CodesCompleted);
        Assert.Equal(new[] { Code(1), Code(2) }, JsonSerializer.Deserialize<string[]>(Assert.Single(client.Requests).Body!));
        var restarted = new BulkCodeFileService(fixture.Jobs, fixture.Files, new ProfileRepository(fixture.Factory), MockOptions);
        var first = await restarted.RejectedPageAsync(DemoProfile, job.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(100, first.Items.Count);
        var second = await restarted.RejectedPageAsync(DemoProfile, job.Id, first.NextCursor, TestContext.Current.CancellationToken);
        Assert.Equal(100, second.Items.Count);
        var third = await restarted.RejectedPageAsync(DemoProfile, job.Id, second.NextCursor, TestContext.Current.CancellationToken);
        Assert.Equal(51, third.Items.Count);
        Assert.Null(third.NextCursor);
        Assert.Contains("Строка 252:", third.Items[^1]);
        Assert.Contains("сокращено", third.Items[^1]);
        Assert.DoesNotContain(Code(1), string.Join('\n', first.Items.Concat(second.Items).Concat(third.Items)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RejectedPageAsync(OtherProfile, job.Id, cancellationToken: TestContext.Current.CancellationToken));
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task InvalidUtf8AndInvalidOnlyBatchesDoNotSendRequestsOrLoseFollowingRows()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Repeat("#", 1000)) + "\n")
            .Concat(new byte[] { 0xff, 0x0a }).Concat(Encoding.UTF8.GetBytes(Code(1))).ToArray();
        await using var source = new MemoryStream(bytes);
        var job = await fixture.Service.UploadAsync(DemoProfile, "invalid-utf8.txt", bytes.Length, source, TestContext.Current.CancellationToken);
        var client = new FakeClient();
        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);
        var completed = (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal("Completed", completed.State);
        Assert.Equal(1002, completed.LinesRead);
        Assert.Equal(1, completed.CodesCompleted);
        Assert.Equal(new[] { Code(1) }, JsonSerializer.Deserialize<string[]>(Assert.Single(client.Requests).Body!));
        FilePageCursor? cursor = null;
        var rejected = new List<string>();
        do
        {
            var page = await fixture.Service.RejectedPageAsync(DemoProfile, job.Id, cursor, TestContext.Current.CancellationToken);
            rejected.AddRange(page.Items); cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(1001, rejected.Count);
        Assert.Contains("UTF-8", rejected[^1]);
    }

    [Fact]
    public async Task FileCodesAreTrimmedAfterGroupSeparatorBeforeRequest()
    {
        await using var fixture = await Fixture.CreateAsync();
        var code = Code(1);
        var payload = Encoding.UTF8.GetBytes(code + "\u001D91CRYPTO");
        await using var source = new MemoryStream(payload);
        var job = await fixture.Service.UploadAsync(DemoProfile, "gs.txt", payload.Length, source, TestContext.Current.CancellationToken);
        var client = new FakeClient();

        await fixture.Processor(client).ProcessNextAsync(TestContext.Current.CancellationToken);

        Assert.Equal("Completed", (await fixture.Service.GetAsync(DemoProfile, job.Id, TestContext.Current.CancellationToken))!.State);
        var request = Assert.Single(client.Requests);
        Assert.Equal([code], Assert.IsType<string[]>(JsonSerializer.Deserialize<string[]>(request.Body!)));
    }

    [Fact]
    public async Task ProcessorPersistsOwnerEvidenceIncludingExplicitlyMissingOwner()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(Code(1) + "\n" + Code(2));
        await using var source = new MemoryStream(bytes);
        var job = await fixture.Service.UploadAsync(DemoProfile, "owners.txt", bytes.Length, source, ct);
        await fixture.Processor(new FakeClient(ownerInn: "7700000000")).ProcessNextAsync(ct);
        var page = await fixture.Files.ReadEntriesPageAsync(job.Id, 1, null, cancellationToken: ct);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, item => Assert.True(item.OwnerKnown));
        Assert.All(page.Items, item => Assert.Equal("7700000000", item.OwnerInn));

        await using var missingSource = new MemoryStream(bytes);
        var missing = await fixture.Service.UploadAsync(DemoProfile, "missing-owner.txt", bytes.Length, missingSource, ct);
        await fixture.Processor(new FakeClient()).ProcessNextAsync(ct);
        var missingPage = await fixture.Files.ReadEntriesPageAsync(missing.Id, 1, null, cancellationToken: ct);
        Assert.All(missingPage.Items, item => { Assert.True(item.OwnerKnown); Assert.Null(item.OwnerInn); });
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory;
        public string DirectoryPath => _directory;
        public PooledDbContextFactory<WorkbenchDbContext> Factory { get; }
        public BulkCodeJobRepository Jobs { get; }
        public BulkCodeFileStore Files { get; }
        public BulkCodeFileService Service { get; }

        private Fixture(string directory, PooledDbContextFactory<WorkbenchDbContext> factory)
        {
            _directory = directory;
            Factory = factory;
            Jobs = new(factory);
            Files = new(directory);
            Service = new(Jobs, Files, new ProfileRepository(factory), MockOptions);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "crpt-bulk-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var factory = new PooledDbContextFactory<WorkbenchDbContext>(new DbContextOptionsBuilder<WorkbenchDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory, "test.db")}").Options);
            await DatabaseInitializer.InitializeAsync(factory, TestContext.Current.CancellationToken);
            return new(directory, factory);
        }

        public BulkCodeJobProcessor Processor(ITrueApiClient client) =>
            new(Jobs, Files, new ProfileRepository(Factory), client, new ApiRequestLogRepository(Factory), MockOptions);

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClient(bool failSecondOnce = false, string? ownerInn = null) : ITrueApiClient
    {
        private int _secondAttempts;
        private int _active;
        private int _peak;
        public int PeakConcurrent => _peak;
        public Uri BaseAddress { get; } = new("https://production.trueapi.mock.invalid");
        public ConcurrentBag<IntegrationRequest> Requests { get; } = [];
        public async Task<IntegrationExchange> ExecuteAsync(IntegrationRequest request, CancellationToken cancellationToken = default)
        {
            var active = Interlocked.Increment(ref _active);
            if (active > _peak) _peak = active;
            try
            {
                Requests.Add(request);
                var codes = JsonSerializer.Deserialize<string[]>(request.Body!)!;
                var status = failSecondOnce && codes.Length == 1 && Interlocked.Increment(ref _secondAttempts) == 1 ? 503 : 200;
                var body = JsonSerializer.Serialize(codes.Select(code => new CodeInfoItem(new CisInfo
                {
                    RequestedCis = code, Cis = code, Status = "INTRODUCED", OwnerInn = ownerInn
                })));
                await Task.Delay(2, cancellationToken);
                return new IntegrationExchange(status, request.Method, request.Url, request.Headers, request.Body,
                    new Dictionary<string, string>(), body, TimeSpan.Zero);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class PatternStream(byte[] pattern, long length) : Stream
    {
        private long _position;
        public int LargestRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = (int)Math.Min(count, length - _position);
            LargestRead = Math.Max(LargestRead, count);
            for (var i = 0; i < take; i++) buffer[offset + i] = pattern[(_position + i) % pattern.Length];
            _position += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = (int)Math.Min(buffer.Length, length - _position);
            LargestRead = Math.Max(LargestRead, buffer.Length);
            for (var i = 0; i < take; i++) buffer.Span[i] = pattern[(_position + i) % pattern.Length];
            _position += take;
            return ValueTask.FromResult(take);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
