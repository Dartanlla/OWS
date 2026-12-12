---
layout: default
title: Content and Zone Cache
parent: Systems
nav_order: 11
permalink: /systems/content-and-zone-cache/
---

# Content and Zone Cache

`OWSContent` stores game content as JSON. It provides one set of routes for customer-scoped content features and packages, and another for reading and writing a JSON document for a named zone.

## How it works

**Content features and packages.** A feature is an individual JSON record that can reference a package. A package holds aggregated content JSON, a version number, and an optional deployment timestamp. The `/api/Content` routes create, update, and fetch these records by customer and ID. A content pipeline can use the stored packages to manage revisions of game data.

**Zone cache.** The `/api/ContentCache` routes write and read an entire JSON document by zone name. The cache stores the document in S3-compatible object storage. The local Compose setup supplies MinIO. When a zone has no cached document, the read returns HTTP 404.

For hosting and local services, see [Deployment and Monitoring]({% link systems/deployment-and-monitoring.md %}).
