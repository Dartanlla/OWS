---
layout: default
title: Inventory and Loot
parent: Systems
nav_order: 9
permalink: /systems/inventory-and-loot/
---

# Inventory and Loot

`OWSInventoryService` is an opt-in private API for inventories keyed by OWS customer and character IDs. It supports numbered slots and slotless containers, item stacks, and personal loot. It requires PostgreSQL and Redis and is called by trusted services using credentials scoped to an OWS customer.

## How it works

1. An operator defines item types and container templates. A trusted service assigns inventory authority to the game server or region that currently owns the character’s inventory operations.
2. The authoritative server submits commands such as grant, move, split, merge, swap, and remove. Each command has a unique ID. A retry uses the same ID and original payload so it resolves the same operation.
3. Redis validates and queues the command. The inventory sync worker writes the changes and their receipt to PostgreSQL. The API confirms success after the PostgreSQL commit. If the command is still pending, the caller can check its status.
4. The game reads committed containers and items, then uses revision-based changes to keep its view current.

Personal loot uses three commands. Staging creates a durable reward in the character’s hidden loot container. Claiming moves the item to the requested inventory container and marks the reward claimed in the same transaction. If only part of a stack fits, the rest stays in the hidden container. A third command returns unclaimed rewards, so a game can put them back into the chest they came from.

`OWSLootService` decides what is in such a chest. It rolls contents from published probability tables, keeps what players leave behind, applies a party's rules about who gets what, and gives back items a crash interrupted. See the [Loot API and setup guide]({% link api/owslootservice.md %}).

See the [Inventory API and setup guide]({% link api/owsinventoryservice.md %}) for request fields, authority handoff, and the worker configuration.
