# Changelog

## 0.1.0 — Experimental initial implementation

- Add the pure C# / .NET Standard 2.1 host-relative clock library.
- Define a versioned, fixed-size UDP request/response protocol.
- Estimate clock offset and frequency differences; filter high-delay samples and apply bounded phase correction.
- Expose acquisition, synchronized, holdover, stopped, and host-session state.
- Add console host/client examples, a JSONL probe, and a Unity UPM sample.
- Add deterministic timing tests and UDP loopback lifecycle/validation tests.
- Document an anonymized two-client Wi-Fi trial and its measurement limitations.

LTC/MTC input/output and media-timeline distribution are not part of this version.
