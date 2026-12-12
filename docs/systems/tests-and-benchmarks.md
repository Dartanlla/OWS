---
layout: default
title: Tests and Benchmarks
parent: Systems
nav_order: 15
permalink: /systems/tests-and-benchmarks/
---

# Tests and Benchmarks

`OWSTests` contains the API regression suite. It covers service routes, request handling, the player travel flow, and selected Lambda handlers. GitHub Actions restores, builds, and tests the solution with the .NET 10 SDK.

## How verification works

The regression suite runs HTTP hosts and test doubles in process. It can exercise API behavior without starting Unreal, Docker, a live database, or cloud services. Run it from the repository root after installing the .NET 10 SDK.

```sh
dotnet test src/OWSTests/OWSTests.csproj
```

The inventory integration script exercises the separate Inventory API with its storage dependencies. `OWSBenchmarks` uses BenchmarkDotNet to collect timing and allocation measurements. Its included example measures a Public API session lookup. Performance measurements depend on the deployment and workload you choose to measure.

The repository’s `src/OWSTests/README.md` lists the regression suite’s coverage and prerequisites. For the Inventory API’s storage dependencies, see the [Inventory API setup guide]({% link api/owsinventoryservice.md %}).
