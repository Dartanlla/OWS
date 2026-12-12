---
layout: default
title: Deployment and Monitoring
parent: Systems
nav_order: 14
permalink: /systems/deployment-and-monitoring/
---

# Deployment and Monitoring

OWS 2’s HTTP services target .NET 10. Docker Compose defines a local service stack with a selectable database, infrastructure containers, and the OWS APIs. Standalone ASP.NET hosting is also available. The Unreal dedicated servers and their launcher run on the machines that host gameplay.

## Hosting and messaging

The repository includes AWS Lambda hosts for the Public API, Character Persistence, and Instance Management. API Gateway forwards HTTP requests to the deployed functions. The Instance Launcher remains a host process that starts and stops Unreal servers.

Launch and shutdown requests pass through a messaging adapter. The current ASP.NET Instance Management and Launcher startup code selects Amazon SQS. A RabbitMQ adapter is also included, and the Compose file defines a RabbitMQ service. Set up the same active messaging backend for Instance Management and each launcher.

Inventory and Nilux tickets have their own opt-in infrastructure. The Inventory API depends on Redis, PostgreSQL, and a running sync worker. The ticket integration uses its own Valkey store.

## Health signals

Several OWS APIs expose `/api/System/Status` for an HTTP availability check. Inventory exposes `/health/ready` to check connectivity to its PostgreSQL and Redis dependencies. Instance Management receives separate readiness and player-count updates from Unreal dedicated servers. The repository also includes Elasticsearch, Logstash, Kibana, and Heartbeat configuration for log collection and endpoint monitoring.

See [Getting Started]({% link getting-started/index.md %}), [Inventory and Loot]({% link systems/inventory-and-loot.md %}), and [Nilux Edge Connection Tickets]({% link systems/nilux-edge-connection-tickets.md %}).
