---
layout: default
title: Public API
parent: Systems
nav_order: 4
permalink: /systems/public-api/
---

# Public API

The Public API is the player client’s entry point to OWS. It handles account registration, password login, session management, character creation and selection, and requests to join a zone. Requests use `X-CustomerGUID` to identify the OWS customer, also called a tenant. Player-specific operations also validate the player’s session and character access.

## From login to game entry

1. The client registers or signs in and receives a `UserSessionGUID` when authentication succeeds.
2. The client can list the account’s characters, create a character, and select an owned character for the session.
3. `GetServerToConnectTo` requests a zone for the selected character. For initial login, the client can use the character’s saved zone. If a server is still starting, the client polls `GetServerToConnectToStatus` using the returned map instance ID.
4. Once the instance is ready, OWS records the character’s assignment. The client uses the returned server address and port for direct Unreal travel. Deployments that use Nilux Edge can request a connection ticket after assignment.

The API also provides character lookups through a public field selector. Dedicated servers that need saved character state use [Character Persistence]({% link systems/character-persistence.md %}).

For the connection flow, see [Instance Management]({% link systems/instance-management.md %}) and [Nilux Edge Connection Tickets]({% link systems/nilux-edge-connection-tickets.md %}).
