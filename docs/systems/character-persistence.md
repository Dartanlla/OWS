---
layout: default
title: Character Persistence
parent: Systems
nav_order: 7
permalink: /systems/character-persistence/
---

# Character Persistence

Character Persistence stores the character state that needs to survive server travel, logout, or a dedicated-server restart. It provides character lookups by name or numeric ID, game-defined custom data, position and stat updates, and character status lookups.

## How it works

The game server loads the character for the OWS customer identified by `X-CustomerGUID`. It can read custom fields to restore game-specific state and write fields as that state changes. The server can save the positions of multiple players in one request and submit stat or logout updates for an individual character.

For example, a game can store a character’s tutorial progress in custom data and save the character’s zone and position with the position update. A later server can load the saved state when the player returns. Account roster and character selection remain part of the Public API. Ability definitions and loadouts are exposed by Character Persistence through its abilities routes.

See the [Character Persistence API reference]({% link api/owscharacterpersistence.md %}), [Abilities and Ability Bars]({% link systems/abilities-and-ability-bars.md %}), and [Public API]({% link systems/public-api.md %}).
