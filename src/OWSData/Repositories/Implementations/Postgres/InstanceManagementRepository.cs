using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using Npgsql;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSData.Models.Tables;
using OWSData.SQL;
using OWSShared.Options;

namespace OWSData.Repositories.Implementations.Postgres
{
    public class InstanceManagementRepository : IInstanceManagementRepository
    {
        private readonly IOptions<StorageOptions> _storageOptions;

        public InstanceManagementRepository(IOptions<StorageOptions> storageOptions)
        {
            _storageOptions = storageOptions;
        }

        private IDbConnection Connection => new NpgsqlConnection(_storageOptions.Value.OWSDBConnectionString);

        public async Task<OWSShared.RequestPayloads.ReconcileLauncherResult> ReconcileLauncher(Guid customerGuid,
            OWSShared.RequestPayloads.ReconcileLauncherRequest request, string launcherCredential)
        {
            await using var connection = (System.Data.Common.DbConnection)Connection;
            return await new LauncherCapacity(connection, true, customerGuid).Reconcile(request, launcherCredential);
        }

        public async Task<bool> RetireManagedInstance(Guid customerGuid, int worldServerId, int instanceId)
        {
            using var connection = Connection;
            return await connection.ExecuteAsync(GenericQueries.RetireManagedInstance, new { customerGuid, worldServerId, instanceId }) == 1;
        }

        public async Task<int> AddEdgeServer(Guid customerGuid, string host, int port, bool isActive)
        {
            using var connection = Connection;
            try
            {
                return await connection.QuerySingleOrDefaultAsync<int>(PostgresQueries.AddEdgeServer,
                    new { CustomerGUID = customerGuid, Host = host, Port = port, IsActive = isActive });
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation &&
                exception.ConstraintName == "uq_edgeservers_endpoint")
            {
                throw new EdgeServerEndpointInUseException(exception);
            }
        }

        public async Task<EdgeServers> GetEdgeServer(Guid customerGuid, int edgeServerId)
        {
            using var connection = Connection;
            return await connection.QuerySingleOrDefaultAsync<EdgeServers>(GenericQueries.GetEdgeServer,
                new { CustomerGUID = customerGuid, EdgeServerID = edgeServerId });
        }

        public async Task<IEnumerable<EdgeServers>> GetEdgeServers(Guid customerGuid, bool? isActive)
        {
            using var connection = Connection;
            return await connection.QueryAsync<EdgeServers>(GenericQueries.GetEdgeServers,
                new { CustomerGUID = customerGuid, IsActive = isActive });
        }

        public async Task<bool> UpdateEdgeServer(Guid customerGuid, int edgeServerId, string host, int port, bool isActive)
        {
            using var connection = Connection;
            try
            {
                return await connection.ExecuteAsync(PostgresQueries.UpdateEdgeServer,
                    new { CustomerGUID = customerGuid, EdgeServerID = edgeServerId, Host = host, Port = port, IsActive = isActive }) == 1;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation &&
                exception.ConstraintName == "uq_edgeservers_endpoint")
            {
                throw new EdgeServerEndpointInUseException(exception);
            }
        }

        public async Task<bool> DeleteEdgeServer(Guid customerGuid, int edgeServerId)
        {
            using var connection = Connection;
            return await connection.ExecuteAsync(GenericQueries.DeleteEdgeServer,
                new { CustomerGUID = customerGuid, EdgeServerID = edgeServerId }) == 1;
        }

        public async Task<int> AddMapInstance(Guid tenant, int worldServerId, int mapId, int port)
        {
            using var connection = Connection;
            return await connection.QuerySingleOrDefaultAsync<int>(PostgresQueries.AddMapInstanceForTenant,
                new { CustomerGUID = tenant, WorldServerID = worldServerId, MapID = mapId, Port = port, PlayerGroupID = (int?)null });
        }

