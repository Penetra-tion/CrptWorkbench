using CrptWorkbench.Application;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Web;

internal sealed class MockTraceCompositionSource : ICompositionSource
{
    private const string Pallet = "000000000000000200";
    private const string BoxA = "000000000000000201";
    private const string BoxB = "000000000000000202";
    private const string Group = "046000000000000201";
    private const string Set = "046000000000000202";
    private const string UnitA = "04600000000000TREE000000001";
    private const string UnitB = "04600000000000TREE000000002";
    private const string UnitC = "04600000000000TREE000000003";
    private const string UnitD = "04600000000000TREE000000004";

    public Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct)
    {
        var nodes = new Dictionary<string, CompositionNode>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            var id = CompositionComparison.ShortForm(code) ?? code;
            CompositionNode? node = id switch
            {
                Pallet => new(id, null, true, [BoxA, BoxB]),
                BoxA => new(id, Pallet, true, [Group, Set]),
                BoxB => new(id, Pallet, true, [UnitD]),
                Group => new(id, BoxA, true, [UnitA]),
                Set => new(id, BoxA, true, [UnitB, UnitC]),
                UnitA => new(id, Group, false, []),
                UnitB or UnitC => new(id, Set, false, []),
                UnitD => new(id, BoxB, false, []),
                _ => null
            };
            if (node is not null) nodes.Add(code, node);
        }
        return Task.FromResult<IReadOnlyDictionary<string, CompositionNode>>(nodes);
    }
}
