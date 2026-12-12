---
layout: default
title: Instance Management
parent: Systems
nav_order: 1
permalink: /systems/instance-management/
---

# Instance Management

Instance Management coordinates the Unreal dedicated servers that make up an OWS world. A **zone** describes a playable destination. A **zone instance**, also called a map instance or shard, is one running copy of that destination. A **world server** is the registered host that can run one or more instances. Players in separate instances have separate Unreal gameplay sessions, even when the instances use the same map.

## How a zone comes online

1. An operator defines a zone, including the Unreal map it should load and its player-cap settings. An Instance Launcher registers its host and available port range with OWS.
2. When a player requests a destination, OWS looks for an eligible instance. If the zone needs another copy, OWS reserves an instance on a registered host and sends a launch request with the map and port.
3. The launcher starts the Unreal dedicated server. The server reports readiness to Instance Management when it can accept players. The connection flow treats status `1` as starting and status `2` as ready.
4. Once the instance is ready, the Public API assigns the selected character to it. The server reports player counts during play, and Instance Management can send a shutdown request to the launcher when an instance is being retired.

OWS uses the soft player cap and reported player count when looking for an available shard. Zone layout and available launcher capacity determine how instances can be distributed across hosts.

Related systems are [Instance Launcher]({% link systems/instance-launcher.md %}), [Public API]({% link systems/public-api.md %}), and [Unreal Engine Integration]({% link systems/unreal-engine-integration.md %}).
