# Lite Clock Sync

[![Build and test](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**A lightweight, pure C# clock synchronization library for applications on a LAN.**

[日本語 README](README.md)

Lite Clock Sync gives applications a shared timeline measured in seconds since a designated host started. It uses a small UDP exchange, estimates clock offset and frequency differences, and exposes a clock without changing the operating system clock.

The name is provisional. This is an **experimental 0.1.0 implementation**, inspired by PTP and NTP timestamp exchange. It is **not wire-compatible with IEEE 1588, Meta SPTP, or NTP**, and is not a wrapper around Meta's Go implementation. No GPS, internet connection, or dedicated timing hardware is required.

## Features and scope

- Pure C# core targeting **.NET Standard 2.1**, with no third-party runtime dependencies.
- One explicitly configured host and multiple independent clients.
- Two 48-byte UDP packets per exchange: one request and one response.
- Offset estimation, high-delay sample rejection, frequency estimation, and gradual phase correction.
- Acquisition, synchronized, holdover, and stopped states.
- Host session IDs to detect restarts and timeline resets.
- Console examples, a JSONL measurement tool, and a Unity UPM package.

**Not implemented:** LTC/MTC decoding or output, media-timeline distribution, authentication, encryption, discovery, host failover, hardware timestamping, genlock, or audio sample-clock synchronization. LTC/MTC integration is a future direction.

This prototype is for trusted, small LANs. It has no internet-facing deployment model. UDP was chosen for a compact implementation; no performance superiority over QUIC is claimed.

## Quick start

Install a .NET 8 SDK compatible with `global.json` (8.0.415 or a later 8.0 feature band):

```sh
git clone https://github.com/faio1230/LiteClockSync.git
cd LiteClockSync
dotnet build LiteClockSync.sln -c Release
dotnet run --project tests/LiteClockSync.Tests -c Release --no-build
```

Start a host:

```sh
dotnet run --project samples/LiteClockSync.Console -c Release --no-build -- host 0.0.0.0
```

In another terminal or on another computer, replace the example address with the host's LAN IP:

```sh
dotnet run --project samples/LiteClockSync.Console -c Release --no-build -- client 192.168.1.10
```

Use `127.0.0.1` for a same-machine check. The default port is UDP **45880**, a configurable project default, not an assigned standard port. Allow inbound traffic to the host from the intended clients in its firewall. Running the console example without arguments starts an IPv4 host on all interfaces.

## Use from C#

Reference `src/LiteClockSync/LiteClockSync.csproj`, or build a local package with `dotnet pack src/LiteClockSync -c Release -o artifacts/packages`. No NuGet.org release is assumed by these instructions.

Host:

```csharp
using System.Net;
using LiteClockSync;

using var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Any, 45880));
double seconds = host.Now;

// Keep the host alive while your application runs.
// When stopping: host.Dispose(); await host.Completion;
```

Client:

```csharp
using System;
using System.Net;
using System.Threading;
using LiteClockSync;

using var client = LiteClockSyncClient.Connect(
    new IPEndPoint(IPAddress.Parse("192.168.1.10"), 45880));

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await client.WaitForSyncAsync(timeout.Token);

// Read the clock and its session/state together.
if (client.Clock.TryRead(out double seconds, out ClockStatus status)
    && status.State == SyncState.Synchronized)
{
    Console.WriteLine($"Session {status.SessionId:x16}: {seconds:F6}s");
}

client.Dispose();
await client.Completion;
```

`Clock.Now` is also available. It throws before acquisition, during acquisition of a new host session, and after disposal. `TryRead` returns `false` in those cases; it can return a time during holdover, so check the state if freshness matters. Observe `Completion` for unexpected background-worker failures. Cancelling `WaitForSyncAsync` cancels the wait, not the client; use `Dispose` to stop it.

## Clock semantics

| State | Meaning |
|---|---|
| `Acquiring` | Collecting initial measurements; four accepted samples by default. |
| `Synchronized` | Recent measurements have been accepted. Not an accuracy bound or a guarantee that correction has fully converged. |
| `Holdover` | No accepted measurement for three seconds by default. The clock continues from its last model. |
| `Stopped` | The client has stopped. |

Time is **host-relative elapsed seconds**, not UTC. Neither `DateTime.Now` nor Unity's `Time.time` changes. Readings do not move backward within a host session. A new host instance has a new `SessionId` and a new time origin; applications must handle scheduled work from the previous session accordingly. Sleep/resume requires application-level recovery and testing.

## Unity

Target Unity 2022.3+ with the .NET Standard 2.1 API compatibility level. In Package Manager, choose **Add package from git URL**:

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

Alternatively, choose **Add package from disk** and select `packages/com.liteclocksync.core/package.json` in a local checkout. Import the **共通時計** (Shared Clock) sample and attach `SharedClockExample` to a GameObject. Enable `Run As Host` on one instance and configure its IP on the others.

The core does not reference Unity APIs. Unity Editor/Mono/IL2CPP deployments have not yet been validated; WebGL is not supported. A shared application clock does not synchronize display refresh or audio hardware.

## Measure your setup

Run a 30-minute client measurement, saving a new JSONL file and showing console progress:

```sh
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 1800 45880 run-30min.jsonl
```

Omit the log-file argument to write JSONL to stdout. Existing files are not overwritten. Exit codes are `0` if the probe synchronized at least once, `2` if it never synchronized, and `1` for an execution error. Exit code `0` does not imply uninterrupted synchronization.

The probe reports accepted RTT percentiles, acquisition time, holdover time, sample counts, and model corrections. Acquisition time is part of the requested run duration. Rejected-sample counts do not include timeouts or unmatched/malformed replies.

**RTT and model corrections are not independently measured clock error.** Asymmetric paths can bias the estimate even when RTT is low. Nanosecond packet fields describe representation, not accuracy. Timestamps are taken in application code, so OS scheduling, network queues, and input/output pipelines affect results.

Two Wi-Fi clients maintained a synchronized state for approximately 27 minutes after an initial firewall-setup delay in a 30-minute trial. This demonstrates behavior in that setup, not a precision guarantee. See the [anonymized results](docs/wifi-30min-results.md) and [validation scope](docs/validation.md).

## Development

| Path | Purpose |
|---|---|
| `packages/com.liteclocksync.core/Runtime` | Shared C# implementation and Unity assembly definition |
| `src/LiteClockSync` | .NET Standard library project using the same sources |
| `samples/LiteClockSync.Console` | Host/client command-line examples |
| `samples/LiteClockSync.Probe` | Measurement utility |
| `tests/LiteClockSync.Tests` | Executable test suite without an external test framework |

Run tests with **`dotnet run --project tests/LiteClockSync.Tests`**, not `dotnet test`. CI builds, tests, and packs on Windows, macOS, and Linux. Loopback CI does not substitute for physical-network or Unity testing.

- [Wire protocol v1 — 日本語](docs/protocol.md)
- [Contributing](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [MIT license](LICENSE)

## References

- [Meta SPTP design](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [PTP/NTP timestamp exchange](https://www.ntp.org/reflib/ptp/)
- [Unity .NET compatibility](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
- [QUIC DATAGRAM, RFC 9221](https://www.rfc-editor.org/rfc/rfc9221.html)
