using CrptWorkbench.Domain;
using CrptWorkbench.Infrastructure;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class ListComparisonTests
{
    [Fact]
    public async Task CountsDuplicatesAndKeepsCommonCountDifferenceSeparate()
    {
        using var store = new ListComparisonStore(Path.Combine(Path.GetTempPath(), "comparison-tests-" + Guid.NewGuid().ToString("N")));
        var scope = new ComparisonScope(Guid.NewGuid(), CrptIntegrationMode.Mock, "test-tab");
        using var a = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("a\na\nb\nc\n"));
        using var b = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("a\nb\nb\nd\n"));
        var ct = TestContext.Current.CancellationToken;
        var sa = await store.UploadAsync(scope, "a.txt", a, ct);
        var sb = await store.UploadAsync(scope, "b.txt", b, ct);
        var job = await store.StartAsync(scope, sa.Id, new(), sb.Id, new(), ComparisonMode.Exact, ct);
        await store.ProcessNextAsync(ct);
        var result = await store.GetAsync(scope, job, ct);
        Assert.Equal("Completed", result!.State);
        Assert.False(result.Equal);
        Assert.Equal(1, result.Counts[ComparisonGroup.OnlyA]);
        Assert.Equal(2, result.Counts[ComparisonGroup.Common]);
        var rows = await store.PageAsync(scope, job, ComparisonGroup.DifferentCount, null, ct);
        Assert.Equal(new[] { new ComparisonRow("a", 2, 1), new ComparisonRow("b", 1, 2) }, rows.Items);
    }

    [Theory]
    [InlineData(ComparisonMode.Exact, false)]
    [InlineData(ComparisonMode.BeforeGs, true)]
    public async Task BeforeGsChangesOnlyRealSeparatorAndPreservesCaseSpaces(ComparisonMode mode, bool equal)
    {
        using var f = new Fixture();
        var id = await f.Compare("\ufeff a \r\na\u001dcrypto-A\nA\na\\u001Dliteral\n", " a \na\u001dcrypto-B\nA\na\\u001Dliteral\n", mode);
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal(equal, status!.Equal);
        Assert.Equal(mode, status.Mode);
        Assert.Equal(4, status.RowsA);
    }

    [Fact]
    public async Task EmptyListsAndSkippedLinesAreExplicit()
    {
        using var f = new Fixture();
        var id = await f.Compare(" \n\t\r\n", "");
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.True(status!.Equal);
        Assert.Equal(2, status.SkippedA);
        Assert.Equal(0, status.RowsA);
    }

    [Fact]
    public async Task CsvSelectedColumnHeaderEscapedQuotesAndQuotedDelimiter()
    {
        using var f = new Fixture();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("other;code\r\nignored;\"a;b\"\r\nignored;\"a\"\"b\"\r\n"));
        var source = await f.Store.UploadAsync(f.Scope, "a.csv", input, f.Ct);
        var options = new ComparisonSourceOptions("csv", Column: 2, SkipHeader: true);
        var inspection = await f.Store.InspectAsync(f.Scope, source.Id, options, f.Ct);
        Assert.Null(inspection.Error);
        Assert.Equal(new[] { "a;b", "a\"b" }, inspection.Preview);
        var b = await f.Upload("a;b\na\"b\n");
        var id = await f.Store.StartAsync(f.Scope, source.Id, options, b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.True((await f.Store.GetAsync(f.Scope, id, f.Ct))!.Equal);
    }

    [Theory]
    [InlineData("\"unterminated", "csv")]
    [InlineData("\"multi\nline\"", "csv")]
    [InlineData("has\0nul", "txt")]
    public async Task MalformedRecordsFailWithoutPartialResults(string value, string format)
    {
        using var f = new Fixture();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(value));
        var a = await f.Store.UploadAsync(f.Scope, "a." + format, input, f.Ct);
        var b = await f.Upload("a");
        var id = await f.Store.StartAsync(f.Scope, a.Id, new(format), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal("Failed", status!.State);
        Assert.NotNull(status.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.PageAsync(f.Scope, id, ComparisonGroup.Common, null, f.Ct));
    }

    [Fact]
    public async Task BadUtf8FailsInsteadOfReplacingBytes()
    {
        using var f = new Fixture();
        using var input = new MemoryStream([0xc3, 0x28]);
        var a = await f.Store.UploadAsync(f.Scope, "a.txt", input, f.Ct);
        var b = await f.Upload("");
        var id = await f.Store.StartAsync(f.Scope, a.Id, new(), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.Equal("Failed", (await f.Store.GetAsync(f.Scope, id, f.Ct))!.State);
    }

    [Fact]
    public async Task PagingAndExportsAreCompleteAndScopeProtected()
    {
        using var f = new Fixture();
        var id = await f.Compare(string.Join('\n', Enumerable.Range(0, 250).Select(i => $"code{i:D3}")), "");
        string? cursor = null; var all = new List<ComparisonRow>();
        do
        {
            var page = await f.Store.PageAsync(f.Scope, id, ComparisonGroup.OnlyA, cursor, f.Ct);
            all.AddRange(page.Items); cursor = page.NextCursor;
            Assert.Equal(250, page.Total);
        } while (cursor is not null);
        Assert.Equal(250, all.Count);
        using var output = new MemoryStream();
        await f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.OnlyA, false, output, f.Ct);
        Assert.Equal(250, Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Null(await f.Store.GetAsync(f.Scope with { ProfileId = Guid.NewGuid() }, id, f.Ct));
        Assert.Null(await f.Store.GetAsync(f.Scope with { Mode = CrptIntegrationMode.Production }, id, f.Ct));
        Assert.Null(await f.Store.GetAsync(f.Scope with { TabId = "other" }, id, f.Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.WriteExportAsync(f.Scope with { TabId = "other" }, id, ComparisonGroup.OnlyA, false, output, f.Ct));
    }

    [Fact]
    public async Task CsvExportsQuantitiesAndQuotedValues()
    {
        using var f = new Fixture();
        var id = await f.Compare("a;b\na;b\n", "a;b\n");
        using var output = new MemoryStream();
        await f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.DifferentCount, true, output, f.Ct);
        Assert.Contains("\"a;b\";2;1;1", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData("=1+1", true)]
    [InlineData("+SUM(1)", true)]
    [InlineData("-1", true)]
    [InlineData("@SUM(1)", true)]
    [InlineData(" \t=1+1", true)]
    [InlineData("\u001d=1+1", true)]
    [InlineData("code=1+1", false)]
    [InlineData("'=1+1", false)]
    public async Task CsvFormulaPrefixesArePresentationOnlyAndTxtKeepsExactKey(string value, bool escaped)
    {
        using var f = new Fixture();
        var id = await f.Compare(value, "");
        var rows = await f.Store.PageAsync(f.Scope, id, ComparisonGroup.OnlyA, null, f.Ct);
        Assert.Equal(value, Assert.Single(rows.Items).Key);
        using var txt = new MemoryStream();
        await f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.OnlyA, false, txt, f.Ct);
        Assert.Equal(value + Environment.NewLine, Encoding.UTF8.GetString(txt.ToArray()));
        using var csv = new MemoryStream();
        await f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.OnlyA, true, csv, f.Ct);
        var expected = (escaped ? "'" : "") + value;
        Assert.Contains($"\"{expected}\";1;0;1", Encoding.UTF8.GetString(csv.ToArray()));
    }

    [Fact]
    public async Task ExpiryRemovesFilesAndDoesNotLeaveDeadJobs()
    {
        var time = new FakeTime();
        using var f = new Fixture(time);
        var id = await f.Compare("a", "b");
        time.Now += TimeSpan.FromHours(25);
        Assert.Null(await f.Store.GetAsync(f.Scope, id, f.Ct));
        await f.Store.MaintainAsync(f.Ct);
        Assert.Empty(Directory.EnumerateFiles(f.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CancelQueuedAndClearReleasesAllSources()
    {
        using var f = new Fixture();
        var a = await f.Upload("a"); var b = await f.Upload("b");
        var id = await f.Store.StartAsync(f.Scope, a, new(), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.CancelAsync(f.Scope, id, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.Equal("Canceled", (await f.Store.GetAsync(f.Scope, id, f.Ct))!.State);
        await f.Store.ClearAsync(f.Scope, id, f.Ct);
        Assert.Null(await f.Store.GetAsync(f.Scope, id, f.Ct));
        Assert.Empty(Directory.EnumerateFiles(f.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task XlsxSharedInlineTextSheetAndColumnSelectionDecodeOnlyOnce()
    {
        using var f = new Fixture();
        using var input = Xlsx("<row r=\"1\"><c r=\"A1\"><v>123</v></c><c r=\"B1\" t=\"s\"><v>0</v></c></row><row r=\"2\"><c r=\"B2\" t=\"inlineStr\"><is><t>_x005F_x001D_</t></is></c></row>", "<si><t>code_x001D_crypto</t></si>");
        var source = await f.Store.UploadAsync(f.Scope, "a.xlsx", input, f.Ct);
        var invalid = await f.Store.InspectAsync(f.Scope, source.Id, new("xlsx"), f.Ct);
        Assert.NotNull(invalid.Error); Assert.Equal(2, invalid.Columns.Count);
        var valid = await f.Store.InspectAsync(f.Scope, source.Id, new("xlsx", "Second", 2), f.Ct);
        Assert.Null(valid.Error);
        Assert.Equal(new[] { "code\u001dcrypto", "_x001D_" }, valid.Preview);
        var b = await f.Upload("code\u001dcrypto\n_x001D_\n");
        var id = await f.Store.StartAsync(f.Scope, source.Id, new("xlsx", "Second", 2), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.True((await f.Store.GetAsync(f.Scope, id, f.Ct))!.Equal);
    }

    [Theory]
    [InlineData("<c r=\"A1\"><v>123</v></c>")]
    [InlineData("<c r=\"A1\" t=\"str\"><f>1+1</f><v>2</v></c>")]
    public async Task XlsxRejectsNumericAndFormulaSelectedCells(string cell)
    {
        using var f = new Fixture();
        using var input = Xlsx("<row r=\"1\">" + cell + "</row>");
        var source = await f.Store.UploadAsync(f.Scope, "a.xlsx", input, f.Ct);
        var empty = await f.Upload("");
        var id = await f.Store.StartAsync(f.Scope, source.Id, new("xlsx"), empty, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.Equal("Failed", (await f.Store.GetAsync(f.Scope, id, f.Ct))!.State);
    }

    [Fact]
    public async Task XlsxImplicitCellReferencesFollowPreviousColumnAndResetEachRow()
    {
        using var f = new Fixture();
        using var input = Xlsx("<row><c t=\"inlineStr\"><is><t>ignore</t></is></c><c t=\"inlineStr\"><is><t>second</t></is></c></row><row><c r=\"A2\" t=\"inlineStr\"><is><t>ignore</t></is></c><c t=\"inlineStr\"><is><t>next</t></is></c></row>");
        var source = await f.Store.UploadAsync(f.Scope, "implicit.xlsx", input, f.Ct);
        var options = new ComparisonSourceOptions("xlsx", Column: 2);
        var inspection = await f.Store.InspectAsync(f.Scope, source.Id, options, f.Ct);
        Assert.Null(inspection.Error);
        Assert.Equal(2, inspection.Columns.Count);
        Assert.Equal(new[] { "second", "next" }, inspection.Preview);
        var b = await f.Upload("second\nnext\n");
        var id = await f.Store.StartAsync(f.Scope, source.Id, options, b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.True((await f.Store.GetAsync(f.Scope, id, f.Ct))!.Equal);
    }

    [Fact]
    public async Task XlsxDimensionExposesSparseColumnsBeyondPreviewRows()
    {
        using var f = new Fixture();
        var rows = string.Concat(Enumerable.Range(1, 20).Select(i => $"<row r=\"{i}\"><c r=\"A{i}\" t=\"inlineStr\"><is><t>first</t></is></c></row>"))
            + "<row r=\"100\"><c r=\"AZ100\" t=\"inlineStr\"><is><t>late</t></is></c></row>";
        using var input = Xlsx(rows, dimension: "A1:AZ100");
        var source = await f.Store.UploadAsync(f.Scope, "sparse.xlsx", input, f.Ct);
        var inspection = await f.Store.InspectAsync(f.Scope, source.Id, new("xlsx"), f.Ct);
        Assert.Null(inspection.Error);
        Assert.Equal(52, inspection.Columns.Count);
        var b = await f.Upload("late\n");
        var id = await f.Store.StartAsync(f.Scope, source.Id, new("xlsx", Column: 52), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.True((await f.Store.GetAsync(f.Scope, id, f.Ct))!.Equal);
    }

    [Fact]
    public async Task CancellationWhileRunningStopsAndHidesPartialResults()
    {
        using var f = new Fixture();
        var a = await f.Upload(string.Concat(Enumerable.Repeat("a\n", 1_000_000)));
        var b = await f.Upload("b\n");
        var id = await f.Store.StartAsync(f.Scope, a, new(), b, new(), ComparisonMode.Exact, f.Ct);
        var processing = f.Store.ProcessNextAsync(f.Ct);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while ((await f.Store.GetAsync(f.Scope, id, f.Ct))!.RowsA < 1000)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Обработка не началась за 20 секунд.");
            await Task.Delay(1, f.Ct);
        }
        await f.Store.CancelAsync(f.Scope, id, f.Ct);
        await processing;
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal("Canceled", status!.State);
        Assert.True(status.RowsA < 1_000_000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.PageAsync(f.Scope, id, ComparisonGroup.OnlyA, null, f.Ct));
    }

    [Fact]
    public async Task MissingSourceFailsWithSafeErrorWithoutPublishingResults()
    {
        using var f = new Fixture();
        var a = await f.Upload("a\n"); var b = await f.Upload("b\n");
        var path = Assert.Single(Directory.EnumerateFiles(f.Root, a.ToString("N") + ".source", SearchOption.AllDirectories));
        File.Delete(path);
        var id = await f.Store.StartAsync(f.Scope, a, new(), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal("Failed", status!.State);
        Assert.NotNull(status.Error);
        Assert.DoesNotContain(f.Root, status.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.PageAsync(f.Scope, id, ComparisonGroup.OnlyA, null, f.Ct));
    }

    [Fact]
    public async Task ClearWaitsUntilActiveDownloadFinishes()
    {
        using var f = new Fixture();
        var id = await f.Compare("a\na\nb\n", "");
        using var output = new PausingStream();
        var export = f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.OnlyA, false, output, f.Ct);
        await output.Started.Task.WaitAsync(f.Ct);
        var clear = f.Store.ClearAsync(f.Scope, id, f.Ct);
        Assert.False(clear.IsCompleted);
        output.Resume.TrySetResult();
        await export; await clear;
        Assert.Equal("a\r\nb\r\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Empty(Directory.EnumerateFiles(f.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RestartDropsResultsAndOldTemporaryFiles()
    {
        using var f = new Fixture();
        var id = await f.Compare("a", "b");
        f.Store.Dispose();
        using var restarted = new ListComparisonStore(f.Root);
        Assert.Null(await restarted.GetAsync(f.Scope, id, f.Ct));
        Assert.Empty(Directory.EnumerateFiles(f.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(4096, "Completed")]
    [InlineData(4097, "Failed")]
    public async Task ValueLengthBoundaryIsExact(int length, string expected)
    {
        using var f = new Fixture();
        var id = await f.Compare(new string('x', length), "");
        Assert.Equal(expected, (await f.Store.GetAsync(f.Scope, id, f.Ct))!.State);
    }

    [Fact]
    public async Task TwoMillionTxtRowsAreCountedWithoutTruncationAndLimitRejectsExtraRow()
    {
        using var f = new Fixture();
        var inputPath = Path.Combine(f.Root, "million.txt");
        await using (var writer = new StreamWriter(inputPath, false, new UTF8Encoding(false)))
            for (var i = 0; i < 1_000_000; i++) await writer.WriteLineAsync($"code{i:D7}".AsMemory(), f.Ct);
        await using var inputA = File.OpenRead(inputPath);
        var a = await f.Store.UploadAsync(f.Scope, "a.txt", inputA, f.Ct);
        await using var inputB = File.OpenRead(inputPath);
        var b = await f.Store.UploadAsync(f.Scope, "b.txt", inputB, f.Ct);
        await inputA.DisposeAsync(); await inputB.DisposeAsync();
        var id = await f.Store.StartAsync(f.Scope, a.Id, new(), b.Id, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal("Completed", status!.State); Assert.True(status.Equal);
        Assert.Equal(1_000_000, status.RowsA); Assert.Equal(1_000_000, status.RowsB);
        Assert.Equal(1_000_000, status.Counts[ComparisonGroup.Common]);
        using var output = new CountingStream();
        await f.Store.WriteExportAsync(f.Scope, id, ComparisonGroup.Common, false, output, f.Ct);
        Assert.Equal(1_000_000, output.Lines);
        await File.AppendAllTextAsync(inputPath, "extra\n", f.Ct);
        await using var inputExtra = File.OpenRead(inputPath);
        var extra = await f.Store.UploadAsync(f.Scope, "extra.txt", inputExtra, f.Ct);
        var over = await f.Store.StartAsync(f.Scope, extra.Id, new(), b.Id, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        Assert.Equal("Failed", (await f.Store.GetAsync(f.Scope, over, f.Ct))!.State);
    }

    [Fact]
    public async Task MillionRowXlsxIsStreamedAndSharedStringCountersAreComplete()
    {
        using var f = new Fixture();
        var inputPath = Path.Combine(f.Root, "million.xlsx");
        using (var output = File.Create(inputPath))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            Add("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Codes\" sheetId=\"1\" r:id=\"r1\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Add("xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>same</t></si></sst>");
            using var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(), new UTF8Encoding(false));
            writer.Write("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            for (var i = 1; i <= 1_000_000; i++) { f.Ct.ThrowIfCancellationRequested(); writer.Write($"<row r=\"{i}\"><c r=\"A{i}\" t=\"s\"><v>0</v></c></row>"); }
            writer.Write("</sheetData></worksheet>");
            void Add(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); w.Write(text); }
        }
        await using var input = File.OpenRead(inputPath);
        var a = await f.Store.UploadAsync(f.Scope, "a.xlsx", input, f.Ct);
        var b = await f.Upload("same\n");
        var id = await f.Store.StartAsync(f.Scope, a.Id, new("xlsx"), b, new(), ComparisonMode.Exact, f.Ct);
        await f.Store.ProcessNextAsync(f.Ct);
        var status = await f.Store.GetAsync(f.Scope, id, f.Ct);
        Assert.Equal("Completed", status!.State); Assert.Equal(1_000_000, status.RowsA);
        var page = await f.Store.PageAsync(f.Scope, id, ComparisonGroup.DifferentCount, null, f.Ct);
        Assert.Equal(new ComparisonRow("same", 1_000_000, 1), Assert.Single(page.Items));
    }

    private sealed class PausingStream : MemoryStream
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(); await Resume.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
    private sealed class CountingStream : Stream
    {
        public long Lines;
        public override void Write(byte[] buffer, int offset, int count) { for (var i = offset; i < offset + count; i++) if (buffer[i] == '\n') Lines++; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { foreach (var c in buffer.Span) if (c == '\n') Lines++; return ValueTask.CompletedTask; }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    internal static MemoryStream Xlsx(string rows, string shared = "", string dimension = "")
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"First\" sheetId=\"1\" r:id=\"r1\"/><sheet name=\"Second\" sheetId=\"2\" r:id=\"r2\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"r2\" Target=\"worksheets/sheet2.xml\"/></Relationships>");
            var dimensions = dimension.Length == 0 ? "" : $"<dimension ref=\"{dimension}\"/>";
            Add("xl/worksheets/sheet1.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" + dimensions + "<sheetData>" + rows + "</sheetData></worksheet>");
            Add("xl/worksheets/sheet2.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" + dimensions + "<sheetData>" + rows + "</sheetData></worksheet>");
            if (shared.Length > 0) Add("xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" + shared + "</sst>");
            void Add(string name, string value) { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(value); }
        }
        stream.Position = 0; return stream;
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Fixture : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "comparison-tests-" + Guid.NewGuid().ToString("N"));
        public readonly ListComparisonStore Store;
        public readonly ComparisonScope Scope = new(Guid.NewGuid(), CrptIntegrationMode.Mock, "test-tab");
        public CancellationToken Ct => TestContext.Current.CancellationToken;
        public Fixture(TimeProvider? time = null) => Store = new(Root, time);
        public async Task<Guid> Upload(string text)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
            return (await Store.UploadAsync(Scope, "source.txt", input, Ct)).Id;
        }
        public async Task<Guid> Compare(string a, string b, ComparisonMode mode = ComparisonMode.Exact)
        {
            var sa = await Upload(a); var sb = await Upload(b);
            var id = await Store.StartAsync(Scope, sa, new(), sb, new(), mode, Ct);
            await Store.ProcessNextAsync(Ct); return id;
        }
        public void Dispose() { Store.Dispose(); Directory.Delete(Root, recursive: true); }
    }
}
