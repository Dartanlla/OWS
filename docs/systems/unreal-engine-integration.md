---
layout: default
title: Unreal Engine Integration
parent: Systems
nav_order: 3
permalink: /systems/unreal-engine-integration/
---

# Unreal Engine Integration

OWS includes Unreal plugins for UE4 and UE5. They provide C++ classes and Blueprint-facing integration for login, character selection, travel, and dedicated-server callbacks. The plugins also contain gameplay classes for abilities, inventory, chat, and other features. The downloadable starter projects demonstrate how to wire the plugin into an Unreal project.

## How it works

1. The login UI calls the Public API. After login, the client can list characters and select one for the current session.
2. The player controller component asks OWS for the destination server. If the zone instance is starting, the component can poll for readiness before traveling to the returned address and port.
3. On the dedicated server, the OWS game mode integrates with Instance Management to report instance readiness and player counts. It can send batches of player locations to Character Persistence.

The plugin source also contains calls to earlier OWS routes. When building on OWS 2, use the documented service endpoints as the reference for which backend operations are available.

See the [OWS Starter Project]({% link getting-started/starter-project/index.md %}) for engine-specific downloads and configuration.
