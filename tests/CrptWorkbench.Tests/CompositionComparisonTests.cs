using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using CrptWorkbench.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Data.Common;
using System.Text;
using CrptWorkbench.Web;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class CompositionComparisonTests
{
    [Fact]
    public async Task FindsMovedUnitOnceAndAscendsWithoutExpandingSiblings()
    {
        var db = new Fixture(
            Pack("pallet", null, "box", "other"), Pack("box", "pallet", "group"),
            Pack("group", "box", "inner"), Pack("inner", "group", "unit"),
            Unit("unit", "inner"), Pack("other", "pallet", "sibling"), Unit("sibling", "other"));
        var cz = new Fixture(
            Pack("pallet", null, "box", "other"), Pack("box", "pallet", "group"),
            Pack("group", "box", "inner", "unit"), Pack("inner", "group"),
            Unit("unit", "group"), Pack("other", "pallet", "sibling"), Unit("sibling", "other"));
        var report = await CompositionComparison.CompareAsync(["box", "unit"], db, cz, _ => { }, TestContext.Current.CancellationToken);
        var box = report.Roots[0];
        var moved = Assert.Single(box.Rows, row => row.Status == CompositionStatus.DifferentParent);
        Assert.Equal(("unit", "inner", "group"), (moved.Code, moved.TraceParent, moved.TrueApiParent));
        Assert.Equal(new[] { "unit", "inner", "group", "box", "pallet" }, report.Roots[1].TracePath);
        Assert.DoesNotContain("sibling", db.Requested);
        Assert.DoesNotContain("sibling", cz.Requested);
        Assert.Equal(db.Requested.Count, db.Requested.Distinct().Count());
        Assert.Equal(cz.Requested.Count, cz.Requested.Distinct().Count());
    }

    [Fact]
    public async Task BrokenLinksAndUnavailableSourceDoNotLookLikeAbsence()
    {
        var db = new Fixture(Pack("cycle", "cycle", "cycle"), Unit("broken", "missing"),
            Pack("empty", null), Unit("free", null));
        var cz = new Fixture(Pack("cycle", "cycle", "cycle"), Unit("broken", null),
            Pack("empty", null), Unit("free", null), CompositionNode.Unavailable("unknown", "timeout"),
            Unit("remote", null));
        var report = await CompositionComparison.CompareAsync(
            ["cycle", "broken", "empty", "free", "unknown", "remote", "absent"], db, cz, _ => { }, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { CompositionStatus.Unavailable, CompositionStatus.Unavailable,
            CompositionStatus.Match, CompositionStatus.Match, CompositionStatus.Unavailable,
            CompositionStatus.OnlyTrueApi, CompositionStatus.Missing }, report.Roots.Select(root => root.Status));
    }

    [Fact]
    public async Task MissingChildWithSameParentIsAnUnverifiedComposition()
    {
        var trace = new Fixture(Pack("box", null, "unit"), Unit("unit", "box"));
        var trueApi = new Fixture(Pack("box", null), Unit("unit", "box"));
        var report = await CompositionComparison.CompareAsync(["box"], trace, trueApi, _ => { }, TestContext.Current.CancellationToken);
        Assert.Equal(CompositionStatus.Unavailable, Assert.Single(report.Roots).Status);
        Assert.Equal(CompositionStatus.Unavailable, Assert.Single(report.Roots[0].Rows, row => row.Code == "unit").Status);
    }

    [Fact]
    public async Task ReadsTraceXTablesByContentAndPreservesExactCodeOverAlternative()
    {
        var ct = TestContext.Current.CancellationToken;
        const string shortForm = "04600000000000SERIAL1";
        const string fullForm = "010460000000000021SERIAL1";
        const string box = "000000000000000201";
        const string pallet = "000000000000000200";
        var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync(ct);
        await using var setup = anchor.CreateCommand();
        setup.CommandText = $"""
            CREATE TABLE Products(SGTIN TEXT, PackId TEXT);
            CREATE TABLE Packs(Id TEXT, ParentPackId TEXT);
            INSERT INTO Products VALUES ('{shortForm}', '{box}'), ('{fullForm}', '{pallet}');
            INSERT INTO Packs VALUES ('{box}', '{pallet}'), ('{pallet}', NULL);
            """;
        await setup.ExecuteNonQueryAsync(ct);
        var trace = new TraceXCompositionSource(new FixtureConnection(), TraceXDatabaseProvider.SqlServer, connectionString);
        var nodes = await trace.ReadAsync([shortForm, fullForm, box, pallet], ct);
        Assert.Equal(box, nodes[shortForm].Parent);
        Assert.Equal(pallet, nodes[fullForm].Parent);
        Assert.True(nodes[shortForm].HasDistinctAlternative);
        Assert.Null(nodes[pallet].Parent);
        Assert.False(nodes[box].CompositionKnown);
        var children = await trace.ReadChildrenAsync([box, pallet], ct);
        Assert.Equal([shortForm], children[box]);
        Assert.Equal(new[] { box, fullForm }, children[pallet].Order(StringComparer.Ordinal));
        var report = await CompositionComparison.CompareAsync([shortForm], trace,
            new Fixture(new CompositionNode(fullForm, box, false, []), Pack(box, pallet), Pack(pallet, null)),
            _ => { }, ct);
        Assert.Equal(CompositionStatus.Ambiguous, Assert.Single(report.Roots).Status);
    }

    [Fact]
    public async Task TemporaryJobIsScopedAndExpiresAfterCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FixtureTime();
        var jobs = new CompositionJobs(time);
        var scope = new ComparisonScope(Guid.NewGuid(), CrptIntegrationMode.Mock, "tab-1");
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("000000000000000201\n000000000000000201"));
        var job = await jobs.StartAsync(scope, source, ct);
        Assert.Equal(2, job.Inputs);
        foreach (var other in new[] { scope with { TabId = "tab-2" }, scope with { ProfileId = Guid.NewGuid() },
                     scope with { Mode = CrptIntegrationMode.Production } })
        {
            jobs.Cancel(other, job.Id);
            Assert.Null(jobs.Get(other));
        }
        Assert.Equal(CompositionJobState.Queued, jobs.Get(scope)?.State);
        jobs.Cancel(scope, job.Id);
        Assert.Equal(CompositionJobState.Canceled, jobs.Get(scope)?.State);
        time.Now = time.Now.AddHours(24);
        Assert.Null(jobs.Get(scope));
    }

    private sealed class FixtureTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixtureConnection : ITraceXDbConnectionFactory
    {
        public DbConnection Create(TraceXDatabaseProvider provider, string connectionString) => new SqliteConnection(connectionString);
    }

    private static CompositionNode Pack(string code, string? parent, params string[] children) =>
        new(code, parent, true, children);

    private static CompositionNode Unit(string code, string? parent) => new(code, parent, false, []);

    private sealed class Fixture(params CompositionNode[] nodes) : ICompositionSource
    {
        public List<string> Requested { get; } = [];

        public Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct)
        {
            Requested.AddRange(codes);
            return Task.FromResult<IReadOnlyDictionary<string, CompositionNode>>(
                nodes.Where(node => codes.Contains(node.Code)).ToDictionary(node => node.Code, StringComparer.Ordinal));
        }
    }
}
