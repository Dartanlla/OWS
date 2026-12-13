using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using OWSData.Models.Tables;
using OWSData.SQL;
using OWSShared.Options;
using OWSShared.RequestPayloads;

namespace OWSData.Repositories.Implementations;

internal sealed class LauncherCapacity
{
    private readonly DbConnection connection;
    private readonly bool postgres;
    private readonly Guid customerGuid;

    public LauncherCapacity(DbConnection connection, bool postgres, Guid customerGuid)
    {
        this.connection = connection;
        this.postgres = postgres;
        this.customerGuid = customerGuid;
    }

    private string UtcNow => postgres ? "CURRENT_TIMESTAMP" : "SYSUTCDATETIME()";
    private string InstanceNow => postgres ? "LOCALTIMESTAMP" : "GETDATE()";

    private async Task<DbTransaction> LockCustomer()
    {
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var query = postgres
                ? "SELECT CustomerGUID FROM Customers WHERE CustomerGUID = @customerGuid FOR UPDATE"
                : "SELECT CustomerGUID FROM Customers WITH (UPDLOCK, HOLDLOCK) WHERE CustomerGUID = @customerGuid";
            await connection.QuerySingleOrDefaultAsync<Guid>(query, new { customerGuid }, transaction);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task<MapInstances> ReserveOnDemand(string zoneName, int playerGroupId)
    {
        await using var transaction = await LockCustomer();
        var map = await connection.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
            new { customerGuid, zoneName }, transaction);
        if (map == null)
            return new MapInstances { MapInstanceId = -1 };

        var result = await ReserveOnDemand(map.MapId, playerGroupId, transaction);
        await transaction.CommitAsync();
        return result.Instance ?? new MapInstances { MapInstanceId = -1 };
    }

    public async Task<(MapInstances Instance, WorldServers Host, bool SendLaunchMessage)> Join(Maps map,
        int playerGroupId, int characterId)
    {
        await using var transaction = await LockCustomer();
        var parameters = new { customerGuid, map.MapId, map.SoftPlayerCap, playerGroupId, characterId };
        var instance = await connection.QueryFirstOrDefaultAsync<MapInstances>($@"
            SELECT I.* FROM MapInstances I
            JOIN WorldServers W ON W.CustomerGUID = I.CustomerGUID AND W.WorldServerID = I.WorldServerID
            LEFT JOIN ZoneJoinReservations R ON R.CustomerGUID = I.CustomerGUID AND R.MapInstanceID = I.MapInstanceID
                AND R.CharacterID = @characterId AND R.ExpiresAtUtc > {UtcNow}
            LEFT JOIN (SELECT CustomerGUID, MapInstanceID,
                SUM(CASE WHEN Claimed = 0 THEN 1 ELSE 0 END) AS Pending,
                SUM(CASE WHEN Claimed = 1 THEN 1 ELSE 0 END) AS Claimed
                FROM ZoneJoinReservations WHERE CustomerGUID = @customerGuid AND CharacterID <> @characterId
                    AND ExpiresAtUtc > {UtcNow} GROUP BY CustomerGUID, MapInstanceID) J
                ON J.CustomerGUID = I.CustomerGUID AND J.MapInstanceID = I.MapInstanceID
            WHERE I.CustomerGUID = @customerGuid AND I.MapID = @MapId
                AND W.ServerStatus = 1 AND W.ActiveStartTime IS NOT NULL
                AND (W.LauncherRunId IS NULL OR W.LauncherLeaseUntilUtc > {UtcNow})
                AND (I.PlayerGroupID = @playerGroupId OR @playerGroupId = 0)
                AND (I.Status = 2 OR (I.Status = 1 AND W.LauncherRunId IS NOT NULL))
                AND (I.EdgeServerID IS NOT NULL OR EXISTS (SELECT 1 FROM LauncherZoneTargets T
                     WHERE T.CustomerGUID = I.CustomerGUID AND T.WorldServerID = I.WorldServerID
                        AND T.MapID = I.MapID AND T.ServerType = 1)
                    OR NOT EXISTS (SELECT 1 FROM LauncherZoneTargets T WHERE T.CustomerGUID = I.CustomerGUID
                        AND T.MapID = I.MapID AND T.ServerType = 1))
                AND (R.CharacterID IS NOT NULL OR @SoftPlayerCap > COALESCE(J.Pending, 0) +
                    CASE WHEN COALESCE(J.Claimed, 0) > I.NumberOfReportedPlayers
                    THEN J.Claimed ELSE I.NumberOfReportedPlayers END)
            ORDER BY CASE WHEN R.CharacterID IS NOT NULL THEN 0 ELSE 1 END,
                I.Status DESC, I.IsMinimumInstance DESC, I.NumberOfReportedPlayers + COALESCE(J.Pending, 0), I.MapInstanceID",
            parameters, transaction);

        WorldServers host;
        var newlyReserved = instance == null;
        if (newlyReserved)
            (instance, host) = await ReserveOnDemand(map.MapId, playerGroupId, transaction);
        else
            host = await connection.QuerySingleAsync<WorldServers>(GenericQueries.GetWorldByID,
                new { customerGuid, instance.WorldServerId }, transaction);
        if (instance == null)
            return (null, null, false);

        await connection.ExecuteAsync(@"DELETE FROM ZoneJoinReservations WHERE CustomerGUID = @customerGuid
                AND (CharacterID = @characterId OR ExpiresAtUtc <= @now);
            INSERT INTO ZoneJoinReservations (CustomerGUID, CharacterID, MapInstanceID, ExpiresAtUtc)
                VALUES (@customerGuid, @characterId, @MapInstanceId, @expires)",
            new { customerGuid, characterId, instance.MapInstanceId, now = DateTime.UtcNow, expires = DateTime.UtcNow.AddMinutes(2) }, transaction);
        await transaction.CommitAsync();
        return (instance, host, newlyReserved && host.LauncherRunId == null);
    }

