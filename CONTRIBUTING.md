# Contributing

Light PTP is an experimental library. Issues and focused pull requests are welcome.

## Local checks

Use the .NET SDK selected by `global.json`:

```sh
dotnet build LightPtp.sln -c Release
dotnet run --project tests/LightPtp.Tests -c Release --no-build
dotnet pack src/LightPtp -c Release -o artifacts/packages
```

The tests are a console program; `dotnet test` does not execute them. For networking changes, also run a host and probe on separate machines if available. Keep physical-network results separate from simulations and loopback checks.

## Changes

- Keep the shared core compatible with .NET Standard 2.1 and C# 8. Unity-specific code belongs in the sample or a separate adapter.
- Update the protocol document and version when making incompatible packet-format changes.
- Preserve monotonic readings within a host session, explicitly handle new sessions, and distinguish clock quality from connection state.
- Add tests for changed behavior, especially timestamp math, invalid traffic, lifecycle, and recovery.
- Describe what changed, why, the checks run, and remaining limitations in the pull request.

## Reporting measurements

Include the OS/runtime, topology, wired/Wi-Fi connections, duration, workload, and exact commit. Report whether the measurement has an independent time reference. A low RTT or small model correction is not evidence of an equivalent synchronization error bound.

Raw probe logs include machine names and wall-clock timestamps. Remove identifying details before sharing. Keep credentials, private network configuration, generated executables, and raw field logs out of commits.

Contributions are provided under this repository's MIT license. If adding a dependency, document its license and redistribution requirements.
