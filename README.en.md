# Lite Clock Sync

[![Build and test](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**A lightweight, pure C# clock synchronization library for applications on a LAN.**

[日本語 README](README.md)

Lite Clock Sync gives applications a shared timeline measured in seconds since a designated host started. It uses a small UDP exchange, estimates clock offset and frequency differences, and exposes a clock without changing the operating system clock.

This is an **experimental 0.2.0 implementation** (the Heartbeat layer and host redundancy are added in the unreleased 0.3.0). It measures round trips with the four-timestamp exchange also used by NTP and PTP. No GPS, internet connection, or dedicated timing hardware is required.

The main body of Lite Clock Sync (LCS) is Clock, the shared clock. Timeline and Heartbeat are optional features you add when you need them.

| Layer | Position | Role | Namespace / UPM package | Default UDP port |
|---|---|---|---|---|
| Clock | Main body (the core) | Distributes a shared clock based on a host. Two hosts can back each other up | `LiteClockSync` / `com.liteclocksync.core` | 45880 |
| Timeline | Optional. Requires Clock | On top of Clock, distributes the play/stop state, the playback position, and the frame rate | `LiteClockSync.Timeline` / `com.liteclocksync.timeline` | 45881 |
| Heartbeat | Optional. Does not depend on Clock and can be used on its own | Lets devices tell each other they are running and detects when one stops | `LiteClockSync.Heartbeat` / `com.liteclocksync.heartbeat` | 45882 |

Timecode (hours:minutes:seconds:frames) is one display format of a Timeline position. Example uses are synchronized playback in Unity, C# applications, Unreal Engine, and similar.

## Features and scope

- Pure C# core targeting **.NET Standard 2.1**, with no third-party runtime dependencies.
- One explicitly configured host and multiple independent clients.
- Host redundancy: two hosts back each other up. When one stops, the other keeps distributing the Clock time and the Timeline position, and clients move to it.
- Two 48-byte UDP packets per exchange: one request and one response.
- Offset estimation, high-delay sample rejection, frequency estimation, and gradual phase correction.
- Acquisition, synchronized, holdover, and stopped states.
- Host session IDs to detect restarts and timeline resets.
- A Timeline layer (`LiteClockSync.Timeline`) that distributes play/stop state, position, and frame rate on top of the shared clock so each client can compute the same timecode. The host notifies clients as soon as the state changes.
- A Heartbeat layer (`LiteClockSync.Heartbeat`): playback machines and other devices send a small packet at a fixed interval, and a receiver decides `Alive`, `Stalled`, or `Lost` for each peer and raises an event. It only detects and reports; switching is the application's decision.
- Console examples, a timecode demo, a heartbeat demo, a JSONL measurement tool, and Unity UPM packages.

Playback timeline distribution is provided by `LiteClockSync.Timeline`. Combined with an application that reads LTC/MTC and converts it, it can also be used to distribute an LTC/MTC playback position to devices on the LAN for synchronized playback.

**Not implemented:** authentication, encryption, discovery (automatic host finding), hardware timestamping, genlock, or audio sample-clock synchronization. Host redundancy covers two hosts; three or more hosts and arbitration by a third party are out of scope. The Heartbeat layer detects and reports a stopped device; it does not switch anything.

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

## Timeline: distribute the playback position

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

The host starts both Clock (UDP `45880`) and Timeline (UDP `45881`) and shows the timecode, initially stopped, followed by the number of clients that queried within the last three seconds (for example `clients 2`). `Space` toggles play/stop, `R` returns to the start position, and `Q` or `Ctrl+C` quits. The client shows the timecode and its state; `Ctrl+C` quits. If the client has not synchronized 5 seconds after starting, it prints a one-time hint to stderr to check the host IP and firewall. Allow inbound traffic on both ports in the host's firewall.

- Frame rates: `24`, `25`, `30`, `60`, `29.97df` (29.97 fps drop frame). The default is `30`, and the default start is `01:00:00:00`. At `29.97df`, the start timecode accepts either `:` or `;` before the frames.
- Keys need a native console. With redirected input, the host starts playing at once and keys are not read.
- With redirected output, one line is written per second.
- The demo shows the shared timecode; it does not measure synchronization accuracy.

### Use from C#

Reference `src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj`, or build a local package as described under Development. The Timeline layer works together with the core `LiteClockSyncHost` and `LiteClockSyncClient`.

```csharp
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// Host: start the Clock host and the Timeline host, stopped at 01:00:00:00.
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

When stopping, dispose Timeline first and then Clock, and await `Completion` if needed. Timeline hosts and clients do not dispose the Clock host or client.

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

The Timeline layer distributes positions; the accuracy with which separate computers show the same frame has not been measured. The loopback tests run on a single computer.

## Host redundancy: back up the host with a second one

Two Clock and Timeline hosts can back each other up. When one host stops, the other keeps distributing the time and the playback position under the same session ID, and clients move to it. Because the session ID stays the same, clock readings continue without a step and the Timeline position does not jump. A single-host setup works with the same code and the same packets as before.

This does not use the Heartbeat layer: the two hosts watch each other with Clock queries. The Heartbeat layer is for detecting that a playback machine (main or backup) has stopped, as a cue for switching outputs.

- Each host names the other as its peer (`HostOptions.Peer`), and exactly one of them is the secondary (`Secondary = true`). Setting a peer on only one of the two is not supported.
- One host is `Reference` (the time reference) and the other is `Following` (synchronized to its peer, serving the same time). When the `Following` host gets no reply from its peer for one second by default, it promotes itself to `Reference`.
- When both hosts are `Reference` (see the limits below), the secondary yields. If the session IDs differ and the times are one second or more apart, the series that started later yields instead. If both hosts have the same `Secondary` setting, `PeerConflict` reports it; it is not resolved automatically.
- A Timeline host can be written to only while its Clock host is `Reference`. Otherwise it mirrors its peer's state, operations such as `Play` throw `InvalidOperationException`, and `Report` does nothing.
- A client takes an ordered list of candidates and starts with the first. When the current host has not replied for one second by default, it moves to another candidate that is replying. When the stopped host returns, the client does not move back automatically, so that a second switch does not happen during a show. The returning host becomes the `Following` backup.

See host redundancy in the [wire protocol](docs/protocol.md#ホストの冗長化) and the [timeline wire protocol](docs/timeline-protocol.md#ホストの冗長化) (Japanese) for the rules and defaults.

### Use from C#

Hosts (both run the same code; only the peer address and `Secondary` differ):

```csharp
using System;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// This is the primary at 192.0.2.10. On 192.0.2.11, set peerIp to 192.0.2.10 and Secondary = true.
var peerIp = IPAddress.Parse("192.0.2.11");
using var clock = LiteClockSyncHost.Start(
    new IPEndPoint(IPAddress.Any, LiteClockSyncHost.DefaultPort),
    new HostOptions { Peer = new IPEndPoint(peerIp, LiteClockSyncHost.DefaultPort), Secondary = false });
using var timeline = TimelineHost.Start(
    clock, new IPEndPoint(IPAddress.Any, TimelineHost.DefaultPort),
    new IPEndPoint(peerIp, TimelineHost.DefaultPort), FrameRate.Fps30, startFrame: 108000);

// Both are raised on a network thread.
clock.RoleChanged += (_, e) => Console.WriteLine($"role: {e.Previous} -> {e.Current}");
clock.PeerConflict += (_, _) => Console.WriteLine("both hosts have the same Secondary setting");
timeline.WritableChanged += (_, writable) => Console.WriteLine(writable ? "writable" : "read-only");

// Start returns at once. Until the role is decided (while looking for the peer, up to 5 s by default) the host does not reply.
await clock.WaitForReadyAsync();

// Only a host whose Clock is Reference can be written to.
if (timeline.IsWritable) timeline.Play();
```

Clients:

```csharp
using System;
using System.Linq;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

var hostIps = new[] { IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.11") };
using var clock = LiteClockSyncClient.Connect(
    hostIps.Select(ip => new IPEndPoint(ip, LiteClockSyncHost.DefaultPort)));
// Same number and order as the Clock candidates. A different number throws ArgumentException; a different order cannot be detected.
using var timeline = TimelineClient.Connect(
    clock, hostIps.Select(ip => new IPEndPoint(ip, TimelineHost.DefaultPort)));

// Raised on the network thread. With SameSession, clock readings continued without a step.
clock.CurrentHostChanged += (_, e) =>
    Console.WriteLine($"host: {e.Previous} -> {e.Current} (same session: {e.SameSession})");

// Before a show, check that the backup host is replying.
foreach (HostCandidateStatus host in clock.Hosts)
{
    Console.WriteLine($"{host.EndPoint} current={host.IsCurrent} responding={host.Responding} {host.Role}");
}
```

- `Start` on a host with a peer returns at once. Until the role is decided, `IsReady` is false, `SessionId` is 0, `Role` is `Following`, `Now` throws `InvalidOperationException`, and `TryRead` returns false.
- On a Timeline host that has not yet received a state to mirror, `Position`, `CurrentFrame`, `Playing` and `FrameRate` throw `InvalidOperationException`, and `TryRead(out position)` returns false.
- A client with one candidate sends the same packets at the same intervals as before. The one difference is that socket errors which used to end its communication thread and fault `Completion` no longer stop it; it treats them as a missing response and keeps running. The ranges of `FailoverAfter` and `StandbyPollInterval` are checked only with two or more candidates.

### The application decides where operations go

LCS does not forward operations such as play and stop to the other host. It only reports, through the Clock's `RoleChanged` and the Timeline's `WritableChanged`, that the primary host stopped, that the backup was promoted, and that it can now be written to. The application decides where to send operations from these events (keep operating on the backup host, notify a control application on another computer, and so on).

Drive Timeline operations (`Play`, `Stop`, `Locate`) from the Timeline's `WritableChanged` or `IsWritable`, not from the Clock's `RoleChanged`. Whether the Timeline can be written to changes typically about 10 ms after the Clock's role changes, so calling `Play()` inside a `RoleChanged` handler can throw `InvalidOperationException` because the timeline is not writable yet. A write made at the moment the role changes can also be discarded in favour of the peer's state.

When playback outputs are switched with a switcher (ATEM, vMix, devices controlled over OSC, and so on), LCS likewise only detects and reports. Sending to switchers is not part of this repository; it is done by separate adapters in other repositories.

### Demo

The timecode demo can run two hosts. Each host names the other's IP, one as `primary` and the other as `secondary`.

```sh
# on 192.0.2.10
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30 192.0.2.11 primary
# on 192.0.2.11
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30 192.0.2.10 secondary
# on a client
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- client 192.0.2.10 192.0.2.11
```

- Each host ends its line with its role (`Probing` before the role is decided) and whether it can be controlled (`writable` or `read-only`). A role change is reported on its own line. Only the `Reference` host can be controlled; a key pressed on the other host is answered with a one-line notice.
- The client ends its line with the number of the current host (`host 1` or `host 2`, in command-line order) and whether the other host is replying. A change of the current host is reported on its own line.
- To try it on one computer, have the two hosts listen on different loopback addresses (`host 127.0.0.1 01:00:00:00 30 127.0.0.2 primary` and `host 127.0.0.2 01:00:00:00 30 127.0.0.1 secondary`, with `client 127.0.0.1 127.0.0.2`). Some operating systems need configuration before loopback addresses other than `127.0.0.1` can be used.
- The demo only shows states; it does not switch anything.

### Host redundancy limits

- If only the link between the two hosts goes down while clients can still see both, the backup promotes itself and there are two `Reference` hosts with the same session ID. They cannot see each other, so this cannot be resolved. Their times drift apart slowly with the difference between their oscillators, and Timeline operations reach only the clients connected to the host where they were made. When the link returns, the secondary becomes `Following`, and operations made on the secondary are discarded.
- If packets between the two hosts are lost for about one second in a row, the backup promotes itself by mistake. When the link recovers, they return to one `Reference` automatically, but until then the situation is the same as above.
- If the last Timeline change before a host stops has not reached the backup, the state after the switch is the one before that change.
- Clients connected to the backup host carry the synchronization error between the backup and the primary in addition to their own.
- Clients of 0.2.0 and earlier cannot use a `Following` host or the secondary host. They can still talk to the primary host while it is `Reference`.
- Three or more hosts, automatic host discovery, and authentication are out of scope.
- The failover tests run on loopback on a single computer. Between separate computers, failover was measured only four times, by stopping the host process (see [validation](docs/validation.md)). Unplugging a cable, agreement between clients after a failover, and behavior in Unity have not been checked.

## Heartbeat: detect a stopped device

`LiteClockSync.Heartbeat` lets devices on the LAN tell each other that they are running. With a main and a backup playback machine, it is used to detect within a few frames that one of them has stopped. It depends on neither Clock nor Timeline and can be used on its own. Redundancy of the Clock and Timeline hosts works without the Heartbeat layer.

- The sender (`HeartbeatSender`) sends a 40-byte UDP packet from its own thread to its targets at a fixed interval (8 ms by default). Several targets can be given. The default port is UDP `45882`.
- The application calls `Tick()` once per render loop (or similar), which advances a counter carried in the packet. `Tick()` only increments a value; it neither sends nor waits. `SetStatus(uint)` carries a value of the application's choosing.
- The receiver (`HeartbeatMonitor`) decides a state for each pair of source IP address and channel and raises `PeerChanged` when it changes.

| State | Meaning |
|---|---|
| `Alive` | Packets arrive and the counter advances. |
| `Stalled` | Packets arrive, but the counter has not advanced for more than `StallAfter` (for example, only the render loop has stopped). |
| `Lost` | More than `LostAfter` has passed since the last packet. Includes a peer registered in advance from which nothing has been received yet. |

The default thresholds are 100 ms for both `LostAfter` and `StallAfter` (three frames at 30 fps). The threshold actually used is the longer of the configured value and three times the send interval the peer announces in its packets. When a sender restarts, `PeerChanged` is raised with `Restarted` set.

LCS only detects and reports; it never switches anything. Whether to switch is decided by the application that receives the event. Sending to switchers (ATEM, vMix, devices controlled over OSC, and so on) is not part of this repository; it is done by separate adapters in other repositories. After switching, we recommend not switching back automatically when the peer returns to `Alive`, so that a second switch does not happen during a show.

### Demo

Watcher (listens on UDP `45882` on all IPv4 interfaces):

```sh
dotnet run --project samples/LiteClockSync.Heartbeat -c Release --no-build -- watch
```

Sender (replace the example address with the watcher's LAN IP):

```sh
dotnet run --project samples/LiteClockSync.Heartbeat -c Release --no-build -- send 192.0.2.20
```

Use `send 127.0.0.1` for a same-machine check.

- `send <target[,target...]> [intervalMs=8] [fps=60] [channel=0]`: starts a sender and calls `Tick()` at the given fps. It prints the packets sent and the counter once per second. `S` pauses and resumes `Tick()` (the watcher then shows `Stalled`), and `Q` or `Ctrl+C` quits.
- `watch [listen-ip=0.0.0.0] [lostMs=100] [stallMs=100] [expected-ip,...]`: starts a receiver. It prints a line as soon as a state changes, and the state of each peer once per second. `stallMs` `0` turns `Stalled` off. If nothing has been received 5 seconds after starting, it prints a one-time hint to stderr to check the target and the firewall. `Ctrl+C` quits.
- `measure <target> [intervalMs=8] [seconds=10]`: measures the send interval and the CPU it costs. With a loopback target, it shows the intervals it receives itself.
- Targets and the listen address are `IP` or `IP:port`. Allow inbound UDP `45882` in the watcher's firewall.
- The demo only shows states; it does not switch anything.

### Use from C#

Reference `src/LiteClockSync.Heartbeat/LiteClockSync.Heartbeat.csproj`, or build a local package as described under Development.

Sender (playback machine):

```csharp
using System.Net;
using LiteClockSync.Heartbeat;

// Send to the peer and to the watcher, every 8 ms (the default).
using var sender = HeartbeatSender.Start(new[]
{
    new IPEndPoint(IPAddress.Parse("192.0.2.20"), HeartbeatSender.DefaultPort),
    new IPEndPoint(IPAddress.Parse("192.0.2.30"), HeartbeatSender.DefaultPort),
});

// Call once per render loop.
sender.Tick();
sender.SetStatus(1);   // any value; receivers read it as PeerStatus.Status
```

Receiver (watcher):

```csharp
using System;
using System.Net;
using LiteClockSync.Heartbeat;

using var monitor = HeartbeatMonitor.Start(new IPEndPoint(IPAddress.Any, HeartbeatSender.DefaultPort));

// Raised on the evaluation thread. Keep handlers short.
monitor.PeerChanged += (_, e) =>
    Console.WriteLine($"{e.Peer.Address} ch{e.Peer.Channel}: {e.Previous} -> {e.Current}{(e.Restarted ? " (restarted)" : "")}");

// A registered peer is listed as Lost until its first packet arrives.
monitor.Expect(IPAddress.Parse("192.0.2.10"));
monitor.Expect(IPAddress.Parse("192.0.2.11"));

foreach (PeerStatus peer in monitor.Peers)
{
    Console.WriteLine($"{peer.Address} {peer.State} counter {peer.Counter} lost {peer.LostPackets}");
}
```

At 60 fps, set the thresholds to three frames (50 ms). Use `frames` to change the number of frames.

```csharp
using var monitor = HeartbeatMonitor.Start(
    new IPEndPoint(IPAddress.Any, HeartbeatSender.DefaultPort),
    HeartbeatMonitorOptions.ForFrameRate(60));   // LostAfter and StallAfter both 50 ms
```

An application that does not call `Tick()` sets `StallAfter` to `null` to turn `Stalled` off. The send interval is `HeartbeatSenderOptions.Interval` (1 ms to 1 s); to run several senders on one computer, tell them apart with `HeartbeatSenderOptions.Channel`.

```csharp
var options = new HeartbeatMonitorOptions { LostAfter = TimeSpan.FromMilliseconds(100), StallAfter = null };
```

`PeerChanged` is raised on the evaluation thread; in Unity or other UI code, hand the work over to the main thread. Exceptions from handlers are ignored and evaluation continues. When stopping, call `Dispose` and await `Completion` if needed. `Dispose` does not wait for the evaluation thread to finish, so a few events can still arrive just after `Dispose`. See the [Heartbeat wire protocol](docs/heartbeat-protocol.md) (Japanese) for recommended values, the load estimate, and the values measured on the development computer.

### Heartbeat limits

- When only two machines watch each other, "the peer stopped" cannot be told apart from "my own link went down". We recommend also running a receiver on a third machine, the one that controls the switcher, and watching both the main and the backup from there.
- Heartbeat only tells whether packets arrive and whether the counter advances. It cannot tell whether the correct picture is being output.
- Shorter thresholds make false detections from short OS pauses or garbage collection more likely.
- False detections increase on Wi-Fi. We recommend wired connections for watched devices.
- There is no authentication. It is meant for trusted LANs.
- The loopback tests run on a single computer. Detection time between separate computers was measured only once, with two senders on Wi-Fi (see [validation](docs/validation.md)).

## Unity

Target Unity 2022.3+ with the .NET Standard 2.1 API compatibility level. In Package Manager, choose **Add package from git URL**:

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

Alternatively, choose **Add package from disk** and select `packages/com.liteclocksync.core/package.json` in a local checkout. Import the **共通時計** (Shared Clock) sample and attach `SharedClockExample` to a GameObject. Enable `Run As Host` on one instance and configure its IP on the others.

To use the Timeline layer, install the core package first and then add the Timeline package, either from disk (`packages/com.liteclocksync.timeline/package.json`) or with this git URL. There is no Unity sample for the Timeline layer yet.

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.timeline
```

The Heartbeat package does not depend on the core and can be added on its own, either from disk (`packages/com.liteclocksync.heartbeat/package.json`) or with this git URL. There is no Unity sample for the Heartbeat layer yet, and importing it into Unity has not been checked.

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.heartbeat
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
| `src/LiteClockSync.Timeline` | .NET Standard library project for the Timeline layer using the same sources |
| `packages/com.liteclocksync.heartbeat/Runtime` | Heartbeat layer C# implementation and Unity assembly definition |
| `src/LiteClockSync.Heartbeat` | .NET Standard library project for the Heartbeat layer using the same sources |
| `samples/LiteClockSync.Console` | Host/client command-line examples |
| `samples/LiteClockSync.Timecode` | Timeline demo that plays and shows a timecode |
| `samples/LiteClockSync.Heartbeat` | Heartbeat demo: sender, watcher, and interval measurement |
| `samples/LiteClockSync.Probe` | Measurement utility |
| `tests/LiteClockSync.Tests` | Executable test suite without an external test framework |

Run tests with **`dotnet run --project tests/LiteClockSync.Tests`**, not `dotnet test`. Build local packages with `dotnet pack src/LiteClockSync -c Release -o artifacts/packages`, `dotnet pack src/LiteClockSync.Timeline -c Release -o artifacts/packages`, and `dotnet pack src/LiteClockSync.Heartbeat -c Release -o artifacts/packages`. CI builds, tests, and packs on Windows, macOS, and Linux. Loopback CI does not substitute for physical-network or Unity testing.

- [Wire protocol v1 — 日本語](docs/protocol.md)
- [Timeline wire protocol v1 — 日本語](docs/timeline-protocol.md)
- [Heartbeat wire protocol v1 — 日本語](docs/heartbeat-protocol.md)
- [Contributing](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [MIT license](LICENSE)

## References

- [Meta SPTP design](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [PTP/NTP timestamp exchange](https://www.ntp.org/reflib/ptp/)
- [Unity .NET compatibility](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
