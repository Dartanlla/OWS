---
layout: default
title: Data Storage
parent: Systems
nav_order: 13
permalink: /systems/data-storage/
---

# Data Storage

`OWSData` contains the models, repository interfaces, and database implementations used by the OWS services. Services call repositories for operations such as authenticating a user, loading a character, selecting a map instance, and saving shared game data. The service’s startup configuration determines which implementation handles the call.

## Where data lives

| Data | Storage |
| --- | --- |
| Accounts, characters, abilities, zones, instances, and global data | The core services use relational repositories. PostgreSQL is the Compose default, and the core APIs also have SQL Server implementations. |
| Content features and packages | The Content service uses a PostgreSQL repository. |
| Zone content cache | S3-compatible object storage. The Compose setup provides MinIO. |
| Nilux Edge connection tickets | A dedicated Valkey store holds short-lived ticket records. |
| Inventory | Redis queues inventory commands and maintains working state. PostgreSQL holds committed item changes and receipts. |

Database coverage varies by service. The repository includes MySQL setup and upgrade scripts. Check the service’s supported repository implementations before choosing a database.

Use the [Database Setup guide]({% link getting-started/database-setup/index.md %}) for installation and upgrade instructions.