    private async Task<(MapInstances Instance, WorldServers Host)> ReserveOnDemand(int mapId, int playerGroupId,
        DbTransaction transaction)
    {

        var hosts = await connection.QueryAsync<WorldServers>($@"
            SELECT W.* FROM WorldServers W
            WHERE W.CustomerGUID = @customerGuid AND W.ServerStatus = 1 AND W.ActiveStartTime IS NOT NULL
                AND (W.LauncherRunId IS NULL OR W.LauncherLeaseUntilUtc > {UtcNow})
                AND (W.LauncherRunId IS NULL OR EXISTS (SELECT 1 FROM LauncherZoneTargets T
                     WHERE T.CustomerGUID = W.CustomerGUID AND T.WorldServerID = W.WorldServerID AND T.MapID = @mapId))
                AND (EXISTS (SELECT 1 FROM LauncherZoneTargets T WHERE T.CustomerGUID = W.CustomerGUID
                            AND T.WorldServerID = W.WorldServerID AND T.MapID = @MapId AND T.ServerType = 1)
                    OR NOT EXISTS (SELECT 1 FROM LauncherZoneTargets T WHERE T.CustomerGUID = W.CustomerGUID
                                   AND T.MapID = @MapId AND T.ServerType = 1))
            ORDER BY (SELECT COUNT(*) FROM MapInstances I WHERE I.CustomerGUID = W.CustomerGUID
                      AND I.WorldServerID = W.WorldServerID), W.WorldServerID",
            new { customerGuid, mapId }, transaction);

        foreach (var host in hosts)
        {
            var instance = await Reserve(host, mapId, playerGroupId, false, transaction);
            if (instance == null)
                continue;
            return (instance, host);
        }
        return (null, null);
    }

    private async Task<MapInstances> Reserve(WorldServers host, int mapId, int playerGroupId, bool minimum,
        DbTransaction transaction)
    {
        if (host.StartingMapInstancePort < 1 || host.MaxNumberOfInstances < 1 ||
            host.MaxNumberOfInstances > 65536 - host.StartingMapInstancePort)
            return null;

        var reservedPorts = (await connection.QueryAsync<int>(GenericQueries.GetPortsInUseByWorldServer,
            new { customerGuid, host.WorldServerId }, transaction)).ToHashSet();
        if (reservedPorts.Count >= host.MaxNumberOfInstances)
            return null;
        var otherPorts = await connection.QueryAsync<int>($@"
            SELECT I.Port FROM MapInstances I JOIN WorldServers W
                ON W.CustomerGUID = I.CustomerGUID AND W.WorldServerID = I.WorldServerID
            WHERE W.CustomerGUID = @customerGuid AND W.WorldServerID <> @WorldServerId AND W.ServerIP = @ServerIp
                AND W.ActiveStartTime IS NOT NULL AND (W.LauncherRunId IS NULL OR W.LauncherLeaseUntilUtc > {UtcNow})
            UNION SELECT Port FROM EdgeServers WHERE CustomerGUID = @customerGuid AND Host = @ServerIp",
            new { customerGuid, host.WorldServerId, host.ServerIp }, transaction);
        reservedPorts.UnionWith(otherPorts);

        var port = Enumerable.Range(host.StartingMapInstancePort, host.MaxNumberOfInstances)
            .FirstOrDefault(candidate => !reservedPorts.Contains(candidate));
        if (port == 0)
            return null;

        var id = await connection.QuerySingleAsync<int>(postgres ? PostgresQueries.AddMapInstance : MSSQLQueries.AddMapInstance,
            new { customerGuid, host.WorldServerId, mapId, port, playerGroupId }, transaction);
        if (minimum)
            await connection.ExecuteAsync("UPDATE MapInstances SET IsMinimumInstance = 1 WHERE CustomerGUID = @customerGuid AND MapInstanceID = @id",
                new { customerGuid, id }, transaction);

        return new MapInstances
        {
            CustomerGuid = customerGuid, WorldServerId = host.WorldServerId, MapId = mapId,
            MapInstanceId = id, Port = port, Status = 1, PlayerGroupId = playerGroupId,
            IsMinimumInstance = minimum ? 1 : 0
        };
    }

