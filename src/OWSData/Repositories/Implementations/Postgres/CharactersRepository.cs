using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Npgsql;
using System.Threading.Tasks;
using Dapper.Transaction;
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
    public class CharactersRepository : ICharactersRepository
    {
        private readonly IOptions<StorageOptions> _storageOptions;

        public CharactersRepository(IOptions<StorageOptions> storageOptions)
        {
            _storageOptions = storageOptions;
        }

        private IDbConnection Connection => new NpgsqlConnection(_storageOptions.Value.OWSDBConnectionString);

        public async Task<bool> AddOwnedCharacterToMapInstance(Guid customerGuid, int characterId, Guid owner, int mapInstanceId)
        {
            using var connection = Connection;
            connection.Open();
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            var parameters = new DynamicParameters(new
            {
                CustomerGUID = customerGuid, CharacterID = characterId, UserGUID = owner, MapInstanceID = mapInstanceId, now = DateTime.UtcNow
            });

            var character = await connection.QuerySingleOrDefaultAsync<Characters>(
                GenericQueries.GetOwnedCharacterById, parameters, transaction);
            var zone = await connection.QuerySingleOrDefaultAsync<Maps>(
                GenericQueries.GetZoneName, parameters, transaction);
            var status = await connection.QuerySingleOrDefaultAsync<int>(GenericQueries.GetMapInstanceStatus, parameters, transaction);
            if (character == null || zone == null || status != 2)
                return false;

            parameters.Add("@ZoneName", zone.ZoneName);
            await connection.ExecuteAsync(GenericQueries.RemoveCharacterFromAllInstances, parameters, transaction);
            await connection.ExecuteAsync(GenericQueries.AddCharacterToInstance, parameters, transaction);
            await connection.ExecuteAsync(GenericQueries.UpdateCharacterZone, parameters, transaction);
            await connection.ExecuteAsync(GenericQueries.ClaimZoneJoinReservation, parameters, transaction);
            transaction.Commit();
            return true;
        }

        public async Task<IEnumerable<CustomCharacterData>> GetOwnedCharacterCustomData(Guid customerGuid, int characterId, Guid owner)
        {
            using var connection = Connection;
            return await connection.QueryAsync<CustomCharacterData>(GenericQueries.GetOwnedCharacterCustomData,
                new { CustomerGUID = customerGuid, CharacterID = characterId, UserGUID = owner });
        }

        public async Task AddOrUpdateCustomCharacterData(Guid customerGUID, AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", addOrUpdateCustomCharacterData.CharacterName);
                parameters.Add("@CustomFieldName", addOrUpdateCustomCharacterData.CustomFieldName);
                parameters.Add("@FieldValue", addOrUpdateCustomCharacterData.FieldValue);

                var outputCharacter = await connection.QuerySingleOrDefaultAsync<Characters>(GenericQueries.GetCharacterIDByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter.CharacterId > 0)
                {
                    parameters.Add("@CharacterID", outputCharacter.CharacterId);

                    var hasCustomCharacterData = await connection.QuerySingleOrDefaultAsync<int>(GenericQueries.HasCustomCharacterDataForField,
                        parameters,
                        commandType: CommandType.Text);

                    if (hasCustomCharacterData > 0)
                    {
                        await connection.ExecuteAsync(GenericQueries.UpdateCharacterCustomDataField,
                            parameters,
                            commandType: CommandType.Text);
                    }
                    else
                    {
                        await connection.ExecuteAsync(GenericQueries.AddCharacterCustomDataField,
                            parameters,
                            commandType: CommandType.Text);
                    }
                }
            }
        }

        public async Task<MapInstances> CheckMapInstanceStatus(Guid customerGUID, int mapInstanceID)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@MapInstanceID", mapInstanceID);
                parameters.Add("@now", DateTime.UtcNow);

                var outputObject = await connection.QuerySingleOrDefaultAsync<MapInstances>(GenericQueries.GetMapInstanceStatus,
                    parameters,
                    commandType: CommandType.Text);

                if (outputObject == null)
                {
                    return new MapInstances();
                }

                return outputObject;
            }
        }

        public async Task CleanUpInstances(Guid customerGuid)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                await connection.OpenAsync();

                using (IDbTransaction transaction = connection.BeginTransaction())
                {
                    try
                    {
                        var parameters = new DynamicParameters();
                        parameters.Add("@CustomerGUID", customerGuid);
                        parameters.Add("@CharacterMinutes", 1); // TODO Add Configuration Parameter
                        parameters.Add("@MapMinutes", 2); // TODO Add Configuration Parameter

                        await transaction.ExecuteAsync(PostgresQueries.RemoveCharactersFromAllInactiveInstances,
                            parameters,
                            commandType: CommandType.Text);

                        var outputMapInstances = await transaction.QueryAsync<int>(
                            PostgresQueries.GetAllInactiveMapInstances,
                            parameters,
                            commandType: CommandType.Text);

                        if (outputMapInstances.Any())
                        {
                            parameters.Add("@MapInstances", outputMapInstances);

                            await transaction.ExecuteAsync(PostgresQueries.RemoveCharacterFromInstances,
                                parameters,
                                commandType: CommandType.Text);

                            await transaction.ExecuteAsync(PostgresQueries.RemoveMapInstances,
                                parameters,
                                commandType: CommandType.Text);

                        }

                        transaction.Commit();
                    }
                    catch (NpgsqlException ex)
                    {
                        Console.WriteLine($"Error opening PostgreSQL connection: {ex.Message}");
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw new Exception("Database Exception in CleanUpInstances!");
                    }
                }
            }
        }

        public async Task<GetCharByCharName> GetCharByCharName(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharByCharName> outputCharacter;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCharacter = await connection.QueryAsync<GetCharByCharName>(GenericQueries.GetCharByCharName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCharacter.FirstOrDefault();
        }

        public async Task<GetCharByCharName> GetCharByCharId(Guid customerGUID, int characterId)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var characters = await connection.QueryAsync<GetCharByCharName>(GenericQueries.GetCharByCharId,
                    new { CustomerGUID = customerGUID, CharacterID = characterId },
                    commandType: CommandType.Text);
                return characters.FirstOrDefault();
            }
        }

        public async Task<IEnumerable<CustomCharacterData>> GetCustomCharacterData(Guid customerGUID, string characterName)
        {
            IEnumerable<CustomCharacterData> outputCustomCharacterDataRows;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCustomCharacterDataRows = await connection.QueryAsync<CustomCharacterData>(GenericQueries.GetCharacterCustomDataByName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCustomCharacterDataRows;
        }
        public async Task<IEnumerable<DefaultCustomData>> GetDefaultCustomCharacterData(Guid customerGUID, string defaultSetName)
        {
            IEnumerable<DefaultCustomData> outputDefaultCustomCharacterDataRows;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@DefaultSetName", defaultSetName);

                outputDefaultCustomCharacterDataRows = await connection.QueryAsync<DefaultCustomData>(GenericQueries.GetDefaultCustomCharacterDataByDefaultSetName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputDefaultCustomCharacterDataRows;
        }

        public Task<JoinMapByCharName> JoinMapByCharName(Guid customerGUID, string characterName, string zoneName, int playerGroupType) =>
            JoinMap(customerGUID, characterName, null, null, zoneName, playerGroupType);

        public Task<JoinMapByCharName> JoinMapByCharacterId(Guid customerGuid, int characterId, Guid owner, string zoneName, int playerGroupType) =>
            JoinMap(customerGuid, null, characterId, owner, zoneName, playerGroupType);

        private async Task<JoinMapByCharName> JoinMap(Guid customerGUID, string characterName, int? characterId, Guid? owner, string zoneName, int playerGroupType)
        {
            // TODO: Run Cleanup here for now. Later this can get moved to a scheduler to run periodically.
            await CleanUpInstances(customerGUID);

            JoinMapByCharName outputObject = new JoinMapByCharName();

            string serverIp = "";
            int? worldServerId = 0;
            string worldServerIp = "";
            int worldServerPort = 0;
            int port = 0;
            int mapInstanceID = 0;
            string mapNameToStart = "";
            int? mapInstanceStatus = 0;
            bool needToStartupMap = false;
            bool enableAutoLoopback = false;
            bool noPortForwarding = false;

            outputObject = new JoinMapByCharName()
            {
                ServerIP = serverIp,
                Port = port,
                WorldServerID = -1,
                WorldServerIP = worldServerIp,
                WorldServerPort = worldServerPort,
                MapInstanceID = mapInstanceID,
                MapNameToStart = mapNameToStart,
                MapInstanceStatus = -1,
                NeedToStartupMap = false,
                EnableAutoLoopback = false,
                NoPortForwarding = false
            };

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);
                parameters.Add("@CharacterID", characterId);
                parameters.Add("@UserGUID", owner);
                parameters.Add("@ZoneName", zoneName);
                parameters.Add("@PlayerGroupType", playerGroupType);

                Maps outputMap = await connection.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputMap == null)
                {
                    Console.WriteLine($"CharactersRepository: JoinMapByCharName - Unable to find Zone Name: {zoneName} for CustomerGUID: {customerGUID}  Check your Maps table for this row!");

                    return outputObject;
                }

                Characters outputCharacter = await connection.QuerySingleOrDefaultAsync<Characters>(characterId.HasValue ? GenericQueries.GetOwnedCharacterById : GenericQueries.GetCharacterByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter == null)
                {
                    Console.WriteLine($"CharactersRepository: JoinMapByCharName - Unable to find Character by Name: {characterName} for CustomerGUID: {customerGUID}");

                    return outputObject;
                }

                Customers outputCustomer = await connection.QuerySingleOrDefaultAsync<Customers>(GenericQueries.GetCustomer,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCustomer == null)
                {
                    Console.WriteLine($"CharactersRepository: JoinMapByCharName - Unable to find Customer for CustomerGUID: {customerGUID}");

                    return outputObject;
                }

                PlayerGroup outputPlayerGroup = new PlayerGroup();

                if (playerGroupType > 0)
                {
                    outputPlayerGroup = await connection.QuerySingleOrDefaultAsync<PlayerGroup>(GenericQueries.GetPlayerGroupIDByType,
                        parameters,
                        commandType: CommandType.Text);
                }
                else
                {
                    outputPlayerGroup.PlayerGroupId = 0;
                }

                if (playerGroupType > 0 && outputPlayerGroup == null)
                    return outputObject;
                await using var routingConnection = (System.Data.Common.DbConnection)Connection;
                var (instance, host, sendLaunchMessage) = await new LauncherCapacity(routingConnection, true, customerGUID)
                    .Join(outputMap, outputPlayerGroup?.PlayerGroupId ?? 0, outputCharacter.CharacterId);
                if (instance == null)
                    return outputObject;

                outputObject.NeedToStartupMap = sendLaunchMessage;
                outputObject.WorldServerID = host.WorldServerId;
                outputObject.ServerIP = outputCharacter.IsInternalNetworkTestUser ? "127.0.0.1" : host.ServerIp;
                outputObject.WorldServerIP = host.InternalServerIp;
                outputObject.WorldServerPort = host.Port;
                outputObject.Port = instance.Port;
                outputObject.MapInstanceID = instance.MapInstanceId;
                outputObject.MapInstanceStatus = instance.Status;
                outputObject.MapNameToStart = outputMap.MapName;
                outputObject.EdgeServerId = instance.EdgeServerId;
            }

            return outputObject;
        }

        public async Task<MapInstances> SpinUpInstance(Guid customerGUID, string zoneName, int playerGroupId = 0)
        {
            await using var connection = (System.Data.Common.DbConnection)Connection;
            return await new LauncherCapacity(connection, true, customerGUID).ReserveOnDemand(zoneName, playerGroupId);
        }

        public async Task UpdateCharacterStats(UpdateCharacterStats updateCharacterStats)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                await connection.ExecuteAsync(GenericQueries.UpdateCharacterStats.Replace("@CustomerGUID", "@CustomerGUID::uuid"), // NOTE Postgres text=>uuid
                    updateCharacterStats,
                    commandType: CommandType.Text);
            }
        }

        public async Task UpdatePosition(Guid customerGUID, string characterName, string mapName, float X, float Y, float Z, float RX, float RY, float RZ)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                p.Add("@CharName", characterName);
                p.Add("@MapName", mapName);
                p.Add("@X", X);
                p.Add("@Y", Y);
                p.Add("@Z", Z + 1);
                p.Add("@RX", RX);
                p.Add("@RY", RY);
                p.Add("@RZ", RZ);

                if (mapName != String.Empty)
                {
                    await connection.ExecuteAsync(GenericQueries.UpdateCharacterPositionAndMap,
                        p,
                        commandType: CommandType.Text);
                }
                else
                {
                    await connection.ExecuteAsync(GenericQueries.UpdateCharacterPosition,
                        p,
                        commandType: CommandType.Text);
                }

                await connection.ExecuteAsync(PostgresQueries.UpdateUserLastAccess,
                    p,
                    commandType: CommandType.Text);
            }
        }

        public async Task PlayerLogout(Guid customerGUID, string characterName)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                var outputCharacter = await connection.QuerySingleOrDefaultAsync<Characters>(GenericQueries.GetCharacterIDByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter.CharacterId > 0)
                {
                    parameters.Add("@CharacterID", outputCharacter.CharacterId);

                    await connection.ExecuteAsync(GenericQueries.RemoveCharacterFromAllInstances,
                        parameters,
                        commandType: CommandType.Text);
                }
            }
        }

        public async Task AddAbilityToCharacter(Guid customerGUID, string abilityName, string characterName, int abilityLevel, string charHasAbilitiesCustomJSON)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName,
                    AbilityLevel = abilityLevel,
                    CharHasAbilitiesCustomJSON = charHasAbilitiesCustomJSON
                };

                var outputCharacterAbility = await connection.QuerySingleOrDefaultAsync<GlobalData>(GenericQueries.GetCharacterAbilityByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacterAbility == null)
                {
                    await connection.ExecuteAsync(PostgresQueries.AddAbilityToCharacter,
                        parameters,
                        commandType: CommandType.Text);
                }
            }
        }

        public async Task<IEnumerable<Abilities>> GetAbilities(Guid customerGUID)
        {
            IEnumerable<Abilities> outputGetAbilities;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);

                outputGetAbilities = await connection.QueryAsync<Abilities>(GenericQueries.GetAbilities,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputGetAbilities;
        }

        public async Task<IEnumerable<GetCharacterAbilities>> GetCharacterAbilities(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharacterAbilities> outputGetCharacterAbilities;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputGetCharacterAbilities = await connection.QueryAsync<GetCharacterAbilities>(GenericQueries.GetCharacterAbilities,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputGetCharacterAbilities;
        }

        public async Task<IEnumerable<GetAbilityBars>> GetAbilityBars(Guid customerGUID, string characterName)
        {
            IEnumerable<GetAbilityBars> outputGetAbilityBars;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputGetAbilityBars = await connection.QueryAsync<GetAbilityBars>(GenericQueries.GetCharacterAbilityBars,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputGetAbilityBars;
        }

        public async Task<IEnumerable<GetAbilityBarsAndAbilities>> GetAbilityBarsAndAbilities(Guid customerGUID, string characterName)
        {
            IEnumerable<GetAbilityBarsAndAbilities> outputGetAbilityBarsAndAbilities;

            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputGetAbilityBarsAndAbilities = await connection.QueryAsync<GetAbilityBarsAndAbilities>(GenericQueries.GetCharacterAbilityBarsAndAbilities,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputGetAbilityBarsAndAbilities;
        }

        public async Task RemoveAbilityFromCharacter(Guid customerGUID, string abilityName, string characterName)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName
                };

                await connection.ExecuteAsync(PostgresQueries.RemoveAbilityFromCharacter, parameters);
            }
        }

        public async Task UpdateAbilityOnCharacter(Guid customerGUID, string abilityName, string characterName, int abilityLevel, string charHasAbilitiesCustomJSON)
        {
            using (var connection = (NpgsqlConnection)Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName,
                    AbilityLevel = abilityLevel,
                    CharHasAbilitiesCustomJSON = charHasAbilitiesCustomJSON
                };

                await connection.ExecuteAsync(PostgresQueries.UpdateAbilityOnCharacter, parameters);
            }
        }
    }
}
