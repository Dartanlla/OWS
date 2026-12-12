---
layout: default
title: Systems
nav_order: 6
has_children: true
permalink: /systems/
---

# OWS 2 Systems

Open World Server 2 runs a multiplayer Unreal Engine world across dedicated server processes. A player signs in through the Public API, selects a character, and requests a destination. Instance Management works with an Instance Launcher to start a server when the zone needs one. The Unreal plugin handles travel and connects the game to the services that load and save player data.

## World and player connections

- [Instance Management]({% link systems/instance-management.md %}) covers zones, shards, readiness, and server assignment.
- [Instance Launcher]({% link systems/instance-launcher.md %}) explains how a host starts and stops its Unreal server processes.
- [Unreal Engine Integration]({% link systems/unreal-engine-integration.md %}) explains how the plugins connect clients and dedicated servers to OWS.
- [Public API]({% link systems/public-api.md %}) covers accounts, sessions, character selection, and game entry.
- [External Login]({% link systems/external-login.md %}) explains the provider extension points and the status of the built-in adapters.
- [Nilux Edge Connection Tickets]({% link systems/nilux-edge-connection-tickets.md %}) covers the optional handoff through an Edge server.

## Game data

- [Character Persistence]({% link systems/character-persistence.md %}) covers saved character state, positions, and custom fields.
- [Abilities and Ability Bars]({% link systems/abilities-and-ability-bars.md %}) covers the ability catalog and character loadouts.
- [Inventory and Loot]({% link systems/inventory-and-loot.md %}) covers item transactions, containers, and personal rewards.
- [Global Data]({% link systems/global-data.md %}) covers shared game values scoped to a customer.
- [Content and Zone Cache]({% link systems/content-and-zone-cache.md %}) covers versioned content packages and zone JSON.

## Administration and operations

- [Management]({% link systems/management.md %}) covers the administration API and web application.
- [Data Storage]({% link systems/data-storage.md %}) explains repository interfaces and where each kind of data lives.
- [Deployment and Monitoring]({% link systems/deployment-and-monitoring.md %}) covers service hosting, messaging, and health signals.
- [Tests and Benchmarks]({% link systems/tests-and-benchmarks.md %}) explains how to check API behavior and measure performance.
