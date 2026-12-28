---
layout: default
title: OWSLootService
---

# OWSLootService

OWSLootService is an opt-in private API that rolls loot from probability tables, keeps what is in each container, and decides who may take what. It works together with [OWSInventoryService](owsinventoryservice.md) and uses the same PostgreSQL database. It needs no Redis and no worker.

The two services divide the work:

- OWSLootService knows what is in a container, who has it open, and whom each item is reserved for.
- OWSInventoryService knows what a character holds, in a bag or in the hidden loot container.

The game server moves items between them. OWSLootService never takes the game server's word for where an item is. It reads ows_inventory.loot, so an item can't be copied or lost by a request that is repeated, late or missing.

## Start the service

Apply [z-inventory.sql](../../src/.docker/postgres/z-inventory.sql) and then [z-loot.sql](../../src/.docker/postgres/z-loot.sql) with psql. Both are safe to repeat. Then deploy the service in one of these ways:

- **AWS Lambda:** package and deploy src/OWSLootServiceLambda as described in the [inventory Lambda guide](../../src/OWSInventoryServiceLambda/Readme.md), with OWSLootServiceLambda as the function name and handler, and the settings below. It needs to reach PostgreSQL only.
- **Compose:** put the settings below in src/.env.loot, and from src run

      docker compose -f docker-compose.yml -f docker-compose.inventory.yml -f docker-compose.loot.yml --profile inventory up -d --build owslootservice

  The API listens on the loopback interface on port 44442 by default.

| Setting | Value |
| --- | --- |
| ConnectionStrings__LootPostgres | Npgsql connection string for the OWS PostgreSQL database |
| Loot__Credentials__0__Name | A name for the caller |
| Loot__Credentials__0__CustomerGuid | The caller's OWS customer UUID |
| Loot__Credentials__0__Sha256 | The hex SHA-256 digest of the caller's bearer token, which must have at least 32 characters |
| Loot__Credentials__0__Manage | true only for the account that publishes tables |
| Loot__PartyWaitSeconds | How long a reservation keeps the rest of the party out. 300 by default |
| Loot__KeepRunsDays | How long a run that ended is kept, so that a missing item can be traced. 30 by default |

GET /health/ready answers 200 when both schemas are installed.

## Tables

A table has pools. Each pool rolls between its two numbers of times, and each roll picks one entry by weight. An entry is an item, another table, or nothing.

```json
{
  "tables": [
    { "tableId": "cave-chest", "pools": [
      { "name": "coin", "rolls": [1, 1], "entries": [
        { "item": "copper-bit", "quantity": [5, 25], "weight": 1 } ] },
      { "name": "gear", "rolls": [1, 1], "entries": [
        { "nothing": true, "weight": 90 },
        { "item": "sword", "condition": [40, 80], "minDepth": 1, "weight": 9 },
        { "table": "jewellery", "weight": 1 } ] } ] }
  ],
  "categories": { "copper-bit": "coin", "sword": "weapons" }
}
```

- minDepth and maxDepth leave an entry out unless the opening's depth is within them.
- A quantity above the item's maxStack becomes several items.
- Publishing checks the whole set: every item has a definition, nested tables exist and don't loop, and no container can hold more than 32 items. An unknown field is refused, because a misspelled one would silently change the chances.
- A published table that changed becomes a new version. Containers record the versions they were rolled with.
- categories, when present, replaces the whole list of item categories that contract rules use.

| Method and path | Purpose |
| --- | --- |
| PUT /v1/catalog | Publish any number of tables, and the categories, all or none. Management only |
| GET /v1/tables/{tableId} | The current version of a table. Management only |
| POST /v1/tables/{tableId}/simulate | Roll a table up to 100000 times without saving anything. Body: rolls, optional context.depth, and optional table to try a draft. Management only |

## Sessions

A session is one character looking into one container. The database allows one open session per container and one per character.

