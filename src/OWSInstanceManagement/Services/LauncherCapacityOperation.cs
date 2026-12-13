using System;
using System.Linq;
using System.Threading.Tasks;
using OWSData.Repositories.Interfaces;
using OWSShared.Options;
using OWSShared.RequestPayloads;

namespace OWSInstanceManagement.Services;

public static class LauncherCapacityOperation
{
    public static async Task<(int Status, object Payload)> Execute(Guid customerGuid, ReconcileLauncherRequest request,
        string credential, IInstanceManagementRepository repository)
    {
        if (!ServerCredentials.Matches(ServerCredentials.LauncherVariable, credential))
            return (401, new { ErrorMessage = "Invalid launcher credential." });
        if (customerGuid == Guid.Empty || request == null || request.LauncherGuid == Guid.Empty || request.RunId == Guid.Empty ||
            request.Zones == null || request.Processes == null ||
            request.Zones.Any(zone => zone == null || string.IsNullOrWhiteSpace(zone.ZoneName) ||
                !Enum.IsDefined(zone.ServerType) || zone.MinimumRunningInstances < 0) ||
            request.Processes.Any(process => process == null || process.InstanceId <= 0 || process.EdgePlayers < 0) ||
            request.Processes.Select(process => process.InstanceId).Distinct().Count() != request.Processes.Length)
            return (400, new { ErrorMessage = "Invalid launcher configuration or process report." });

        var result = await repository.ReconcileLauncher(customerGuid, request, credential);
        return result.Error == null ? (200, result) : (409, result);
    }
}
