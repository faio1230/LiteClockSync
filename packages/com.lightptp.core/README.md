# Light PTP

An experimental pure C# library for sharing a host-relative clock over a trusted LAN.

- Targets .NET Standard 2.1; no third-party runtime dependencies.
- UDP timestamp exchange, offset/frequency estimation, and holdover reporting.
- Does not change the OS clock or require GPS.
- Not wire-compatible with IEEE 1588, Meta SPTP, or NTP.
- No LTC/MTC support, authentication, or accuracy guarantee in this version.

See the [repository README](https://github.com/faio1230/light-ptp#readme) for setup, examples, clock semantics, and measurement limitations.

Licensed under MIT.
