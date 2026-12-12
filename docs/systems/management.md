---
layout: default
title: Management
parent: Systems
nav_order: 12
permalink: /systems/management/
---

# Management

`OWSManagement` is the administration application for OWS. It includes an ASP.NET user-management API and a Vue web application. The web application has views for users, characters, global data, world servers, zones, and zone instances. Available actions vary by view.

## How it works

The management API uses `X-CustomerGUID` to scope user operations. `GET /api/Users` lists accounts, `POST /api/Users` adds an account, and `PUT /api/Users` edits an account’s supported fields. Password changes are outside the edit operation.

The web application uses OWS APIs for its management views. The backend services continue to own their data and operations. For example, zone lifecycle operations belong to Instance Management, and values shared across zones belong to Global Data.

See [Instance Management]({% link systems/instance-management.md %}), [Global Data]({% link systems/global-data.md %}), and [Public API]({% link systems/public-api.md %}).
