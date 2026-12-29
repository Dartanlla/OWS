using Dapper;
using Npgsql;

namespace OWSLootService;

// Every change to a container, its items or its sessions happens in one transaction that locks the container's row.
//
// An item is in one place at a time: in its container (container_items.quantity), or in the hidden inventory of the
// character whose session shows it. Whether it left the hidden inventory is never taken from the caller. It is read
// from ows_inventory.loot, which the Inventory Service commits together with the item itself.
public sealed class LootDatabase(NpgsqlDataSource source, LootOptions options, ILogger<LootDatabase> logger)
{
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);

    private sealed record StuckSession(Guid SessionId, Guid OpenId, int CharacterId, Guid RunId, string ContainerKey);
    private sealed record Container(long ContainerId, Guid RunId, bool Rolled, bool Gone);
    private sealed record Session(Guid SessionId, int CharacterId, long ContainerId, string State);
    private sealed class PartyRow
    {
        public string Contract { get; init; } = "";
        public int[] Members { get; init; } = [];
    }

    // A session's item with what the inventory recorded for it. Record is null if it was never staged.
    private sealed class Tracked
    {
        public Guid SessionId { get; init; }
        public Guid ItemId { get; init; }
        public Guid RewardId { get; init; }
        public string DefinitionId { get; init; } = "";
        public int Quantity { get; init; }
        public int? Condition { get; init; }
        public bool Takeable { get; init; }
        public int? ReservedFor { get; init; }
        public string? Record { get; init; }
        public Guid? InstanceId { get; init; }
        public int? Returned { get; init; }
        public int? Hidden { get; init; }

        public bool InHiddenInventory => Record == "staged";
        // What goes back into the container. A reward returned before it was staged comes back whole.
        public int Left => Record == "returned" ? InstanceId is null ? Quantity : Returned!.Value : 0;
    }

    private const string TrackedSql = """
        SELECT s.session_id AS SessionId, s.item_id AS ItemId, s.reward_id AS RewardId, i.definition_id AS DefinitionId,
            s.quantity AS Quantity, i.condition AS Condition, s.takeable AS Takeable, i.reserved_for AS ReservedFor,
            l.state AS Record, l.item_instance_id AS InstanceId, l.returned_quantity AS Returned, h.quantity AS Hidden
        FROM ows_loot.session_items s
        JOIN ows_loot.sessions o ON o.session_id = s.session_id
        JOIN ows_loot.container_items i ON i.item_id = s.item_id
        LEFT JOIN ows_inventory.loot l ON l.customer_guid = o.customer_guid AND l.character_id = o.character_id
            AND l.reward_id = s.reward_id
        LEFT JOIN ows_inventory.items h ON h.customer_guid = o.customer_guid AND h.character_id = o.character_id
            AND h.item_instance_id = l.item_instance_id AND h.container_id = '_loot'
        WHERE s.session_id = ANY(@sessions) AND NOT s.settled
        ORDER BY i.position
        """;

    public async Task<bool> Ready(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        // returnLoot's part of the inventory schema is required too.
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT to_regclass('ows_loot.container_parties') IS NOT NULL AND EXISTS (SELECT FROM information_schema.columns
                WHERE table_schema = 'ows_inventory' AND table_name = 'loot' AND column_name = 'returned_quantity')
            """, cancellationToken: ct));
    }

    // ---- Tables

    private static async Task<Dictionary<string, LootTable>> CurrentTables(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid customer) =>
        (await connection.QueryAsync<string>("""
            SELECT DISTINCT ON (table_id) document::text FROM ows_loot.tables WHERE customer_guid = @customer
            ORDER BY table_id, version DESC
            """, new { customer }, transaction)).Select(LootJson.Read<LootTable>).ToDictionary(table => table.TableId);

    private static async Task<Dictionary<string, int>> MaxStacks(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid customer, IEnumerable<LootTable> tables)
    {
        var items = tables.SelectMany(table => table.Pools ?? []).SelectMany(pool => pool?.Entries ?? [])
            .Select(entry => entry?.Item).OfType<string>().Distinct().ToArray();
        return (await connection.QueryAsync<(string Id, int MaxStack)>("""
            SELECT definition_id, max_stack FROM ows_inventory.definitions
            WHERE customer_guid = @customer AND definition_id = ANY(@items)
            """, new { customer, items }, transaction)).ToDictionary(row => row.Id, row => row.MaxStack);
    }

    // Publishes the tables that changed as new versions, all or none. Returns the version each named table has now.
    public Task<Dictionary<string, int>> Publish(Guid customer, Catalog catalog, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        await connection.ExecuteAsync("SELECT 1 FROM public.customers WHERE customerguid = @customer FOR UPDATE",
            new { customer }, transaction);
        var tables = await CurrentTables(connection, transaction, customer);
        foreach (var table in catalog.Tables ?? [])
            tables[table.TableId] = table;
        // The whole set is checked, because a change can break a table that nests the changed one.
        if (new LootRoller(tables, await MaxStacks(connection, transaction, customer, tables.Values)).Validate() is { } problem)
            throw new LootException("invalid", "invalid_table", problem);

        var versions = new Dictionary<string, int>();
        foreach (var table in catalog.Tables ?? [])
            versions[table.TableId] = await connection.ExecuteScalarAsync<int>("""
                WITH latest AS (SELECT version, document FROM ows_loot.tables
                    WHERE customer_guid = @customer AND table_id = @TableId ORDER BY version DESC LIMIT 1),
                added AS (INSERT INTO ows_loot.tables (customer_guid, table_id, version, document)
                    SELECT @customer, @TableId, coalesce((SELECT version FROM latest), 0) + 1, @document::jsonb
                    WHERE (SELECT document FROM latest) IS DISTINCT FROM @document::jsonb RETURNING version)
                SELECT coalesce((SELECT version FROM added), (SELECT version FROM latest))
                """, new { customer, table.TableId, document = LootJson.Write(table) }, transaction);

        if (catalog.Categories is { } categories)
        {
            var items = categories.Keys.ToArray();
            var known = await connection.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM ows_inventory.definitions WHERE customer_guid = @customer AND definition_id = ANY(@items)
                """, new { customer, items }, transaction);
            if (known != items.Length)
                throw new LootException("invalid", "unknown_item", "A category names an item that has no definition.");
            await connection.ExecuteAsync("DELETE FROM ows_loot.item_categories WHERE customer_guid = @customer", new { customer }, transaction);
            await connection.ExecuteAsync("""
                INSERT INTO ows_loot.item_categories (customer_guid, definition_id, category)
                SELECT @customer, item, category FROM unnest(@items, @names) AS listed (item, category)
                """, new { customer, items, names = categories.Values.ToArray() }, transaction);
        }
        return versions;
    }, ct);

    public async Task<(int Version, LootTable Table)?> Table(Guid customer, string tableId, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<(int Version, string Document)>("""
            SELECT version, document::text FROM ows_loot.tables WHERE customer_guid = @customer AND table_id = @tableId
            ORDER BY version DESC LIMIT 1
            """, new { customer, tableId });
        return row.Document is null ? null : (row.Version, LootJson.Read<LootTable>(row.Document));
    }

    // A roller for simulation, with an unpublished draft in place of the published table if one is given.
    public Task<LootRoller> Roller(Guid customer, string tableId, LootTable? draft, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var tables = await CurrentTables(connection, transaction, customer);
        if (draft is not null)
            tables[tableId] = draft;
        if (!tables.ContainsKey(tableId))
            throw new LootException("missing", "table_not_found");
        var roller = new LootRoller(tables, await MaxStacks(connection, transaction, customer, tables.Values));
        return roller.Validate() is { } problem ? throw new LootException("invalid", "invalid_table", problem) : roller;
    }, ct);

    // ---- Sessions

    public async Task<SessionView> Open(Guid customer, OpenRequest request, CancellationToken ct)
    {
        var separator = request.SourceKey.IndexOf('/');
        var runId = Guid.Parse(request.SourceKey[..separator]);
        var key = request.SourceKey[(separator + 1)..];
        // In a transaction of its own: a held session belongs to another container, and only one is locked at a time.
        if ((await Held(customer, request.CharacterId, [], ct)).Length > 0)
            throw new LootException("conflict", "held_items_waiting");
        try
        {
            return await Run((connection, transaction) => Open(connection, transaction, customer, request, runId, key), ct);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new LootException("conflict", error.ConstraintName == "loot_one_session_per_character"
                ? "character_has_session" : "container_in_use");
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new LootException("missing", "character_not_found");
        }
    }

    private async Task<SessionView> Open(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer,
        OpenRequest request, Guid runId, string key)
    {
        var running = await connection.ExecuteScalarAsync<bool?>("""
            SELECT ended_at IS NULL FROM ows_loot.runs WHERE customer_guid = @customer AND run_id = @runId FOR SHARE
            """, new { customer, runId }, transaction);
        if (running != true)
            throw new LootException("conflict", running is null ? "run_not_reported" : "run_ended");
        await connection.ExecuteAsync("""
            INSERT INTO ows_loot.containers (customer_guid, run_id, container_key, table_id)
            VALUES (@customer, @runId, @key, @TableId) ON CONFLICT DO NOTHING
            """, new { customer, runId, key, request.TableId }, transaction);
        var container = await connection.QuerySingleAsync<Container>("""
            SELECT container_id AS ContainerId, run_id AS RunId, rolled_at IS NOT NULL AS Rolled, expired_at IS NOT NULL AS Gone
            FROM ows_loot.containers WHERE customer_guid = @customer AND run_id = @runId AND container_key = @key FOR UPDATE
            """, new { customer, runId, key }, transaction);
        var id = container.ContainerId;

        // The same opening again, because its answer was lost.
        var earlier = await connection.QuerySingleOrDefaultAsync<Session>(SessionSql + "customer_guid = @customer AND open_id = @OpenId",
            new { customer, request.OpenId }, transaction);
        if (earlier is not null)
            return earlier.State == "open" && earlier.CharacterId == request.CharacterId && earlier.ContainerId == id
                ? await View(connection, transaction, earlier) : throw new LootException("conflict", "session_closed");
        if (container.Gone)
            throw new LootException("gone", "container_expired");

        if (!container.Rolled)
            await Roll(connection, transaction, customer, id, request);
        // Inserted before the contract is applied, so a container in use changes nothing.
        var session = new Session(await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO ows_loot.sessions (customer_guid, character_id, container_id, open_id)
            VALUES (@customer, @CharacterId, @id, @OpenId) RETURNING session_id
            """, new { customer, request.CharacterId, id, request.OpenId }, transaction), request.CharacterId, id, "open");
        if (request.Party is not null)
            await ApplyContract(connection, transaction, customer, session, request.Party);

        // A reservation ends for its owner's party after the wait, and for everyone else only when the owner passes.
        await connection.ExecuteAsync("""
            WITH shown AS (UPDATE ows_loot.container_items SET shown_to = @CharacterId
                WHERE container_id = @id AND quantity > 0 RETURNING *)
            INSERT INTO ows_loot.session_items (session_id, item_id, reward_id, quantity, takeable)
            SELECT @SessionId, item_id, gen_random_uuid(), quantity, reserved_for IS NULL OR reserved_for = @CharacterId
                OR coalesce(reserved_party = @party::uuid AND reserved_at <= now() - make_interval(secs => @wait), false)
            FROM shown
            """, new { session.SessionId, session.CharacterId, id, party = request.Party?.Id, wait = (double)options.PartyWaitSeconds }, transaction);
        return await View(connection, transaction, session);
    }

    private const string SessionSql = """
        SELECT session_id AS SessionId, character_id AS CharacterId, container_id AS ContainerId, state AS State
        FROM ows_loot.sessions WHERE
        """ + " ";

    private static async Task Roll(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer, long id, OpenRequest request)
    {
        var tables = await CurrentTables(connection, transaction, customer);
        if (!tables.ContainsKey(request.TableId))
            throw new LootException("missing", "table_not_found");
        var items = new LootRoller(tables, await MaxStacks(connection, transaction, customer, tables.Values)).Roll(request.TableId, request.Context);
        await connection.ExecuteAsync("""
            INSERT INTO ows_loot.container_items (item_id, container_id, position, definition_id, quantity, condition)
            VALUES (gen_random_uuid(), @id, @position, @DefinitionId, @Quantity, @Condition)
            """, items.Select((item, position) => new { id, position, item.DefinitionId, item.Quantity, item.Condition }), transaction);
        // All versions, because the roll may have reached any nested table.
        await connection.ExecuteAsync("""
            UPDATE ows_loot.containers SET rolled_at = now(), table_id = @TableId, table_versions =
                (SELECT jsonb_object_agg(table_id, version) FROM (SELECT table_id, max(version) AS version FROM ows_loot.tables
                    WHERE customer_guid = @customer GROUP BY table_id) AS latest)
            WHERE container_id = @id
            """, new { customer, id, request.TableId }, transaction);
    }

    // Reserves what nobody has a claim on yet. Once per party and container, so opening again never casts lots again.
    private static async Task ApplyContract(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer,
        Session session, PartyTerms party)
    {
        var added = await connection.ExecuteAsync("""
            INSERT INTO ows_loot.container_parties (container_id, party_id, contract, members, session_id)
            VALUES (@ContainerId, @Id, @contract::jsonb, @Present, @SessionId) ON CONFLICT DO NOTHING
            """, new { session.ContainerId, party.Id, contract = LootJson.Write(party.Rules), party.Present, session.SessionId }, transaction);
        if (added == 0)
            return;
        var items = await connection.QueryAsync<(Guid Id, string? Category)>("""
            SELECT i.item_id, c.category FROM ows_loot.container_items i
            LEFT JOIN ows_loot.item_categories c ON c.customer_guid = @customer AND c.definition_id = i.definition_id
            WHERE i.container_id = @ContainerId AND i.quantity > 0 AND i.reserved_for IS NULL
            """, new { customer, session.ContainerId }, transaction);
        await connection.ExecuteAsync("""
            UPDATE ows_loot.container_items SET reserved_for = @member, reserved_party = @party, reserved_at = now() WHERE item_id = @item
            """, items.Select(item => new { item = item.Id, party = party.Id, member = Winner(party, item.Category) }), transaction);
    }

    private static int Winner(PartyTerms party, string? category)
    {
        if (category is not null && party.Rules.Categories?.TryGetValue(category, out var named) == true && party.Present.Contains(named))
            return named;
        if (party.Rules is { Default: DefaultRule.Leader, Leader: { } leader } && party.Present.Contains(leader))
            return leader;
        return party.Present[System.Security.Cryptography.RandomNumberGenerator.GetInt32(party.Present.Length)];
    }

    private static async Task<SessionView> View(NpgsqlConnection connection, NpgsqlTransaction transaction, Session session)
    {
        var items = (await connection.QueryAsync<Tracked>(TrackedSql, new { sessions = new[] { session.SessionId } }, transaction))
            .Select(item => new SessionItem(item.ItemId, item.RewardId, item.DefinitionId, item.Quantity, item.Condition,
                !item.Takeable ? ItemMark.Claimed : item.ReservedFor == session.CharacterId ? ItemMark.Yours : ItemMark.Free)).ToArray();
        var reservations = await connection.QueryAsync<Reservation>("""
            SELECT i.reserved_for AS CharacterId, count(*)::integer AS Count FROM ows_loot.container_parties p
            JOIN ows_loot.container_items i ON i.container_id = p.container_id AND i.reserved_party = p.party_id AND i.quantity > 0
            WHERE p.session_id = @SessionId GROUP BY i.reserved_for ORDER BY i.reserved_for
            """, new { session.SessionId }, transaction);
        return new(session.SessionId, session.CharacterId, items, reservations.ToArray());
    }

    // Locks the session's container and then reads the session, so it can't change underneath.
    private static async Task<Session> Lock(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer, Guid sessionId)
    {
        await connection.ExecuteAsync("""
            SELECT 1 FROM ows_loot.containers WHERE container_id =
                (SELECT container_id FROM ows_loot.sessions WHERE customer_guid = @customer AND session_id = @sessionId) FOR UPDATE
            """, new { customer, sessionId }, transaction);
        return await connection.QuerySingleOrDefaultAsync<Session>(SessionSql + "customer_guid = @customer AND session_id = @sessionId",
            new { customer, sessionId }, transaction) ?? throw new LootException("missing", "session_not_found");
    }

    private static async Task<Session> LockOpen(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer, Guid sessionId)
    {
        var session = await Lock(connection, transaction, customer, sessionId);
        return session.State == "open" ? session : throw new LootException("conflict", "session_closed");
    }

    // The owner gives an item up: anyone may take it from now on.
    public Task<SessionView> Pass(Guid customer, Guid sessionId, Guid itemId, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var session = await LockOpen(connection, transaction, customer, sessionId);
        await connection.ExecuteAsync("""
            UPDATE ows_loot.container_items SET reserved_for = NULL, reserved_party = NULL, reserved_at = NULL
            WHERE item_id = @itemId AND container_id = @ContainerId AND reserved_for = @CharacterId
            """, new { itemId, session.ContainerId, session.CharacterId }, transaction);
        return await View(connection, transaction, session);
    }, ct);

    // A leader who distributes the loot reserves an item for a member. It goes back into the container on close.
    public Task<SessionView> Give(Guid customer, Guid sessionId, Guid itemId, int member, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var session = await LockOpen(connection, transaction, customer, sessionId);
        var item = (await connection.QueryAsync<Tracked>(TrackedSql, new { sessions = new[] { sessionId } }, transaction))
            .SingleOrDefault(entry => entry.ItemId == itemId) ?? throw new LootException("missing", "item_not_found");
        if (item is { Takeable: false } && item.ReservedFor == member)
            return await View(connection, transaction, session); // The same gift again.
        if (!item.Takeable || item.ReservedFor != session.CharacterId || member == session.CharacterId)
            throw new LootException("forbidden", "not_yours_to_give");
        if (item.Record is "claimed" or "returned")
            throw new LootException("conflict", "item_taken");
        var party = await connection.QuerySingleAsync<PartyRow>("""
            SELECT p.contract::text AS Contract, p.members AS Members FROM ows_loot.container_parties p
            JOIN ows_loot.container_items i ON i.container_id = p.container_id AND i.reserved_party = p.party_id WHERE i.item_id = @itemId
            """, new { itemId }, transaction);
        var rules = LootJson.Read<ContractRules>(party.Contract);
        if (rules.Default != DefaultRule.Leader || rules.Leader != session.CharacterId || !party.Members.Contains(member))
            throw new LootException("forbidden", "not_yours_to_give");
        await connection.ExecuteAsync("""
            UPDATE ows_loot.container_items SET reserved_for = @member, reserved_at = now() WHERE item_id = @itemId;
            UPDATE ows_loot.session_items SET takeable = false WHERE session_id = @sessionId AND item_id = @itemId
            """, new { itemId, member, sessionId }, transaction);
        return await View(connection, transaction, session);
    }, ct);

    // Puts what came back from the hidden inventory into the container and ends the session.
    public Task<SettledSession> Close(Guid customer, Guid sessionId, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var session = await Lock(connection, transaction, customer, sessionId);
        if (session.State == "held")
            throw new LootException("conflict", "session_held");
        if (session.State == "open")
        {
            var items = await Items(connection, transaction, sessionId);
            if (items.Any(item => item.InHiddenInventory))
                throw new LootException("conflict", "items_in_hidden_inventory");
            if (items.Any(item => item.Record is null))
                throw new LootException("conflict", "items_without_record");
            await PutBack(connection, transaction, items);
            await SetState(connection, transaction, sessionId, "closed");
        }
        return await Settled(connection, transaction, session, "closed");
    }, ct);

    // Keeps what the character could take for them, and frees the container for everyone else.
    public Task<SettledSession> Hold(Guid customer, Guid sessionId, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var session = await Lock(connection, transaction, customer, sessionId);
        if (session.State != "open")
            return await Settled(connection, transaction, session, session.State);
        var items = await Items(connection, transaction, sessionId);
        var waiting = items.Where(item => item.Record is null or "staged").ToArray();
        if (waiting.Any(item => !item.Takeable))
            throw new LootException("conflict", "claimed_items_in_hidden_inventory");
        await PutBack(connection, transaction, items.Except(waiting));
        await connection.ExecuteAsync("""
            UPDATE ows_loot.container_items SET quantity = 0 WHERE item_id = @ItemId;
            UPDATE ows_loot.session_items SET quantity = @quantity WHERE session_id = @sessionId AND item_id = @ItemId
            """, waiting.Select(item => new { item.ItemId, sessionId, quantity = item.Hidden ?? item.Quantity }), transaction);
        var state = waiting.Length > 0 ? "held" : "closed";
        await SetState(connection, transaction, sessionId, state);
        return await Settled(connection, transaction, session, state);
    }, ct);

    private static async Task<Tracked[]> Items(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid sessionId) =>
        (await connection.QueryAsync<Tracked>(TrackedSql, new { sessions = new[] { sessionId } }, transaction)).ToArray();

    private static Task PutBack(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<Tracked> items) =>
        connection.ExecuteAsync("""
            UPDATE ows_loot.container_items SET quantity = @Left WHERE item_id = @ItemId;
            UPDATE ows_loot.session_items SET settled = true WHERE session_id = @SessionId AND item_id = @ItemId
            """, items.Select(item => new { item.SessionId, item.ItemId, item.Left }), transaction);

    private static Task SetState(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid sessionId, string state) =>
        connection.ExecuteAsync("UPDATE ows_loot.sessions SET state = @state, changed_at = now() WHERE session_id = @sessionId",
            new { sessionId, state }, transaction);

    private static async Task<SettledSession> Settled(NpgsqlConnection connection, NpgsqlTransaction transaction, Session session, string state) =>
        new(session.SessionId, state, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::integer FROM ows_loot.container_items WHERE container_id = @ContainerId AND quantity > 0",
            new { session.ContainerId }, transaction));

    // ---- Held loot

    // Settles the character's held sessions and returns what still waits. giveUp names rewards the player gave up,
    // after the caller returned them from the hidden inventory: those go back into the container for anyone.
    public async Task<HeldItem[]> Held(Guid customer, int characterId, Guid[] giveUp, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        var sessions = await connection.QueryAsync<Guid>("""
            SELECT session_id FROM ows_loot.sessions WHERE customer_guid = @customer AND character_id = @characterId AND state = 'held'
            ORDER BY opened_at, session_id
            """, new { customer, characterId });
        var waiting = new List<HeldItem>();
        foreach (var sessionId in sessions.ToArray())
            waiting.AddRange(await Run((open, transaction) => SettleHeld(open, transaction, customer, sessionId, giveUp), ct));
        return waiting.ToArray();
    }

    private static async Task<HeldItem[]> SettleHeld(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer,
        Guid sessionId, Guid[] giveUp)
    {
        var session = await Lock(connection, transaction, customer, sessionId);
        if (session.State != "held")
            return [];
        var gone = await connection.ExecuteScalarAsync<bool>("""
            SELECT c.expired_at IS NOT NULL OR r.ended_at IS NOT NULL FROM ows_loot.containers c
            JOIN ows_loot.runs r USING (customer_guid, run_id) WHERE c.container_id = @ContainerId
            """, new { session.ContainerId }, transaction);
        var waiting = new List<HeldItem>();
        foreach (var item in await Items(connection, transaction, sessionId))
        {
            var abandoned = giveUp.Contains(item.RewardId);
            if (item.Record is null or "staged")
            {
                waiting.Add(new(item.RewardId, item.DefinitionId, item.Hidden ?? item.Quantity, item.Condition, item.InHiddenInventory, !gone));
                continue;
            }
            if (item.Left > 0 && gone && !abandoned)
            {
                // It was on its way back to a container that no longer exists. Offer it again, under a new reward ID.
                var reward = await connection.ExecuteScalarAsync<Guid>("""
                    UPDATE ows_loot.session_items SET reward_id = gen_random_uuid(), quantity = @Left
                    WHERE session_id = @sessionId AND item_id = @ItemId RETURNING reward_id
                    """, new { item.Left, sessionId, item.ItemId }, transaction);
                waiting.Add(new(reward, item.DefinitionId, item.Left, item.Condition, false, false));
                continue;
            }
            await PutBack(connection, transaction, [item]);
            if (abandoned)
                await connection.ExecuteAsync("""
                    UPDATE ows_loot.container_items SET reserved_for = NULL, reserved_party = NULL, reserved_at = NULL,
                        quantity = CASE WHEN @gone THEN 0 ELSE quantity END WHERE item_id = @ItemId
                    """, new { item.ItemId, gone }, transaction);
        }
        if (waiting.Count == 0)
            await SetState(connection, transaction, sessionId, "closed");
        return waiting.ToArray();
    }

    // ---- Runs

    // Records that a run goes on and who is inside. The first report of a run ends the server's previous one, and the
    // answer lists the sessions that one left open. When the caller has settled them it reports again, and what is
    // left in the ended run's containers becomes held loot.
    public Task<SessionView[]> Report(Guid customer, Guid runId, RunReport report, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@name, 0))",
            new { name = $"ows_loot:{customer}:{report.Server}" }, transaction);
        await connection.ExecuteAsync("""
            UPDATE ows_loot.runs SET ended_at = now() WHERE customer_guid = @customer AND server = @Server AND ended_at IS NULL
                AND run_id <> @runId AND NOT EXISTS (SELECT FROM ows_loot.runs WHERE customer_guid = @customer AND run_id = @runId)
            """, new { customer, runId, report.Server }, transaction);
        var reported = await connection.ExecuteScalarAsync<DateTime?>(
            "SELECT reported_at FROM ows_loot.runs WHERE customer_guid = @customer AND run_id = @runId", new { customer, runId }, transaction);
        var current = await connection.ExecuteScalarAsync<bool>("""
            INSERT INTO ows_loot.runs AS r (customer_guid, run_id, server, inside) VALUES (@customer, @runId, @Server, @inside)
            ON CONFLICT (customer_guid, run_id) DO UPDATE SET inside = excluded.inside, reported_at = now()
            WHERE r.ended_at IS NULL AND r.server = excluded.server RETURNING true
            """, new { customer, runId, report.Server, inside = (report.Inside ?? []).Distinct().ToArray() }, transaction);
        if (!current)
            throw new LootException("conflict", "run_ended");
        await WarnAboutStuck(connection, transaction, customer, report.Server, reported);

        var left = (await connection.QueryAsync<Session>(SessionSql + """
            state = 'open' AND container_id IN (SELECT container_id FROM ows_loot.containers JOIN ows_loot.runs r USING (customer_guid, run_id)
                WHERE customer_guid = @customer AND r.server = @Server AND r.ended_at IS NOT NULL AND r.recovered_at IS NULL)
            ORDER BY opened_at
            """, new { customer, report.Server }, transaction)).ToArray();
        if (left.Length > 0)
        {
            var views = new List<SessionView>();
            foreach (var session in left)
                views.Add(await View(connection, transaction, session));
            return views.ToArray();
        }
        foreach (var ended in (await connection.QueryAsync<Guid>("""
            SELECT run_id FROM ows_loot.runs WHERE customer_guid = @customer AND server = @Server
                AND ended_at IS NOT NULL AND recovered_at IS NULL FOR UPDATE
            """, new { customer, report.Server }, transaction)).ToArray())
            await Recover(connection, transaction, customer, ended);
        await DeleteOldRun(connection, transaction, customer);
        return [];
    }, ct);

    // Names each session once: those that became too old since the run's last report, or all of them at its first.
    private async Task WarnAboutStuck(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer, string server,
        DateTime? reported)
    {
        foreach (var stuck in await connection.QueryAsync<StuckSession>("""
            SELECT s.session_id AS SessionId, s.open_id AS OpenId, s.character_id AS CharacterId, c.run_id AS RunId,
                c.container_key AS ContainerKey
            FROM ows_loot.sessions s
            JOIN ows_loot.containers c ON c.container_id = s.container_id
            JOIN ows_loot.runs r ON r.customer_guid = c.customer_guid AND r.run_id = c.run_id
            WHERE s.customer_guid = @customer AND s.state = 'open' AND r.server = @server AND s.opened_at <= now() - @StuckAfter
                AND (@reported::timestamptz IS NULL OR s.opened_at > @reported::timestamptz - @StuckAfter)
            """, new { customer, server, reported, StuckAfter }, transaction))
            logger.LogWarning("Loot session {SessionId} (opening {OpenId}) of character {CharacterId} on {Server} has been open for more "
                + "than {Minutes} minutes. Container: {RunId}/{ContainerKey}.", stuck.SessionId, stuck.OpenId, stuck.CharacterId, server,
                StuckAfter.TotalMinutes, stuck.RunId, stuck.ContainerKey);
    }

    // One old run at each report, with all its containers and sessions. A run stays while loot from it waits for someone.
    private async Task DeleteOldRun(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer)
    {
        var deleted = await connection.ExecuteScalarAsync<Guid?>("""
            DELETE FROM ows_loot.runs WHERE customer_guid = @customer AND run_id = (
                SELECT r.run_id FROM ows_loot.runs r
                WHERE r.customer_guid = @customer AND r.ended_at < now() - make_interval(days => @KeepRunsDays) AND r.recovered_at IS NOT NULL
                    AND NOT EXISTS (SELECT FROM ows_loot.containers c JOIN ows_loot.sessions s ON s.container_id = c.container_id
                        WHERE c.customer_guid = r.customer_guid AND c.run_id = r.run_id AND s.state <> 'closed')
                ORDER BY r.ended_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING run_id
            """, new { customer, options.KeepRunsDays }, transaction);
        if (deleted is not null)
            logger.LogInformation("Deleted loot run {RunId}, which ended more than {Days} days ago.", deleted, options.KeepRunsDays);
    }

    // What a party was shown in an ended run's containers waits for one of them: the member it is reserved for, else
    // another member of that party, else the last player it was shown to. Only players who were inside count.
    private static async Task Recover(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid customer, Guid runId)
    {
        await connection.ExecuteAsync("""
            CREATE TEMP TABLE recovered ON COMMIT DROP AS
            SELECT i.item_id, i.container_id, i.quantity, found.character_id FROM ows_loot.containers c
            JOIN ows_loot.runs r USING (customer_guid, run_id)
            JOIN ows_loot.container_items i ON i.container_id = c.container_id AND i.quantity > 0
            LEFT JOIN ows_loot.container_parties p ON p.container_id = c.container_id AND p.party_id = i.reserved_party
            CROSS JOIN LATERAL (
                SELECT ch.characterid AS character_id FROM public.characters ch
                WHERE ch.customerguid = c.customer_guid AND ch.characterid = ANY(r.inside)
                    AND (ch.characterid = i.reserved_for OR ch.characterid = ANY(p.members) OR ch.characterid = i.shown_to)
                ORDER BY CASE WHEN ch.characterid = i.reserved_for THEN 1 WHEN ch.characterid = ANY(p.members) THEN 2 ELSE 3 END,
                    ch.characterid LIMIT 1
            ) AS found
            WHERE c.customer_guid = @customer AND c.run_id = @runId AND c.expired_at IS NULL;

            WITH created AS (INSERT INTO ows_loot.sessions (customer_guid, character_id, container_id, open_id, state)
                SELECT DISTINCT @customer, character_id, container_id, md5(container_id || ':' || character_id)::uuid, 'held' FROM recovered
                RETURNING session_id, character_id, container_id)
            INSERT INTO ows_loot.session_items (session_id, item_id, reward_id, quantity, takeable)
            SELECT session_id, item_id, gen_random_uuid(), quantity, true FROM created JOIN recovered USING (character_id, container_id);

            UPDATE ows_loot.container_items i SET quantity = 0 FROM recovered WHERE i.item_id = recovered.item_id;
            UPDATE ows_loot.runs SET recovered_at = now() WHERE customer_guid = @customer AND run_id = @runId;
            DROP TABLE recovered;
            """, new { customer, runId }, transaction);
    }

    // A body's time ran out. What is left on it goes with it. False while someone has it open.
    public Task<bool> Expire(Guid customer, Guid runId, string key, CancellationToken ct) => Run(async (connection, transaction) =>
    {
        var id = await connection.ExecuteScalarAsync<long?>("""
            SELECT container_id FROM ows_loot.containers WHERE customer_guid = @customer AND run_id = @runId AND container_key = @key FOR UPDATE
            """, new { customer, runId, key }, transaction);
        if (id is null)
            return true; // Nobody ever opened it.
        return await connection.ExecuteAsync("""
            UPDATE ows_loot.containers SET expired_at = coalesce(expired_at, now()) WHERE container_id = @id
                AND NOT EXISTS (SELECT FROM ows_loot.sessions WHERE container_id = @id AND state = 'open')
            """, new { id }, transaction) == 1;
    }, ct);

    private async Task<T> Run<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var result = await work(connection, transaction);
        await transaction.CommitAsync(ct);
        return result;
    }
}
