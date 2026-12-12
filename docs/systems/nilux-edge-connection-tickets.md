---
layout: default
title: Nilux Edge Connection Tickets
parent: Systems
nav_order: 6
permalink: /systems/nilux-edge-connection-tickets/
---

# Nilux Edge Connection Tickets

Nilux Edge tickets are an opt-in way to hand an authenticated OWS character off to an external Edge server. The Edge has its own registered identity and can serve connections for multiple map instances. The ticket binds the handoff to one character, one Edge, and one destination map instance.

## How it works

1. The player signs in, selects a character, and waits for OWS to assign that character to a ready map instance.
2. The client requests a ticket from the Public API for that destination and Edge. OWS checks the assignment and the Edge registration for the same customer, then returns an opaque ticket and a session secret. The ticket expires after 45 seconds.
3. The Edge uses its credential to resolve the ticket through Instance Management. After it verifies the client handshake, it claims the ticket. The claim is atomic. An authenticated retry by the same handshake can succeed until the original ticket expires.

Ticket records live in a dedicated Valkey store. The default Compose setup leaves ticketing disabled. See the [OWS repository’s ticket setup and deployment notes](https://github.com/Dartanlla/OWS#nilux-external-connection-tickets).