        public async Task<IEnumerable<OWSData.Models.Tables.MapInstances>> GetReadyMapInstances(Guid tenant)
        {
            using var connection = Connection;
            return await connection.QueryAsync<OWSData.Models.Tables.MapInstances>(
                @"SELECT CustomerGUID, MapInstanceID, WorldServerID, MapID, Port, Status, PlayerGroupID,
                         NumberOfReportedPlayers, LastUpdateFromServer, LastServerEmptyDate
                  FROM MapInstances WHERE CustomerGUID = @tenant AND Status = 2", new { tenant });
        }

        public async Task<bool> HasReadyAssignment(Guid tenant, int characterId, Guid owner, int mapInstanceId, int edgeServerId)
        {
            using var connection = Connection;
            return await connection.QuerySingleAsync<long>(GenericQueries.HasReadyAssignment,
                new { CustomerGUID = tenant, CharacterID = characterId, UserGUID = owner, MapInstanceID = mapInstanceId, EdgeServerID = edgeServerId, Active = true, now = DateTime.UtcNow }) > 0;
        }

        public async Task<bool> ProvisionEdgeServerCredential(Guid tenant, int edgeServerId, string hash)
        {
            using var connection = Connection;
            return await connection.ExecuteAsync(PostgresQueries.ProvisionEdgeServerCredential,
                new { CustomerGUID = tenant, EdgeServerID = edgeServerId, Hash = hash, Inactive = false }) == 1;
        }

        public async Task<Guid?> AuthenticateActiveEdgeServer(int edgeServerId, string hash)
        {
            using var connection = Connection;
            return await connection.QuerySingleOrDefaultAsync<Guid?>(GenericQueries.AuthenticateActiveEdgeServer,
                new { EdgeServerID = edgeServerId, Hash = hash, Active = true, now = DateTime.UtcNow });
        }

        public async Task<bool> SetEdgeServerReady(Guid tenant, int edgeServerId, string hash)
        {
            using var connection = Connection;
            return await connection.ExecuteAsync(PostgresQueries.SetEdgeServerReady,
                new { CustomerGUID = tenant, EdgeServerID = edgeServerId, Hash = hash, Active = true }) == 1;
        }

        public async Task<bool> RevokeEdgeServerCredential(Guid tenant, int edgeServerId, string hash)
        {
            using var connection = Connection;
            return await connection.ExecuteAsync(PostgresQueries.RevokeEdgeServerCredential,
                new { CustomerGUID = tenant, EdgeServerID = edgeServerId, Hash = hash, Inactive = false }) == 1;
        }

        public async Task<GetServerInstanceFromPort> GetZoneInstance(Guid customerGUID, int zoneInstanceId)
        {
            GetServerInstanceFromPort output;

            try
            {
                using (var connection = (NpgsqlConnection)Connection)
                {
                    var parameter = new DynamicParameters();
                    parameter.Add("@CustomerGUID", customerGUID);
                    parameter.Add("@MapInstanceID", zoneInstanceId);

                    output = await connection.QuerySingleAsync<GetServerInstanceFromPort>(GenericQueries.GetMapInstance,
                        parameter,
                        commandType: CommandType.Text);
                }

                return output;
            }
            catch (Exception ex)
            {
                output = new GetServerInstanceFromPort();
                return output;
            }
        }

        public async Task<GetServerInstanceFromPort> GetServerInstanceFromPort(Guid customerGUID, string serverIP, int port)
        {
            GetServerInstanceFromPort output;

            try
            {
                using (var connection = (NpgsqlConnection)Connection)
                {
                    var parameter = new DynamicParameters();
                    parameter.Add("@CustomerGUID", customerGUID);
                    parameter.Add("@ServerIP", serverIP);
                    parameter.Add("@Port", port);

                    output = await connection.QuerySingleAsync<GetServerInstanceFromPort>(GenericQueries.GetMapInstancesByIpAndPort,
                        parameter,
                        commandType: CommandType.Text);
                }

                return output;
            }
            catch (Exception ex) {
                output = new GetServerInstanceFromPort();
                return output;
            }
        }

        public async Task<IEnumerable<GetZoneInstancesForWorldServer>> GetZoneInstancesForWorldServer(Guid customerGUID, int worldServerID)
        {
            IEnumerable<GetZoneInstancesForWorldServer> output;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameter = new DynamicParameters();
                parameter.Add("@CustomerGUID", customerGUID);
                parameter.Add("@WorldServerID", worldServerID);

                output = await connection.QueryAsync<GetZoneInstancesForWorldServer>(PostgresQueries.GetMapInstancesByWorldServerID,
                    parameter,
                    commandType: CommandType.Text);
            }


            return output;
        }

