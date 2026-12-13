---
layout: default
title: Instance Launcher
parent: Systems
nav_order: 2
permalink: /systems/instance-launcher/
---

# Instance Launcher

The Instance Launcher is the host-side application that runs Unreal dedicated server processes. Run a launcher on each machine you want OWS to use for zone instances. The host needs the Unreal server executable or the editor and project used for local development, plus the maps it will serve.

## How it works

At startup the launcher registers with Instance Management using its launcher identity, connection address, and port range. OWS associates the launcher with a world server ID. The launcher then listens for start and stop messages addressed to that host. Its messaging configuration must match the Instance Management deployment.

For a start request, the launcher builds a command line from its local Unreal settings and the requested map and port. It starts the process and records the process ID against the zone instance. The Unreal server reports when it is ready for players. For a stop request, the launcher looks up the process by zone instance and stops it.

The starter-project configuration uses `PathToDedicatedServer` and `PathToUProject`. For a local walkthrough, see the [UE5 Starter Project]({% link getting-started/starter-project/ue5.md %}).

## Keep zone instances running

Set `Zones` under `OWSInstanceLauncherOptions` to configure a launcher's zone capacity. Use the OWS zone name as the key, even when it differs from the Unreal map name. Each launcher needs its own `LauncherGuid`. Use disjoint port ranges when launchers share a host.

```json
{
  "OWSInstanceLauncherOptions": {
    "LauncherGuid": "49196045-fda4-48e1-8dcc-1236f0695081",
    "StartingInstancePort": 7800,
    "MaxNumberOfInstances": 10,
    "IsServerEditor": false,
    "PathToDedicatedServer": "C:\\Servers\\MyGame\\MyGameServer.exe",
    "PathToNiluxEdgeServer": "C:\\Servers\\Nilux\\NiluxEdge.exe",
    "NiluxTicketRedemptionUrl": "https://instance.example.com/api/Instance/RedeemExternalConnectionTicket",
    "Zones": {
      "StarterTown": { "ServerType": "UE5", "MinimumRunningInstances": 2 },
      "DungeonTest01": {
        "ServerType": "NiluxEdgeServer",
        "MinimumRunningInstances": 1,
        "EdgeMapConfig": "C:\\Servers\\Nilux\\Maps\\DungeonTest01.edge.json"
      }
    }
  }
}
```

On a second launcher, set a different `LauncherGuid`, a port range starting at `7900`, and counts of `1` for `StarterTown` and `2` for `DungeonTest01`. Both launchers start their configured instances before any player joins. A zero count makes a listed zone on demand on that launcher. A launcher using `Zones` serves the listed zones. An empty `Zones` object uses the original message queue workflow.

The minimum and overflow together count toward `MaxNumberOfInstances`. OWS prefers ready minimum instances with room under the zone's `SoftPlayerCap`, then ready overflow instances. It can reserve space on starting instances and launches more when incoming joins need it. The launcher replaces failed minimum instances. Empty overflow instances retire after the zone's `MinutesToShutdownAfterEmpty` when that setting is positive.

For existing databases, apply `20261212LauncherZoneCapacity.sql` for PostgreSQL or SQL Server after the Edge server migrations and before updating the OWS services. The Docker setup includes it for fresh databases. Set the same `OWS_INSTANCE_LAUNCHER_CREDENTIAL` on Instance Management and each managed launcher. The credential is an environment variable and requires 32–256 characters. Restart the launcher after changing zone settings.

For Nilux, use a `NiluxEdge.exe` build that supports the `--ows-port`, `--ows-edge-id`, and `--ows-redemption-url` arguments. The launcher assigns each Edge a UDP port and its own ticket redemption credential. `EdgeMapConfig` points to the running Nilux Regions for that zone. Provision Region capacity separately. A managed Edge starts accepting OWS assignments after connecting to its configured Regions. The client uses the `EdgeServerId` and `MapInstanceID` from the ready travel response, or the polled `EdgeServerId` with the original map instance ID, when requesting a ticket. It connects to the assigned server address and port. See [Nilux Edge connection tickets]({% link systems/nilux-edge-connection-tickets.md %}).

### Launcher API contract

Managed launchers call `POST /api/Instance/ReconcileLauncher` after registration and throughout operation. Send `X-CustomerGUID` and `X-OWS-Launcher-Credential` as headers. The body includes `launcherGuid`, a fresh `runId` for the process, `zones` with `zoneName`, `serverType` (`0` for UE5 or `1` for Nilux), and `minimumRunningInstances`, plus `processes` with `instanceId` and nullable `edgePlayers`. A null Edge player count means its readiness is pending. Send `stopping: true` after all child processes stop to release reservations and the launcher lease.

A successful response includes `worldServerId` and `instances`. Each command includes `instanceId` and `stop`. A start also includes `zoneName`, `mapName`, `port`, and a nullable `edgeServerId`. The launcher can repeat the same reconciliation after a transient failure. The service returns `400` for invalid inputs, `401` for an invalid launcher credential, and `409` for a registration, configuration, or lease conflict.