    public async Task<ReconcileLauncherResult> Reconcile(ReconcileLauncherRequest request, string credential)
    {
        await using var transaction = await LockCustomer();
        var host = await connection.QuerySingleOrDefaultAsync<WorldServers>(
            "SELECT * FROM WorldServers WHERE CustomerGUID = @customerGuid AND ZoneServerGUID = @LauncherGuid",
            new { customerGuid, request.LauncherGuid }, transaction);
        if (host == null)
            return Error("The launcher is not registered.");
        var now = DateTime.UtcNow;
        var instanceNow = await connection.QuerySingleAsync<DateTime>($"SELECT {InstanceNow}", transaction: transaction);
        if (host.LauncherRunId != request.RunId && host.ActiveStartTime != null && host.LauncherLeaseUntilUtc > now)
            return Error("Another process is running with this LauncherGuid.");
        if (request.Stopping && host.LauncherRunId != request.RunId)
            return Error("This launcher run no longer owns the host.");
        if (request.Zones.Sum(zone => (long)zone.MinimumRunningInstances) > host.MaxNumberOfInstances)
            return Error("The configured zone minimums exceed the launcher's instance limit.");

        var maps = new Dictionary<int, LauncherZoneTarget>();
        foreach (var zone in request.Zones)
        {
            var map = await connection.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
                new { customerGuid, zone.ZoneName }, transaction);
            if (map == null || !maps.TryAdd(map.MapId, zone))
                return Error($"Unknown or duplicate zone '{zone.ZoneName}'.");
            var conflicts = await connection.ExecuteScalarAsync<int>($@"
                SELECT COUNT(*) FROM LauncherZoneTargets T
                JOIN WorldServers W ON W.CustomerGUID = T.CustomerGUID AND W.WorldServerID = T.WorldServerID
                WHERE T.CustomerGUID = @customerGuid AND T.MapID = @MapId AND T.WorldServerID <> @WorldServerId
                    AND T.ServerType <> @serverType AND W.ActiveStartTime IS NOT NULL AND W.LauncherLeaseUntilUtc > {UtcNow}",
                new { customerGuid, map.MapId, host.WorldServerId, serverType = (int)zone.ServerType }, transaction);
            if (conflicts != 0)
                return Error($"Zone '{zone.ZoneName}' is configured with another server type on an active launcher.");
        }

        var hostKey = new { customerGuid, host.WorldServerId };
        var rows = (await connection.QueryAsync<Instance>(@"
            SELECT I.*, M.ZoneName, M.MapName, M.MinutesToShutdownAfterEmpty
            FROM MapInstances I JOIN Maps M ON M.CustomerGUID = I.CustomerGUID AND M.MapID = I.MapID
            WHERE I.CustomerGUID = @customerGuid AND I.WorldServerID = @WorldServerId",
            hostKey, transaction)).ToList();
        var reported = request.Processes.ToDictionary(process => process.InstanceId);
        var commands = new List<LauncherInstanceCommand>();

        if (request.Stopping)
        {
            foreach (var row in rows)
                await Remove(row, transaction);
            await connection.ExecuteAsync(GenericQueries.UpdateWorldServerStatus,
                new { customerGuid, host.WorldServerId, ServerStatus = 0 }, transaction);
            await transaction.CommitAsync();
            return new ReconcileLauncherResult(host.WorldServerId, Array.Empty<LauncherInstanceCommand>(), null);
        }

