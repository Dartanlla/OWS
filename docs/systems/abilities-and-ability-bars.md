---
layout: default
title: Abilities and Ability Bars
parent: Systems
nav_order: 8
permalink: /systems/abilities-and-ability-bars/
---

# Abilities and Ability Bars

The abilities system stores ability definitions and the abilities assigned to each character. An ability bar describes a character’s saved loadout layout. The HTTP routes are part of Character Persistence under `/api/Abilities`.

## How it works

The game reads the ability catalog, then loads a character’s learned abilities and ability bars. The game can add, update, or remove a character’s ability assignment and reload that state when the player returns. Unreal gameplay code uses the saved loadout to build the player’s controls and execute the abilities in play.

The combined `GetAbilityBarsAndAbilities` route has different response shapes in the ASP.NET and Lambda hosts. ASP.NET returns a flat list of character abilities. Lambda returns bars with nested abilities. Game code consuming that route should match the host it calls.

See the [Character Persistence API reference]({% link api/owscharacterpersistence.md %}#abilities) and [Unreal Engine Integration]({% link systems/unreal-engine-integration.md %}).
