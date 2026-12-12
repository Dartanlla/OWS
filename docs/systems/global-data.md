---
layout: default
title: Global Data
parent: Systems
nav_order: 10
permalink: /systems/global-data/
---

# Global Data

Global Data stores string key-value pairs shared across a game’s servers. Each key belongs to an OWS customer. Use it for values such as the active season, a server-wide event flag, or a game setting that several zones read.

## How it works

Send `X-CustomerGUID` with each request. `POST /api/GlobalData/AddOrUpdateGlobalDataItem` creates or replaces the value for `GlobalDataKey`. `GET /api/GlobalData/GetGlobalDataItem/{globalDataKey}` reads that key for the same customer. The service persists the pair through the configured global data repository.

The service stores strings. If your game stores JSON in a value, the caller owns its structure and validation. Data that belongs to one character can be stored through [Character Persistence]({% link systems/character-persistence.md %}). Zone JSON and versioned packages are handled by [Content and Zone Cache]({% link systems/content-and-zone-cache.md %}).
