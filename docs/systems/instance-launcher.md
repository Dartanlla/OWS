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
