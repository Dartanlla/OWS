using System.Text.Json;
using System.Text.Json.Serialization;

namespace OWSLootService;

public sealed class LootOptions
{
    // How long a reservation keeps the rest of the party out.
    public int PartyWaitSeconds { get; init; } = 300;
    // How long a run that ended is kept, so that a missing item can still be traced.
    public int KeepRunsDays { get; init; } = 30;
    public LootCredential[] Credentials { get; init; } = [];
}

public sealed record LootCredential(string Name, Guid CustomerGuid, string Sha256, bool Manage = false);
public sealed record LootPrincipal(string Name, Guid CustomerGuid, bool Manage);

// A probability table. Each pool rolls between Rolls[0] and Rolls[1] times, and each roll picks one entry by weight.
public sealed record LootTable(string TableId, LootPool[] Pools);
public sealed record LootPool(string Name, int[] Rolls, LootEntry[] Entries);
// Exactly one of Item, Table and Nothing.
public sealed record LootEntry(int Weight, string? Item = null, string? Table = null, bool Nothing = false,
    int[]? Quantity = null, int[]? Condition = null, int? MinDepth = null, int? MaxDepth = null);

public sealed record Catalog(LootTable[]? Tables = null, Dictionary<string, string>? Categories = null);
public sealed record SimulationRequest(int Rolls = 10000, RollContext? Context = null, LootTable? Table = null);
public sealed record RollContext(int? Depth = null);
public sealed record RolledItem(string DefinitionId, int Quantity, int? Condition);

public enum DefaultRule { Unknown, Lots, Leader }
public sealed record ContractRules(DefaultRule Default, int? Leader = null, Dictionary<string, int>? Categories = null);
public sealed record PartyTerms(Guid Id, int[] Present, ContractRules Rules, long ContractRevision = 0);
public sealed record OpenRequest(Guid OpenId, string SourceKey, string TableId, int CharacterId,
    PartyTerms? Party = null, RollContext? Context = null);
public sealed record ItemRequest(Guid ItemId, int? CharacterId = null);
public sealed record RunReport(string Server, int[]? Inside = null);
public sealed record ExpireRequest(string SourceKey);
public sealed record HeldRequest(Guid[]? GiveUp = null);

public enum ItemMark { Free, Yours, Claimed }
public sealed record SessionItem(Guid ItemId, Guid RewardId, string DefinitionId, int Quantity, int? Condition, ItemMark Mark);
public sealed record Reservation(int CharacterId, int Count);
// Reservations lists what a contract just assigned, and is empty when this opening applied none.
public sealed record SessionView(Guid SessionId, int CharacterId, SessionItem[] Items, Reservation[] Reservations);
public sealed record SettledSession(Guid SessionId, string State, int Remaining);
// Staged: the item is in the hidden inventory already. Otherwise the game stages it before showing it.
public sealed record HeldItem(Guid RewardId, string DefinitionId, int Quantity, int? Condition, bool Staged, bool ContainerExists);

public sealed class LootException(string status, string code, string? detail = null) : Exception(code)
{
    public string Status => status;
    public string Code => Message;
    public string? Detail => detail;
}

internal static class LootJson
{
    public static readonly JsonSerializerOptions Options = Configure(new(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        // A misspelled field in a table would silently change its chances.
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)
        ?? throw new InvalidDataException($"Invalid {typeof(T).Name}.");
}
