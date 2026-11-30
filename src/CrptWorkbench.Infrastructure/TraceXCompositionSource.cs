using System.Data;
using System.Data.Common;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Infrastructure;

public sealed class TraceXCompositionSource(ITraceXDbConnectionFactory connections, TraceXDatabaseProvider provider,
    string connectionString) : ICompositionSource
{
    public async Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct)
    {
        var alternatives = codes.ToDictionary(code => code,
            code => CompositionComparison.ShortForm(code) ?? MarkingCodeInput.TryAddApplicationIdentifiers(code),
            StringComparer.Ordinal);
        var requested = codes.Concat(alternatives.Values.OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var entries = new Dictionary<string, CompositionNode>(StringComparer.Ordinal);
        await ReadAsync(requested, "SELECT SGTIN, PackId FROM Products WHERE SGTIN",
            "SELECT Id, ParentPackId FROM Packs WHERE Id", (code, parent, isPackage) =>
        {
            // Some installations use a case-insensitive SQL collation for case-sensitive codes.
            if (!requested.Contains(code)) return;
            if ((parent is not null && !CompositionComparison.ValidCode(parent)) ||
                !entries.TryAdd(code, new(code, parent, isPackage, [], CompositionKnown: !isPackage)))
                entries[code] = CompositionNode.Unavailable(code, "Неоднозначная запись или некорректный код связи.");
        }, ct);

        var result = new Dictionary<string, CompositionNode>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            var node = entries.GetValueOrDefault(code);
            if (alternatives[code] is { } alternative && entries.TryGetValue(alternative, out var other))
                node = node is null ? other : node with { HasDistinctAlternative = true };
            if (node is not null) result.Add(code, node);
        }
        return result;

    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadChildrenAsync(string[] packages, CancellationToken ct)
    {
        var children = packages.ToDictionary(code => code, _ => new List<string>(), StringComparer.Ordinal);
        var invalid = new HashSet<string>(StringComparer.Ordinal);
        var edges = 0;
        await ReadAsync(children.Keys, "SELECT SGTIN, PackId FROM Products WHERE PackId",
            "SELECT Id, ParentPackId FROM Packs WHERE ParentPackId", (code, parent, _) =>
        {
            if (parent is null || !children.TryGetValue(parent, out var list)) return;
            if (!CompositionComparison.ValidCode(code)) { invalid.Add(parent); return; }
            if (++edges > CompositionComparison.MaxCodes)
                throw new CompositionLimitException("Состав упаковок TraceX превышает 100 000 связей за одну выборку.");
            list.Add(code);
        }, ct);
        return children.Where(entry => !invalid.Contains(entry.Key)).ToDictionary(
            entry => entry.Key, entry => (IReadOnlyList<string>)entry.Value, StringComparer.Ordinal);
    }

    private async Task ReadAsync(IReadOnlyCollection<string> values, string products, string packs,
        Action<string, string?, bool> add, CancellationToken ct)
    {
        await using var connection = connections.Create(provider, connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (provider == TraceXDatabaseProvider.PostgreSql)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SET TRANSACTION READ ONLY";
            await command.ExecuteNonQueryAsync(ct);
        }
        await ReadTableAsync(products, false);
        await ReadTableAsync(packs, true);

        async Task ReadTableAsync(string select, bool isPackage)
        {
            if (values.Count == 0) return;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 30;
            var parameters = new List<string>(values.Count);
            foreach (var value in values)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = $"@p{parameters.Count}";
                parameter.DbType = DbType.String;
                parameter.Value = value;
                command.Parameters.Add(parameter);
                parameters.Add(parameter.ParameterName);
            }
            command.CommandText = $"{select} IN ({string.Join(", ", parameters)})";
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            while (await reader.ReadAsync(ct))
                add(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), isPackage);
        }
    }
}
