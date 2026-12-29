using System.Security.Cryptography;

namespace OWSLootService;

// Rolls a set of tables, and checks that a set can be rolled. It holds no state and reads no database.
public sealed class LootRoller(IReadOnlyDictionary<string, LootTable> tables, IReadOnlyDictionary<string, int> maxStacks)
{
    public const int MaxItems = 32;
    private const int MaxNesting = 8;

    public List<RolledItem> Roll(string tableId, RollContext? context)
    {
        var items = new List<RolledItem>();
        Roll(tables[tableId], context?.Depth, items);
        return items;
    }

    private void Roll(LootTable table, int? depth, List<RolledItem> items)
    {
        foreach (var pool in table.Pools)
        {
            var entries = pool.Entries.Where(entry => depth is null
                || (entry.MinDepth ?? int.MinValue) <= depth && depth <= (entry.MaxDepth ?? int.MaxValue)).ToArray();
            var total = entries.Sum(entry => entry.Weight);
            if (total == 0)
                continue;
            for (var rolls = Between(pool.Rolls); rolls > 0; rolls--)
            {
                var pick = RandomNumberGenerator.GetInt32(total);
                var entry = entries.First(candidate => (pick -= candidate.Weight) < 0);
                if (entry.Table is not null)
                    Roll(tables[entry.Table], depth, items);
                if (entry.Item is null)
                    continue;
                var condition = entry.Condition is null ? (int?)null : Between(entry.Condition);
                for (var left = entry.Quantity is null ? 1 : Between(entry.Quantity); left > 0; left -= maxStacks[entry.Item])
                    items.Add(new(entry.Item, Math.Min(left, maxStacks[entry.Item]), condition));
            }
        }
    }

    private static int Between(int[] range) => RandomNumberGenerator.GetInt32(range[0], range[1] + 1);

    // The first problem in any of the tables, or null.
    public string? Validate()
    {
        foreach (var table in tables.Values)
            if (Validate(table) is { } problem)
                return problem;
        foreach (var id in tables.Keys)
        {
            var items = MostItems(id, 0);
            if (items > MaxItems)
                return items == long.MaxValue ? $"{id}: tables are nested in a loop or more than {MaxNesting} deep"
                    : $"{id}: could hold {items} items, and the limit is {MaxItems}";
        }
        return null;
    }

    private string? Validate(LootTable table)
    {
        if (table.Pools is not { Length: >= 1 and <= 32 })
            return $"{table.TableId}: needs 1 to 32 pools";
        foreach (var pool in table.Pools)
        {
            var where = $"{table.TableId}/{pool?.Name}";
            if (pool is null || string.IsNullOrWhiteSpace(pool.Name) || pool.Entries is not { Length: >= 1 and <= 200 })
                return $"{where}: needs a name and 1 to 200 entries";
            if (!Range(pool.Rolls, 0, MaxItems))
                return $"{where}: rolls must be [least, most] between 0 and {MaxItems}";
            foreach (var entry in pool.Entries)
            {
                if (entry is null || entry.Weight is < 1 or > 1000000)
                    return $"{where}: every weight must be between 1 and 1000000";
                if ((entry.Item is null ? 0 : 1) + (entry.Table is null ? 0 : 1) + (entry.Nothing ? 1 : 0) != 1)
                    return $"{where}: an entry must have exactly one of item, table and nothing";
                if (entry.Item is null && (entry.Quantity ?? entry.Condition) is not null)
                    return $"{where}: only an item can have a quantity or condition";
                if (entry.Item is not null && !maxStacks.ContainsKey(entry.Item))
                    return $"{where}: unknown item {entry.Item}";
                if (entry.Table is not null && !tables.ContainsKey(entry.Table))
                    return $"{where}: unknown table {entry.Table}";
                if (entry.Quantity is not null && !Range(entry.Quantity, 1, 1000000))
                    return $"{where}: quantity must be [least, most] and at least 1";
                if (entry.Condition is not null && !Range(entry.Condition, 0, 100))
                    return $"{where}: condition must be [least, most] between 0 and 100";
                if (entry.MinDepth > entry.MaxDepth)
                    return $"{where}: minDepth is above maxDepth";
            }
        }
        return null;
    }

    private static bool Range(int[]? range, int least, int most) =>
        range is { Length: 2 } && least <= range[0] && range[0] <= range[1] && range[1] <= most;

    private long MostItems(string tableId, int depth)
    {
        if (depth > MaxNesting)
            return long.MaxValue;
        long total = 0;
        foreach (var pool in tables[tableId].Pools)
        {
            var most = pool.Entries.Max(entry => entry.Table is not null ? MostItems(entry.Table, depth + 1)
                : entry.Item is null ? 0 : ((entry.Quantity?[1] ?? 1) + (long)maxStacks[entry.Item] - 1) / maxStacks[entry.Item]);
            if (most == long.MaxValue)
                return most;
            total += pool.Rolls[1] * most;
        }
        return total;
    }
}
