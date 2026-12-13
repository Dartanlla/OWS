using System;
using System.Security.Cryptography;
using System.Text;
using OWSShared.Options;

namespace OWSShared.RequestPayloads;

public sealed class ReconcileLauncherRequest
{
    public Guid LauncherGuid { get; set; }
    public Guid RunId { get; set; }
    public bool Stopping { get; set; }
    public LauncherZoneTarget[] Zones { get; set; } = Array.Empty<LauncherZoneTarget>();
    public LauncherProcessReport[] Processes { get; set; } = Array.Empty<LauncherProcessReport>();

    public static string EdgeCredential(string launcherCredential, Guid runId, int instanceId) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(launcherCredential),
            Encoding.UTF8.GetBytes(FormattableString.Invariant($"ows-managed-edge:{runId:D}:{instanceId}"))));
}

public sealed record LauncherZoneTarget(string ZoneName, ZoneServerType ServerType, int MinimumRunningInstances);

// A null player count means that the managed Edge has yet to report readiness.
public sealed record LauncherProcessReport(int InstanceId, int? EdgePlayers);

public sealed record LauncherInstanceCommand(int InstanceId, string ZoneName, string MapName, int Port, int? EdgeServerId, bool Stop);

public sealed record ReconcileLauncherResult(int WorldServerId, LauncherInstanceCommand[] Instances, string Error);