        public async Task<SuccessAndErrorMessage> SetZoneInstanceStatus(Guid customerGUID, int zoneInstanceID, int instanceStatus)
        {
            using var connection = Connection;
            var updated = await connection.ExecuteAsync(GenericQueries.UpdateMapInstanceStatus, new
            {
                CustomerGUID = customerGUID, MapInstanceID = zoneInstanceID, MapInstanceStatus = instanceStatus
            });
            return new SuccessAndErrorMessage
            {
                Success = updated == 1,
                ErrorMessage = updated == 1 ? "" : "The instance could not be updated."
            };
        }

        public async Task<SuccessAndErrorMessage> ShutDownWorldServer(Guid customerGUID, int worldServerID)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                await connection.OpenAsync();

                using (IDbTransaction transaction = connection.BeginTransaction())
                {
                    try
                    {
                        var parameter = new DynamicParameters();
                        parameter.Add("@CustomerGUID", customerGUID);
                        parameter.Add("@WorldServerID", worldServerID);
                        parameter.Add("@ServerStatus", 0);

                        await connection.ExecuteAsync(GenericQueries.RemoveAllCharactersFromAllInstancesByWorldID,
                            parameter,
                            commandType: CommandType.Text);

                        await connection.ExecuteAsync(GenericQueries.RemoveAllMapInstancesForWorldServer,
                            parameter,
                            commandType: CommandType.Text);

                        await connection.ExecuteAsync(GenericQueries.UpdateWorldServerStatus,
                            parameter,
                            commandType: CommandType.Text);

                        transaction.Commit();
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw new Exception("Database Exception in ShutDownWorldServer!");
                    }
                }
            }

            SuccessAndErrorMessage output = new SuccessAndErrorMessage()
            {
                Success = true,
                ErrorMessage = ""
            };

