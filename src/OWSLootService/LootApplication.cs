using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace OWSLootService;

public static class LootApplication
{
    private const int MaxRequestBodySize = 512 * 1024;
    private const int MaxCharacters = 10000;

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("Loot").Get<LootOptions>() ?? new();
        if (options.PartyWaitSeconds is < 0 or > 86400)
            throw new InvalidOperationException("Loot:PartyWaitSeconds must be between 0 and 86400.");
        if (options.KeepRunsDays is < 1 or > 3650)
            throw new InvalidOperationException("Loot:KeepRunsDays must be between 1 and 3650.");
        var credentials = options.Credentials.Select(entry =>
        {
            if (!SafeId(entry.Name) || entry.CustomerGuid == Guid.Empty || entry.Sha256 is not { Length: 64 })
                throw new InvalidOperationException("Loot credentials require a name, tenant UUID, and one SHA-256 token digest.");
            return (Principal: new LootPrincipal(entry.Name, entry.CustomerGuid, entry.Manage), Digest: Convert.FromHexString(entry.Sha256));
        }).ToArray();
        if (credentials.Select(entry => Convert.ToHexString(entry.Digest)).Distinct().Count() != credentials.Length)
            throw new InvalidOperationException("Loot credentials must use unique tokens.");

        builder.Services.ConfigureHttpJsonOptions(config => LootJson.Configure(config.SerializerOptions));
        // So that a bad body is answered with what is wrong in it.
        builder.Services.Configure<RouteHandlerOptions>(config => config.ThrowOnBadRequest = true);
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = MaxRequestBodySize);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("LootPostgres")
            ?? throw new InvalidOperationException("ConnectionStrings:LootPostgres is required.")));
        builder.Services.AddSingleton<LootDatabase>();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            // Kestrel enforces the limit on a stream. A Lambda adapter supplies a buffered body instead.
            if (request.ContentLength > MaxRequestBodySize || request.Body.CanSeek && request.Body.Length > MaxRequestBodySize)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            try
            {
                await next();
            }
            catch (LootException error) when (!context.Response.HasStarted)
            {
                await Error(error.Status, error.Code, error.Detail).ExecuteAsync(context);
            }
            catch (BadHttpRequestException error) when (!context.Response.HasStarted)
            {
                await (error.StatusCode == StatusCodes.Status413PayloadTooLarge ? Results.StatusCode(error.StatusCode)
                    : Error("invalid", "invalid_request", (error.InnerException ?? error).Message)).ExecuteAsync(context);
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException && !context.Response.HasStarted)
            {
                app.Logger.LogWarning(error, "Loot database request failed.");
                await Error("unavailable", "loot_unavailable").ExecuteAsync(context);
            }
        });
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", async (LootDatabase database, CancellationToken ct) =>
            await database.Ready(ct) ? Results.Ok() : Results.StatusCode(503));

        var api = app.MapGroup("/v1");
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var authorization = http.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || authorization.Length is < 39 or > 1024)
                return Results.Unauthorized();
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..]));
            LootPrincipal? principal = null;
            foreach (var credential in credentials)
            {
                if (CryptographicOperations.FixedTimeEquals(digest, credential.Digest))
                    principal = credential.Principal;
            }
            if (principal is null)
                return Results.Unauthorized();
            if (http.Request.Headers.TryGetValue("X-CustomerGUID", out var scope)
                && (!Guid.TryParse(scope.ToString(), out var requested) || requested != principal.CustomerGuid))
                return Error("forbidden", "wrong_tenant");
            http.Items[typeof(LootPrincipal)] = principal;
            return await next(context);
        });

        // ---- Tables (management)
        api.MapPut("/catalog", async (HttpContext http, Catalog catalog, LootDatabase database, CancellationToken ct) =>
        {
            RequireManage(http);
            Check(catalog.Tables is null || catalog.Tables.All(table => table is not null && SafeId(table.TableId))
                && catalog.Tables.Select(table => table.TableId).Distinct().Count() == catalog.Tables.Length, "invalid_catalog");
            Check(catalog.Categories is null || catalog.Categories.All(entry => SafeId(entry.Key) && SafeCategory(entry.Value)), "invalid_catalog");
            return Results.Ok(new { versions = await database.Publish(Customer(http), catalog, ct) });
        });
        api.MapGet("/tables/{tableId}", async (HttpContext http, string tableId, LootDatabase database, CancellationToken ct) =>
        {
            RequireManage(http);
            return await database.Table(Customer(http), tableId, ct) is { } found
                ? Results.Ok(new { version = found.Version, table = found.Table }) : Error("missing", "table_not_found");
        });
        api.MapPost("/tables/{tableId}/simulate", async (HttpContext http, string tableId, SimulationRequest request,
            LootDatabase database, CancellationToken ct) =>
        {
            RequireManage(http);
            Check(request.Rolls is >= 1 and <= 100000 && (request.Table is null || request.Table.TableId == tableId), "invalid_simulation");
            return Results.Ok(Simulate(await database.Roller(Customer(http), tableId, request.Table, ct), tableId, request));
        });

        // ---- Sessions
        api.MapPost("/sessions", (HttpContext http, OpenRequest request, LootDatabase database, CancellationToken ct) =>
        {
            Check(request.OpenId != Guid.Empty && request.CharacterId > 0 && SafeId(request.TableId) && SourceKey(request.SourceKey) is not null
                && (request.Party is null || ValidParty(request.Party, request.CharacterId)), "invalid_session");
            return database.Open(Customer(http), request, ct);
        });
        api.MapPost("/sessions/{sessionId:guid}/pass", (HttpContext http, Guid sessionId, ItemRequest request, LootDatabase database,
            CancellationToken ct) => database.Pass(Customer(http), sessionId, request.ItemId, ct));
        api.MapPost("/sessions/{sessionId:guid}/give", (HttpContext http, Guid sessionId, ItemRequest request, LootDatabase database,
            CancellationToken ct) =>
        {
            Check(request.CharacterId is > 0, "invalid_gift");
            return database.Give(Customer(http), sessionId, request.ItemId, request.CharacterId!.Value, ct);
        });
        api.MapPost("/sessions/{sessionId:guid}/close", (HttpContext http, Guid sessionId, LootDatabase database, CancellationToken ct) =>
            database.Close(Customer(http), sessionId, ct));
        api.MapPost("/sessions/{sessionId:guid}/hold", (HttpContext http, Guid sessionId, LootDatabase database, CancellationToken ct) =>
            database.Hold(Customer(http), sessionId, ct));

        // ---- Held loot, bodies and runs
        api.MapPost("/characters/{characterId:int:min(1)}/held", async (HttpContext http, int characterId, HeldRequest request,
            LootDatabase database, CancellationToken ct) =>
            Results.Ok(new { items = await database.Held(Customer(http), characterId, request.GiveUp ?? [], ct) }));
        api.MapPost("/containers/expire", async (HttpContext http, ExpireRequest request, LootDatabase database, CancellationToken ct) =>
        {
            var key = SourceKey(request.SourceKey);
            Check(key is not null, "invalid_source_key");
            return await database.Expire(Customer(http), key!.Value.Run, key.Value.Container, ct)
                ? Results.Ok(new { }) : Error("conflict", "container_in_use");
        });
        api.MapPut("/runs/{runId:guid}", async (HttpContext http, Guid runId, RunReport report, LootDatabase database, CancellationToken ct) =>
        {
            Check(runId != Guid.Empty && report.Server is { Length: >= 1 and <= 160 }
                && (report.Inside is null || report.Inside.Length <= MaxCharacters && report.Inside.All(id => id > 0)), "invalid_run");
            return Results.Ok(new { openSessions = await database.Report(Customer(http), runId, report, ct) });
        });
        return app;
    }

    // How often a container holds each item, and how many on average over all containers.
    private static object Simulate(LootRoller roller, string tableId, SimulationRequest request)
    {
        var totals = new SortedDictionary<string, (int Containers, long Quantity)>(StringComparer.Ordinal);
        var empty = 0;
        for (var i = 0; i < request.Rolls; i++)
        {
            var items = roller.Roll(tableId, request.Context);
            if (items.Count == 0)
                empty++;
            foreach (var group in items.GroupBy(item => item.DefinitionId))
            {
                var total = totals.GetValueOrDefault(group.Key);
                totals[group.Key] = (total.Containers + 1, total.Quantity + group.Sum(item => item.Quantity));
            }
        }
        return new
        {
            rolls = request.Rolls, emptyChance = (double)empty / request.Rolls,
            items = totals.Select(entry => new
            {
                definitionId = entry.Key, chance = (double)entry.Value.Containers / request.Rolls,
                averageQuantity = (double)entry.Value.Quantity / request.Rolls
            })
        };
    }

    private static bool ValidParty(PartyTerms party, int opener) => party.Id != Guid.Empty && party.Rules is not null
        && party.Rules.Default != DefaultRule.Unknown && party.Present is { Length: >= 1 and <= 100 } && party.Present.Contains(opener)
        && party.Present.All(id => id > 0) && party.Present.Distinct().Count() == party.Present.Length
        && (party.Rules.Categories is null || party.Rules.Categories.Count <= 50 && party.Rules.Categories.Keys.All(SafeCategory));

    private static (Guid Run, string Container)? SourceKey(string? key)
    {
        var parts = key?.Split('/') ?? [];
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "D", out var run) && run != Guid.Empty
            && Regex.IsMatch(parts[1], @"\A[A-Za-z0-9_.-]{1,120}\z", RegexOptions.NonBacktracking) ? (run, parts[1]) : null;
    }

    private static bool SafeId(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_.-]{1,80}\z", RegexOptions.NonBacktracking);
    private static bool SafeCategory(string? value) => value is not null && Regex.IsMatch(value, @"\A[a-z0-9_.-]{1,40}\z", RegexOptions.NonBacktracking);
    private static LootPrincipal Principal(HttpContext http) => (LootPrincipal)http.Items[typeof(LootPrincipal)]!;
    private static Guid Customer(HttpContext http) => Principal(http).CustomerGuid;

    private static void Check(bool valid, string code)
    {
        if (!valid)
            throw new LootException("invalid", code);
    }

    private static void RequireManage(HttpContext http)
    {
        if (!Principal(http).Manage)
            throw new LootException("forbidden", "manage_required");
    }

    private static IResult Error(string status, string code, string? detail = null) => Results.Json(new { code, detail }, statusCode: status switch
    {
        "invalid" => 400,
        "forbidden" => 403,
        "missing" => 404,
        "conflict" => 409,
        "gone" => 410,
        _ => 503
    });
}