| Method and path | Purpose |
| --- | --- |
| POST /v1/sessions | Open a container |
| POST /v1/sessions/{id}/pass | itemId: end this character's reservation, so that anyone may take the item |
| POST /v1/sessions/{id}/give | itemId, characterId: a leader reserves an item for a member |
| POST /v1/sessions/{id}/close | Put what was returned back into the container and end the session |
| POST /v1/sessions/{id}/hold | Keep what the character could take for them, and free the container |
| POST /v1/characters/{id}/held | Settle the character's held sessions and list what still waits. giveUp names reward IDs the player gave up |
| POST /v1/containers/expire | sourceKey: the container is gone, and what is left in it with it |
| PUT /v1/runs/{runId} | server, inside: report a run |

### Opening

```json
{
  "openId": "0c9d0a43-…", "sourceKey": "6f0c51e2-…/-2_1_0_8", "tableId": "cave-chest", "characterId": 1042,
  "party": { "id": "…", "present": [1042, 1077],
    "rules": { "default": "lots", "leader": 1042, "categories": { "weapons": 1077 } } },
  "context": { "depth": -1 }
}
```

- **sourceKey** is the run ID and a name for the container within the run. The first opening rolls the contents. Later ones get what is left.
- **openId** makes a retry safe: the same ID returns the same session.
- **party** applies its rules once per container, to everything not yet reserved. An item goes to the member named for its category, otherwise to the leader if default is leader, otherwise to a random member. Only members listed in present count.

The answer lists every item with its own rewardId and a mark: free, yours or claimed. The game server then:

1. Stages all items with one stageLoot, using these reward IDs, and shows them after the commit.
2. Sends claimLoot for an item the character takes. It must refuse a claimed item.
3. Sends returnLoot for every reward ID, and waits for the commit.
4. Closes the session.

Closing is refused with 409 while an item is still in the hidden container, or has no inventory record.

### Holding

When a player disconnects, return the claimed items and then hold the session. Taken items are settled, returned ones go back, and the rest waits for the character with no time limit. Until those items are taken or given up, the character can't open another container.

At the next login, POST /v1/characters/{id}/held lists what waits. staged false means that the item still has to be staged. containerExists false means that an item given up now is gone for good. To give an item up, send returnLoot for it, and then its reward ID in giveUp.

### Runs

A run is one playthrough of the containers behind one server. Report it when the server starts and about every 30 seconds, with the characters inside. A container can be opened only in a run that was reported and hasn't ended.

The first report of a new run ends the server's previous one. The answer lists the sessions that run left open. For each, return the claimed items and hold the session. Then report again. If no session is open any more, every item that is left in the ended run's containers and was shown to a player or reserved for one becomes held loot. It goes to the first of these who was inside at the last report: the member it is reserved for, another member of that party, the last player it was shown to.

Reports also do the housekeeping:

- A session that has been open for more than 10 minutes is logged once as a warning, with its container and character. It keeps its container shut. Look for a game server that can't reach the services, or a sync worker that isn't running.
- A run that ended more than Loot__KeepRunsDays ago is deleted with its containers and sessions, one per report. It stays while loot from it still waits for someone. The inventory keeps its own record of every reward.

## Errors

Errors have a code, and sometimes a detail for people. 409 codes: run_not_reported, run_ended, container_in_use, character_has_session, held_items_waiting, session_closed, session_held, items_in_hidden_inventory, items_without_record, claimed_items_in_hidden_inventory, item_taken. An expired container answers 410 container_expired. 503 loot_unavailable can be retried with the same body.

## Test

The [integration test](../../src/OWSLootService/tests/Loot.Integration.ps1) runs both services against disposable PostgreSQL and Redis containers. It needs PowerShell 7.4 or later, Docker, and the .NET 10 SDK. Besides the rules, it plays at random with restarts at any point and then counts every item. Its two parts can run at the same time with -Part Rules and -Part Random.
