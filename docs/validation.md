# Validation scope

## Automated checks

The suite is an executable .NET 8 program. Run `dotnet run --project tests/LightPtp.Tests -c Release`. It currently covers 11 scenarios:

1. Fixed wire vector, big-endian fields, and malformed packet rejection.
2. Known clock offset and cancellation of host processing time.
3. A known 100ppm frequency difference and long holdover extrapolation.
4. Delay outliers, non-finite values, negative RTT, and expected asymmetric-path bias.
5. Nondecreasing readings and reacquisition after a host restart.
6. Invalid options.
7. Bounded phase correction during holdover.
8. Synthetic jitter and intermittent queue spikes.
9. Mismatched sequence, timestamp, and sender rejection.
10. UDP loopback synchronization, malformed traffic, holdover, and host restart.
11. No-server cancellation, repeated disposal, and stopped state.

The deterministic jitter test uses seed 1588, independent one-way delays of 1–4ms, an additional 40ms outbound spike every 13th sample, and 80ppm host drift. Of 400 samples, 370 are accepted and 30 rejected. The observed maximum error against the known simulated clock after warm-up was approximately 0.476ms. This is a result for that model, not a Wi-Fi accuracy guarantee.

## Local validation

Windows x64 builds, the 11 tests, and separate-process host/probe smoke checks have been run. Self-contained Windows executables, JSONL file output, and timed host shutdown have also been exercised. CI is configured to build, run the same tests, and pack on Windows, macOS, and Linux; consult the current workflow run for each platform's result.

Loopback tests share a machine and its oscillator. They can detect implementation failures but cannot establish physical-network synchronization accuracy. Integration-test tolerances are deliberately broad and are not performance specifications.

## Physical-network observations

Two Windows Wi-Fi laptops were tested against one wired Windows host using LAN addresses directly. Each probe ran for 30 minutes, including an initial firewall-configuration delay. Both maintained the synchronized state for the remainder, approximately 27 minutes. See the [anonymized field report](wifi-30min-results.md).

Raw field logs, hostnames, private addresses, session identifiers, remote-access details, and machine-specific setup scripts are not included in the public repository.

## Not yet validated

- Synchronization error against an independent physical time reference.
- LTC/MTC input-to-output timing; those integrations are not implemented.
- Controlled Unity/media workloads and hardware display/audio timing.
- Physical macOS networks and Unity Editor/Mono/IL2CPP deployments.
- Extended operation, sleep/resume, and network recovery across a representative range of devices.

`Synchronized` means recent samples were accepted. Small model corrections or low RTT do not establish an equivalent accuracy bound.