        var knownInstances = rows.Select(row => row.MapInstanceId).ToHashSet();
        commands.AddRange(reported.Keys.Where(id => !knownInstances.Contains(id))
            .Select(id => new LauncherInstanceCommand(id, null, null, 0, null, true)));

        foreach (var row in rows.ToArray())
        {
            var instanceId = row.MapInstanceId;
            var found = reported.TryGetValue(instanceId, out var process);
            if (host.LauncherRunId != request.RunId || !found && row.Status != 1)
            {
                await Remove(row, transaction);
                rows.Remove(row);
                continue;
            }

            if (row.EdgeServerId.HasValue && found && row.Status != 3)
            {
                var players = process.EdgePlayers.GetValueOrDefault();
                var ready = process.EdgePlayers.HasValue;
                await connection.ExecuteAsync($@"UPDATE MapInstances SET Status = @status,
                    LastUpdateFromServer = CASE WHEN @ready = @enabled THEN {InstanceNow} ELSE LastUpdateFromServer END,
                    NumberOfReportedPlayers = @players,
                    LastServerEmptyDate = CASE WHEN @players = 0 THEN COALESCE(LastServerEmptyDate, {InstanceNow}) ELSE NULL END
                    WHERE CustomerGUID = @customerGuid AND MapInstanceID = @instanceId",
                    new { customerGuid, instanceId, status = ready ? 2 : 1, players, ready, enabled = true }, transaction);
                await connection.ExecuteAsync(@"UPDATE EdgeServers SET IsActive = @ready
                    WHERE CustomerGUID = @customerGuid AND EdgeServerID = @EdgeServerId",
                    new { customerGuid, row.EdgeServerId, ready }, transaction);
                row.Status = ready ? 2 : 1;
                row.NumberOfReportedPlayers = players;
            }

            if (row.Status == 1 && instanceNow - row.LastUpdateFromServer.GetValueOrDefault(instanceNow) > TimeSpan.FromMinutes(2))
            {
                await connection.ExecuteAsync(@"UPDATE MapInstances SET Status = 3
                    WHERE CustomerGUID = @customerGuid AND MapInstanceID = @instanceId AND Status = 1",
                    new { customerGuid, instanceId }, transaction);
                row.Status = 3;
            }

            if (row.Status == 2 && row.IsMinimumInstance == 0 && row.MinutesToShutdownAfterEmpty > 0 &&
                row.NumberOfReportedPlayers == 0 && await MarkIdle(row, instanceNow, transaction))
                row.Status = 3;

            if (row.Status == 3)
            {
                await connection.ExecuteAsync(@"UPDATE EdgeServers SET IsActive = @active
                    WHERE CustomerGUID = @customerGuid AND EdgeServerID = @EdgeServerId",
                    new { customerGuid, row.EdgeServerId, active = false }, transaction);
                commands.Add(Command(row, true));
            }
        }

        await connection.ExecuteAsync("DELETE FROM LauncherZoneTargets WHERE CustomerGUID = @customerGuid AND WorldServerID = @WorldServerId", hostKey, transaction);
        foreach (var (mapId, zone) in maps)
        {
            await connection.ExecuteAsync(@"INSERT INTO LauncherZoneTargets (CustomerGUID, WorldServerID, MapID, ServerType)
                VALUES (@customerGuid, @WorldServerId, @mapId, @serverType)",
                new { customerGuid, host.WorldServerId, mapId, serverType = (int)zone.ServerType }, transaction);

            var zoneRows = rows.Where(row => row.MapId == mapId && row.Status != 3).ToList();
            var minimumCount = zoneRows.Count(row => row.IsMinimumInstance == 1);
            for (var count = minimumCount; count < zone.MinimumRunningInstances; count++)
            {
                var instance = await Reserve(host, mapId, 0, true, transaction);
                if (instance == null)
                    break;
                zoneRows.Add(await connection.QuerySingleAsync<Instance>(@"SELECT I.*, M.ZoneName, M.MapName, M.MinutesToShutdownAfterEmpty
                    FROM MapInstances I JOIN Maps M ON M.CustomerGUID = I.CustomerGUID AND M.MapID = I.MapID
                    WHERE I.CustomerGUID = @customerGuid AND I.MapInstanceID = @MapInstanceId",
                    new { customerGuid, instance.MapInstanceId }, transaction));
            }

            foreach (var row in zoneRows.Where(row => row.Status == 1 && !reported.ContainsKey(row.MapInstanceId)))
            {
                if (zone.ServerType == ZoneServerType.NiluxEdgeServer && !row.EdgeServerId.HasValue)
                    row.EdgeServerId = await CreateEdge(host, row, request.RunId, credential, transaction);
                commands.Add(Command(row, false));
            }
        }

