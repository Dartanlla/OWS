---
layout: default
title: External Login
parent: Systems
nav_order: 5
permalink: /systems/external-login/
---

# External Login

The `OWSExternalLoginProviders` library defines an extension point for signing players in through an external identity provider. A provider adapter handles the provider-specific exchange and returns an authentication result for the OWS login flow.

## How it works

The provider factory maps names to adapters that implement `IExternalLoginProvider`. The Epic Online Services adapter includes authorization-code and exchange-code authentication methods. The Xsolla class is a placeholder. The available methods depend on the provider adapter.

The standard Public API starts with no external providers registered, and `ExternalLoginAndCreateSession` currently returns an unauthenticated result. A game enabling external sign-in needs to register and configure an adapter and connect its successful authentication result to OWS account and session creation.

For the built-in password flow, see [Public API]({% link systems/public-api.md %}).
