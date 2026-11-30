using CrptWorkbench.Domain;
using CrptWorkbench.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class BackgroundJobCatalogTests
{
    [Fact]
    public async Task CatalogPagesEqualTimestampsAndRestoresEveryUnfinishedJobAcrossProfileAndModeBoundaries()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"catalog-{Guid.NewGuid():N}.db");
        var factory = new TraceXAndFavoritesTests.TestDbFactory(new DbContextOptionsBuilder<WorkbenchDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
        var profile = new CrptProfile { Name = "Catalog" };
        try
        {
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.MigrateAsync(ct);
                db.Profiles.Add(profile);
                for (var i = 0; i < 205; i++) db.BulkCodeJobs.Add(new() { ProfileId = profile.Id, State = "Paused", CreatedAtUnixMs = 10 });
                db.BulkCodeJobs.Add(new() { ProfileId = profile.Id, Mode = CrptIntegrationMode.Production, State = "Paused", CreatedAtUnixMs = 10 });
                db.BulkCodeJobs.Add(new() { ProfileId = profile.Id, State = "Completed", CreatedAtUnixMs = 20 });
                foreach (var kind in Enum.GetValues<PackageOperationKind>()) db.PackageDocuments.Add(new() { ProfileId = profile.Id, OperationKind = kind, State = "Unknown", CreatedAtUnixMs = 10 });
                var suz = new SuzUtilisationJob { ProfileId = profile.Id, CreatedAtUnixMs = 10 };
                db.SuzUtilisationJobs.Add(suz);
                db.SuzUtilisationReports.Add(new() { JobId = suz.Id, State = "Unknown", ProtectedPayload = "must never be projected" });
                await db.SaveChangesAsync(ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO AggregationTreeJobs(Id,ProfileId,Mode,Name,SourceBytes,CreatedAtUnixMs,UpdatedAtUnixMs) VALUES({Guid.NewGuid().ToString("D")},{profile.Id.ToString("D")},0,'Tree',0,10,10)", ct);
            }
            var repository = new BackgroundJobRepository(factory);
            Assert.Equal(205, (await repository.UnfinishedIdsAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, ct)).Count);
            Assert.Empty(await repository.UnfinishedIdsAsync(Guid.NewGuid(), CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, ct));
            var all = new List<BackgroundJobSummary>();
            RecordPageCursor? cursor = null;
            do
            {
                var page = await repository.ListPageAsync(profile.Id, CrptIntegrationMode.Mock, cursor: cursor, cancellationToken: ct);
                Assert.Equal(211, page.TotalCount);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null);
            Assert.Equal(211, all.Select(x => x.Id).Distinct().Count());
            Assert.Equal(6, all.Select(x => x.Kind).Distinct().Count());
            Assert.All(all.Where(x => x.State == "Unknown"), x => Assert.True(x.RequiresAttention));
            var visible = await repository.VisiblePageAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [], cancellationToken: ct);
            Assert.Equal(205, visible.TotalCount);
            Assert.Equal(100, visible.Items.Count);
            Assert.DoesNotContain(visible.Items, x => x.State == "Completed");
            var visibleIds = visible.Items.Select(x => x.Id).ToList();
            while (visible.NextCursor is not null)
            {
                visible = await repository.VisiblePageAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [], visible.NextCursor, ct);
                visibleIds.AddRange(visible.Items.Select(x => x.Id));
            }
            Assert.Equal(205, visibleIds.Distinct().Count());
            var completed = Assert.Single(all, x => x.Kind == BackgroundJobKind.BulkCodes && x.State == "Completed");
            var session = await repository.VisiblePageAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes, [completed.Id], cancellationToken: ct);
            Assert.Equal(206, session.TotalCount);
            // Browser sessions and equal-timestamp cursors can outgrow SQLite's bind-variable limit.
            var staleIds = Enumerable.Range(0, 33_000).Select(_ => Guid.NewGuid()).ToArray();
            var largeSession = await repository.VisiblePageAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes,
                staleIds.Append(completed.Id).ToArray(), cancellationToken: ct);
            Assert.Equal(206, largeSession.TotalCount);
            Assert.Contains(largeSession.Items, x => x.Id == completed.Id);
            var largeBoundary = await repository.ListPageAsync(profile.Id, CrptIntegrationMode.Mock, BackgroundJobKind.BulkCodes,
                new(completed.CreatedAtUnixMs, staleIds.Append(completed.Id).ToArray()), ct);
            Assert.Equal(100, largeBoundary.Items.Count);
            Assert.DoesNotContain(largeBoundary.Items, x => x.Id == completed.Id);
            Assert.Single((await repository.UnfinishedIdsAsync(profile.Id, CrptIntegrationMode.Production, BackgroundJobKind.BulkCodes, ct)));
            foreach (var kind in Enum.GetValues<BackgroundJobKind>().Where(x => x != BackgroundJobKind.BulkCodes))
                Assert.Single(await repository.UnfinishedIdsAsync(profile.Id, CrptIntegrationMode.Mock, kind, ct));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}