            return output;
        }

        public async Task<int> StartWorldServer(Guid customerGUID, string launcherGuid)
        {
            int worldServerId = -1;

            using (var connection = (NpgsqlConnection)Connection)
            {
                try
                {
                    var parameters = new
                    {
                        CustomerGUID = customerGUID,
                        ZoneServerGUID = launcherGuid
                    };

                    GetWorldServerID getWorldServerID = await connection.QueryFirstOrDefaultAsync<GetWorldServerID>(PostgresQueries.GetWorldServerSQL, parameters);

                    if (getWorldServerID != null)
                    {
                        worldServerId = getWorldServerID.WorldServerID;
                    }

                    if (worldServerId > 0)
                    {
                        var parameters2 = new
                        {
                            CustomerGUID = customerGUID,
                            WorldServerID = worldServerId
                        };

                        await connection.ExecuteAsync(PostgresQueries.UpdateWorldServerSQL, parameters2);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"StartWorldServer error: {ex.Message}");
                    return -1;
                }
            }

            return worldServerId;
        }

        public async Task<SuccessAndErrorMessage> UpdateNumberOfPlayers(Guid customerGuid, int zoneInstanceId, int numberOfPlayers)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var paremeters = new
                {
                    CustomerGUID = customerGuid,
                    ZoneInstanceID = zoneInstanceId,
                    NumberOfReportedPlayers = numberOfPlayers
                };

                _ = await connection.ExecuteAsync(PostgresQueries.UpdateNumberOfPlayersSQL, paremeters);
            }

            return new SuccessAndErrorMessage()
            {
                Success = true,
                ErrorMessage = ""
            };
        }

        public async Task<IEnumerable<GetZoneInstancesForZone>> GetZoneInstancesOfZone(Guid customerGUID, string ZoneName)
        {
            IEnumerable<GetZoneInstancesForZone> output;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                p.Add("@ZoneName", ZoneName);

                output = await connection.QueryAsync<GetZoneInstancesForZone>(PostgresQueries.GetZoneInstancesOfZone,
                    p,
                    commandType: CommandType.Text);
            }


            return output;
        }

        public async Task<GetCurrentWorldTime> GetCurrentWorldTime(Guid customerGUID)
        {
            GetCurrentWorldTime output;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);

                output = await connection.QuerySingleOrDefaultAsync<GetCurrentWorldTime>(PostgresQueries.GetCurrentWorldTime,
                    p,
                    commandType: CommandType.Text);
            }

            return output;
        }

        public async Task<SuccessAndErrorMessage> RegisterLauncher(Guid customerGUID, string launcherGuid, string serverIp, int maxNumberOfInstances, string internalServerIp, int startingInstancePort)
        {
            try
            {
                using (var connection = (NpgsqlConnection)Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@ZoneServerGUID", launcherGuid);
                    p.Add("@ServerIP", serverIp);
                    p.Add("@MaxNumberOfInstances", maxNumberOfInstances);
                    p.Add("@InternalServerIP", internalServerIp);
                    p.Add("@StartingMapInstancePort", startingInstancePort);

                    await connection.ExecuteAsync(PostgresQueries.AddOrUpdateWorldServerSQL,
                        p,
                        commandType: CommandType.Text);
                }

                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = true,
                    ErrorMessage = ""
                };

                return output;
            }
            catch (Exception ex)
            {
                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };

                return output;
            }
        }

        public async Task<SuccessAndErrorMessage> AddZone(Guid customerGUID, string mapName, string zoneName, string worldCompContainsFilter, string worldCompListFilter, int softPlayerCap, int hardPlayerCap, int mapMode)
        {
            try
            {
                using (var connection = (NpgsqlConnection)Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@MapID", 0);
                    p.Add("@MapName", mapName);
                    p.Add("@MapData", new byte[1]);
                    p.Add("@ZoneName", zoneName);
                    p.Add("@WorldCompContainsFilter", worldCompContainsFilter);
                    p.Add("@WorldCompListFilter", worldCompListFilter);
                    p.Add("@SoftPlayerCap", softPlayerCap);
                    p.Add("@HardPlayerCap", hardPlayerCap);
                    p.Add("@MapMode", mapMode);

                    await connection.ExecuteAsync(PostgresQueries.AddOrUpdateMapZone,
                        p,
                        commandType: CommandType.Text);
                }

                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = true,
                    ErrorMessage = ""
                };

                return output;
            }
            catch (Exception ex)
            {
                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };

                return output;
            }
        }

        public async Task<SuccessAndErrorMessage> UpdateZone(Guid customerGUID, int mapId, string mapName, string zoneName, string worldCompContainsFilter, string worldCompListFilter, int softPlayerCap, int hardPlayerCap, int mapMode)
        {
            try
            {
                using (var connection = (NpgsqlConnection)Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@MapID", mapId);
                    p.Add("@MapName", mapName);
                    p.Add("@MapData", new byte[1]);
                    p.Add("@ZoneName", zoneName);
                    p.Add("@WorldCompContainsFilter", worldCompContainsFilter);
                    p.Add("@WorldCompListFilter", worldCompListFilter);
                    p.Add("@SoftPlayerCap", softPlayerCap);
                    p.Add("@HardPlayerCap", hardPlayerCap);
                    p.Add("@MapMode", mapMode);

                    await connection.ExecuteAsync(PostgresQueries.AddOrUpdateMapZone,
                        p,
                        commandType: CommandType.Text);
                }

                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = true,
                    ErrorMessage = ""
                };

                return output;
            }
            catch (Exception ex)
            {
                SuccessAndErrorMessage output = new SuccessAndErrorMessage()
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };

                return output;
            }
        }
    }
}