        // The queue still handles ordinary UE launches. Replaying unclaimed reservations through this response
        // also makes launch delivery recoverable if publication failed or the launcher was temporarily offline.
        commands.AddRange(rows.Where(row => row.Status == 1 && !maps.ContainsKey(row.MapId) &&
            !reported.ContainsKey(row.MapInstanceId)).Select(row => Command(row, false)));

        await connection.ExecuteAsync($@"UPDATE WorldServers SET LauncherRunId = @RunId,
            LauncherLeaseUntilUtc = @lease, ActiveStartTime = COALESCE(ActiveStartTime, {UtcNow}), ServerStatus = 1
            WHERE CustomerGUID = @customerGuid AND WorldServerID = @WorldServerId",
            new { customerGuid, host.WorldServerId, request.RunId, lease = now.AddSeconds(90) }, transaction);
        await transaction.CommitAsync();
        return new ReconcileLauncherResult(host.WorldServerId, commands.ToArray(), null);
    }

    private async Task<int> CreateEdge(WorldServers host, Instance row, Guid runId, string credential, DbTransaction transaction)
    {
        var edgeId = await connection.QuerySingleAsync<int>(postgres ? PostgresQueries.AddEdgeServer : MSSQLQueries.AddEdgeServer,
            new { customerGuid, Host = host.ServerIp, row.Port, IsActive = false }, transaction);
        var hash = ServerCredentials.Hash(ReconcileLauncherRequest.EdgeCredential(credential, runId, row.MapInstanceId));
        await connection.ExecuteAsync(postgres ? PostgresQueries.ProvisionEdgeServerCredential : MSSQLQueries.ProvisionEdgeServerCredential,
            new { customerGuid, EdgeServerId = edgeId, Hash = hash, Inactive = false }, transaction);
        await connection.ExecuteAsync("UPDATE MapInstances SET EdgeServerID = @edgeId WHERE CustomerGUID = @customerGuid AND MapInstanceID = @MapInstanceId",
            new { customerGuid, row.MapInstanceId, edgeId }, transaction);
        return edgeId;
    }

    private async Task<bool> MarkIdle(Instance row, DateTime instanceNow, DbTransaction transaction)
    {
        var cutoff = instanceNow.AddMinutes(-row.MinutesToShutdownAfterEmpty);
        return await connection.ExecuteAsync($@"UPDATE MapInstances SET Status = 3
            WHERE CustomerGUID = @customerGuid AND MapInstanceID = @MapInstanceId AND Status = 2
                AND NumberOfReportedPlayers = 0 AND COALESCE(LastServerEmptyDate, LastUpdateFromServer) < @cutoff
                AND NOT EXISTS (SELECT 1 FROM ZoneJoinReservations A WHERE A.CustomerGUID = @customerGuid
                                AND A.MapInstanceID = @MapInstanceId AND A.ExpiresAtUtc > {UtcNow})",
            new { customerGuid, row.MapInstanceId, cutoff }, transaction) == 1;
    }

    private async Task Remove(Instance row, DbTransaction transaction)
    {
        var key = new { customerGuid, row.MapInstanceId, row.EdgeServerId };
        await connection.ExecuteAsync(@"DELETE FROM ZoneJoinReservations WHERE CustomerGUID = @customerGuid AND MapInstanceID = @MapInstanceId;
            DELETE FROM CharOnMapInstance WHERE CustomerGUID = @customerGuid AND MapInstanceID = @MapInstanceId;
            DELETE FROM MapInstances WHERE CustomerGUID = @customerGuid AND MapInstanceID = @MapInstanceId;
            DELETE FROM EdgeServers WHERE CustomerGUID = @customerGuid AND EdgeServerID = @EdgeServerId", key, transaction);
    }

    private static LauncherInstanceCommand Command(Instance row, bool stop) =>
        new(row.MapInstanceId, row.ZoneName, row.MapName, row.Port, row.EdgeServerId, stop);

    private static ReconcileLauncherResult Error(string message) => new(0, Array.Empty<LauncherInstanceCommand>(), message);

    private sealed class Instance : MapInstances
    {
        public string ZoneName { get; set; }
        public string MapName { get; set; }
        public int MinutesToShutdownAfterEmpty { get; set; }
    }
}
