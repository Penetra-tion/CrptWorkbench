using CrptWorkbench.Domain;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CrptWorkbench.Infrastructure;

// Read-only projections across existing stores. Payloads, source codes and bodies never enter this catalog.
public sealed class BackgroundJobRepository(IDbContextFactory<WorkbenchDbContext> factory) : IBackgroundJobRepository
{
    private const string Catalog = """
        WITH Jobs AS (
          SELECT Id,ProfileId,Mode,0 Kind,FileName Name,State,CreatedAtUnixMs,
            State NOT IN ('Completed','Partial','Failed','Canceled') Unfinished,
            State IN ('Ready','Prepared','Paused','Deleting','Unknown','Failed','Partial') Attention FROM BulkCodeJobs
          UNION ALL
          SELECT Id,ProfileId,Mode,1,Name,State,CreatedAtUnixMs,
            State NOT IN ('Completed','Partial','Failed','Canceled'),
            State IN ('Ready','Prepared','Paused','Deleting','Unknown','Failed','Partial') FROM AggregationTreeJobs
          UNION ALL
          SELECT Id,ProfileId,Mode,CASE OperationKind WHEN 0 THEN 3 WHEN 1 THEN 2 ELSE 4 END,
            ProductGroup,State,CreatedAtUnixMs,
            State IN ('Prepared','Sending','Tracking','Paused','Unknown'),
            State IN ('Prepared','Paused','Unknown','Rejected','Failed') FROM PackageTransformationDocuments
          UNION ALL
          SELECT j.Id,j.ProfileId,j.Mode,5,j.ProductGroup,
            COALESCE((SELECT r.State FROM SuzUtilisationReports r WHERE r.JobId=j.Id
              ORDER BY CASE r.State WHEN 'Unknown' THEN 0 WHEN 'Prepared' THEN 1 WHEN 'Sending' THEN 2
                WHEN 'Paused' THEN 3 WHEN 'Tracking' THEN 4 WHEN 'Rejected' THEN 5 ELSE 6 END,r.Number LIMIT 1),'Prepared'),
            j.CreatedAtUnixMs,
            EXISTS(SELECT 1 FROM SuzUtilisationReports r WHERE r.JobId=j.Id AND r.State IN ('Prepared','Sending','Tracking','Paused','Unknown')),
            EXISTS(SELECT 1 FROM SuzUtilisationReports r WHERE r.JobId=j.Id AND
              (r.State IN ('Prepared','Paused','Unknown','Rejected') OR r.ReceiptState IN ('FAILED','PARTIALLY') OR r.RemoteStatus='REJECTED'))
          FROM SuzUtilisationJobs j
        )
        """;

    public async Task<IReadOnlyList<Guid>> UnfinishedIdsAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = Create((SqliteConnection)db.Database.GetDbConnection(), Catalog + " SELECT Id FROM Jobs WHERE ProfileId=@profile COLLATE NOCASE AND Mode=@mode AND Kind=@kind AND Unfinished ORDER BY CreatedAtUnixMs DESC,Id", profileId, mode, kind);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    public Task<RecordPage<BackgroundJobSummary>> ListPageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind? kind = null, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) =>
        PageAsync(profileId, mode, kind, null, cursor, cancellationToken);

    public Task<RecordPage<BackgroundJobSummary>> VisiblePageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind kind, IReadOnlyList<Guid> sessionIds, RecordPageCursor? cursor = null, CancellationToken cancellationToken = default) =>
        PageAsync(profileId, mode, kind, sessionIds, cursor, cancellationToken);

    private async Task<RecordPage<BackgroundJobSummary>> PageAsync(Guid profileId, CrptIntegrationMode mode, BackgroundJobKind? kind, IReadOnlyList<Guid>? sessionIds, RecordPageCursor? cursor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var command = Create((SqliteConnection)db.Database.GetDbConnection(), "", profileId, mode, kind);
        var where = " WHERE ProfileId=@profile COLLATE NOCASE AND Mode=@mode AND (@kind IS NULL OR Kind=@kind)";
        if (sessionIds is not null)
            where += " AND (Unfinished OR upper(Id) IN (" + BindIds(command, sessionIds, "session") + "))";
        command.CommandText = Catalog + " SELECT COUNT(*) FROM Jobs" + where;
        var total = Convert.ToInt64(await command.ExecuteScalarAsync(ct));
        if (cursor is not null)
        {
            command.Parameters.AddWithValue("@time", cursor.CreatedAtUnixMs);
            where += " AND (CreatedAtUnixMs<@time OR (CreatedAtUnixMs=@time AND upper(Id) NOT IN (" + BindIds(command, cursor.BoundaryIds, "boundary") + ")))";
        }
        command.CommandText = Catalog + " SELECT Id,ProfileId,Mode,Kind,Name,State,CreatedAtUnixMs,Attention FROM Jobs" + where + " ORDER BY CreatedAtUnixMs DESC,Id LIMIT 101";
        var rows = new List<BackgroundJobSummary>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), (CrptIntegrationMode)reader.GetInt32(2),
                    (BackgroundJobKind)reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetBoolean(7)));
        var items = rows.Take(RecordPage<BackgroundJobSummary>.Size).ToArray();
        RecordPageCursor? next = null;
        if (rows.Count > items.Length)
        {
            var time = items[^1].CreatedAtUnixMs;
            var ids = items.Where(x => x.CreatedAtUnixMs == time).Select(x => x.Id);
            if (cursor?.CreatedAtUnixMs == time) ids = cursor.BoundaryIds.Concat(ids);
            next = new(time, ids.Distinct().ToArray());
        }
        return new(items, next, total);
    }

    private static SqliteCommand Create(SqliteConnection connection, string sql, Guid profileId, CrptIntegrationMode mode, BackgroundJobKind? kind)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@profile", profileId.ToString("D"));
        command.Parameters.AddWithValue("@mode", (int)mode);
        command.Parameters.AddWithValue("@kind", kind is null ? DBNull.Value : (int)kind.Value);
        return command;
    }

    private static string BindIds(SqliteCommand command, IReadOnlyList<Guid> ids, string prefix)
    {
        // One JSON parameter avoids SQLite's variable limit for long-lived sessions and timestamp ties.
        var name = $"@{prefix}";
        command.Parameters.AddWithValue(name, JsonSerializer.Serialize(ids));
        return $"SELECT upper(value) FROM json_each({name})";
    }
}

