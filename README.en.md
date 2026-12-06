# Lite Clock Sync

[![Build and test](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**A lightweight, pure C# clock synchronization library for applications on a LAN.**

[日本語 README](README.md)

Lite Clock Sync gives applications a shared timeline measured in seconds since a designated host started. It uses a small UDP exchange, estimates clock offset and frequency differences, and exposes a clock without changing the operating system clock.

This is an **experimental 0.2.0 implementation**. It measures round trips with the four-timestamp exchange also used by NTP and PTP. No GPS, internet connection, or dedicated timing hardware is required.

## Features and scope

- Pure C# core targeting **.NET Standard 2.1**, with no third-party runtime dependencies.
- One explicitly configured host and multiple independent clients.
- Two 48-byte UDP packets per exchange: one request and one response.
- Offset estimation, high-delay sample rejection, frequency estimation, and gradual phase correction.
- Acquisition, synchronized, holdover, and stopped states.
- Host session IDs to detect restarts and timeline resets.
- A timeline layer (`LiteClockSync.Timeline`) that distributes play/stop state, position, and frame rate on top of the shared clock so each client can compute the same timecode. The host notifies clients as soon as the state changes.
- Console examples, a timecode demo, a JSONL measurement tool, and Unity UPM packages.

Playback timeline distribution is provided by `LiteClockSync.Timeline`. Combined with an application that reads LTC/MTC and converts it, it can also be used to distribute an LTC/MTC playback position to devices on the LAN for synchronized playback.

**Not implemented:** authentication, encryption, discovery, host failover, hardware timestamping, genlock, or audio sample-clock synchronization.

This prototype is for trusted, small LANs. It has no internet-facing deployment model.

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

On Windows, the host may not work until its firewall allows inbound traffic. If another computer can ping the host but stays in `Acquiring`, check this first. With `dotnet run`, the process is the sample's own executable (for example `LiteClockSync.Console.exe`), not `dotnet.exe`, and Windows asks on first start whether to allow it; if nobody answers, inbound traffic is blocked. On a computer where `dotnet.exe` is already allowed, starting the built DLL as below makes the process `dotnet.exe`, and it receives traffic as is.

```powershell
dotnet samples/LiteClockSync.Console/bin/Release/net8.0/LiteClockSync.Console.dll
```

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

## Distribute a timeline

`LiteClockSync.Timeline` distributes "which timecode is playing now" over the LAN on top of the shared clock. It is meant as the base for synchronized playback on a LAN where LTC/MTC would otherwise be used. The host distributes the mapping "this frame starts at this shared-clock time", together with the play/stop state and the frame rate. Each client computes the current frame from its own shared-clock reading.

The timeline uses its own UDP port (default `45881`), separate from the clock. Clients query every 250 ms by default, and when the state changes the host notifies the clients that queried within the last three seconds right away. See the [timeline wire protocol](docs/timeline-protocol.md) (Japanese).

### Demo

Host (start timecode and frame rate are optional):

```sh
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30
```

The arguments are positional (bind IP, start timecode, frame rate). To give a frame rate, give the start timecode as well.

Client (replace the example address with the host's LAN IP):

```sh
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- client 192.168.1.10
```

The host starts both the clock (UDP `45880`) and the timeline (UDP `45881`) and shows the timecode, initially stopped, followed by the number of clients that queried within the last three seconds (for example `clients 2`). `Space` toggles play/stop, `R` returns to the start position, and `Q` or `Ctrl+C` quits. The client shows the timecode and its state; `Ctrl+C` quits. If the client has not synchronized 5 seconds after starting, it prints a one-time hint to stderr to check the host IP and firewall. Allow inbound traffic on both ports in the host's firewall.

- Frame rates: `24`, `25`, `30`, `60`, `29.97df` (29.97 fps drop frame). The default is `30`, and the default start is `01:00:00:00`. At `29.97df`, the start timecode accepts either `:` or `;` before the frames.
- Keys need a native console. With redirected input, the host starts playing at once and keys are not read.
- With redirected output, one line is written per second.
- The demo shows the shared timecode; it does not measure synchronization accuracy.

### Use from C#

Reference `src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj`, or build a local package as described under Development. The timeline layer works together with the core `LiteClockSyncHost` and `LiteClockSyncClient`.

```csharp
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// Host: start the clock host and the timeline host, stopped at 01:00:00:00.
using var clock = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Any, 45880));
using var timeline = TimelineHost.Start(
    clock, new IPEndPoint(IPAddress.Any, 45881), FrameRate.Fps30, startFrame: 108000);

timeline.Play();   // Stop(), Locate(frame) and SetFrameRate(rate) are also available
string timecode = Timecode.Format(timeline.CurrentFrame, timeline.FrameRate);
```

```csharp
using System;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

var hostIp = IPAddress.Parse("192.168.1.10");
using var clock = LiteClockSyncClient.Connect(new IPEndPoint(hostIp, 45880));
using var timeline = TimelineClient.Connect(clock, new IPEndPoint(hostIp, 45881));

// Events are raised on the network thread.
timeline.StateChanged += (_, state) => Console.WriteLine($"state: {state}");
timeline.TimelineChanged += (_, e) => Console.WriteLine($"playing: {e.Playing}, jump: {e.FrameDelta} frames");

// Read the position and status together. Returns false when no position is available; never throws.
if (timeline.TryRead(out TimelinePosition position, out TimelineStatus status))
{
    Console.WriteLine($"{position} {(position.Playing ? "PLAY" : "STOP")} {status.State}");
}
```

`TimelinePosition.ExactFrame` is the position including the fraction inside the current frame (rounding it down gives `Frame`), and the host gives the same kind of position through `TimelineHost.Position`.

When stopping, dispose the timeline first and then the clock, and await `Completion` if needed. Timeline hosts and clients do not dispose the clock host or client.

`Report(playing, frame, hostSecondsAtFrameStart)` is the entry point for converter applications that take the position from an external playback system such as LTC/MTC. It means "`frame` started at shared-clock time `hostSecondsAtFrameStart`" and may be called every frame. If the play/stop state is unchanged and the difference is within the tolerance (`ReportToleranceFrames`, 0.5 frames by default), nothing happens and clients are not notified. A change of play/stop state or a larger difference becomes a new state. A negative, NaN or infinite `hostSecondsAtFrameStart` throws `ArgumentOutOfRangeException`. Converter applications themselves are not part of this repository.

`TimelineChanged` is raised when a new state is adopted, and `StateChanged` when the state below changes. Both are raised on the network thread; in Unity or other UI code, hand the work over to the main thread. Exceptions from handlers are ignored and communication continues. `TimelineChanged.FrameDelta` is the difference between the new and old positions at the same time, in frames. Whether it is a small correction or a large jump is for the application to decide.

### Timeline states

| State | Meaning |
|---|---|
| `Acquiring` | No position yet: the shared clock is not synchronized, it is reacquiring after a host restart, or no timeline state for the current clock session has been received. |
| `Locked` | A state has been received, most recently within three seconds by default. A position is available. |
| `Freewheel` | No state from the host for more than three seconds by default. The position keeps being computed from the last state and is available. |
| `NoSignal` | `FreewheelLimit` is set and no state has arrived within it. No position. |
| `Closed` | Disposed, or the network processing has ended (with the exception in `Completion`). No position. |

`Freewheel` and `NoSignal` return to `Locked` when the client receives a state it adopts under the acceptance rules, or a state with the same instance and the same revision (see the [timeline wire protocol](docs/timeline-protocol.md)). `TryRead` returns `true` only in `Locked` and `Freewheel`. When the host sends a stopped state, the client's position stops too. Whether to keep running or to stop when the signal is lost is up to the application; by default there is no limit and the position keeps running. To stop, set a limit as below. `TimelineStatus.SecondsSinceHost` gives the seconds since the last state was received.

```csharp
var options = new TimelineClientOptions { FreewheelLimit = TimeSpan.FromSeconds(5) };
using var timeline = TimelineClient.Connect(clock, new IPEndPoint(hostIp, 45881), options);
```

When the host restarts, the clock session changes; the client returns to `Acquiring` and gives no position until a new state arrives.

The timeline layer distributes positions; the accuracy with which separate computers show the same frame has not been measured. The loopback tests run on a single computer.

## Unity

Target Unity 2022.3+ with the .NET Standard 2.1 API compatibility level. In Package Manager, choose **Add package from git URL**:

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

Alternatively, choose **Add package from disk** and select `packages/com.liteclocksync.core/package.json` in a local checkout. Import the **共通時計** (Shared Clock) sample and attach `SharedClockExample` to a GameObject. Enable `Run As Host` on one instance and configure its IP on the others.

To use the timeline layer, install the core package first and then add the timeline package, either from disk (`packages/com.liteclocksync.timeline/package.json`) or with this git URL. There is no Unity sample for the timeline layer yet.

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.timeline
```

The core does not reference Unity APIs. Unity Editor/Mono/IL2CPP deployments have not yet been validated; WebGL is not supported. A shared application clock does not synchronize display refresh or audio hardware.

## Measure your setup

Run a 30-minute client measurement, saving a new JSONL file and showing console progress:

```sh
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 1800 45880 run-30min.jsonl
```

Omit the log-file argument to write JSONL to stdout. Existing files are not overwritten. Exit codes are `0` if the probe synchronized at least once, `2` if it never synchronized, and `1` for an execution error. Exit code `0` does not imply uninterrupted synchronization.

The probe reports accepted RTT percentiles, acquisition time, holdover time, sample counts, and model corrections. Acquisition time is part of the requested run duration. Rejected-sample counts do not include timeouts or unmatched/malformed replies.

In the log, `elapsedSeconds` is the time since each client started and `hostSeconds` is the shared timeline. Each sample line also records the OS UTC time at the clock read (`utcUnixSeconds`) and how long that read took (`utcReadSpanMs`), for comparing logs between PCs. The OS date and time are reference information only and are not used for synchronization.

**RTT and model corrections are not independently measured clock error.** Asymmetric paths can bias the estimate even when RTT is low. Nanosecond packet fields describe representation, not accuracy. Timestamps are taken in application code, so OS scheduling, network queues, and input/output pipelines affect results.

Two Wi-Fi clients maintained a synchronized state for approximately 27 minutes after an initial firewall-setup delay in a 30-minute trial. This demonstrates behavior in that setup, not a precision guarantee. See the [anonymized results](docs/wifi-30min-results.md) and [validation scope](docs/validation.md).

## Development

| Path | Purpose |
|---|---|
| `packages/com.liteclocksync.core/Runtime` | Shared C# implementation and Unity assembly definition |
| `src/LiteClockSync` | .NET Standard library project using the same sources |
| `packages/com.liteclocksync.timeline/Runtime` | Timeline layer C# implementation and Unity assembly definition |
| `src/LiteClockSync.Timeline` | .NET Standard library project for the timeline layer using the same sources |
| `samples/LiteClockSync.Console` | Host/client command-line examples |
| `samples/LiteClockSync.Timecode` | Timeline demo that plays and shows a timecode |
| `samples/LiteClockSync.Probe` | Measurement utility |
| `tests/LiteClockSync.Tests` | Executable test suite without an external test framework |

Run tests with **`dotnet run --project tests/LiteClockSync.Tests`**, not `dotnet test`. Build local packages with `dotnet pack src/LiteClockSync -c Release -o artifacts/packages` and `dotnet pack src/LiteClockSync.Timeline -c Release -o artifacts/packages`. CI builds, tests, and packs on Windows, macOS, and Linux. Loopback CI does not substitute for physical-network or Unity testing.

- [Wire protocol v1 — 日本語](docs/protocol.md)
- [Timeline wire protocol v1 — 日本語](docs/timeline-protocol.md)
- [Contributing](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [MIT license](LICENSE)

## References

- [Meta SPTP design](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [PTP/NTP timestamp exchange](https://www.ntp.org/reflib/ptp/)
- [Unity .NET compatibility](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
