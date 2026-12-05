# Two Wi-Fi clients, one shared host

Date: 2026-11-30. One wired Windows PC acted as the host; two Windows laptops connected as Wi-Fi clients. Synchronization used direct LAN addresses. Both clients followed the same host session.

This report is anonymized. Raw logs and machine-specific configuration remain local and are not distributed with the source.

## Observations

| Metric | Client A | Client B |
|---|---:|---:|
| Probe runtime | 1800.043s | 1800.061s |
| Time until first synchronization | 178.564s | 134.092s |
| Time in synchronized state | 1621.475s (27m 1s) | 1665.965s (27m 46s) |
| Holdover transitions | 0 | 0 |
| Host session changes | 0 | 0 |
| Backward clock readings observed | 0 | 0 |
| Accepted measurements | 6351 | 6551 |
| Measurements rejected by the model | 58 | 29 |
| Accepted RTT p50 | 1.907ms | 1.619ms |
| Accepted RTT p95 | 2.391ms | 1.983ms |
| Accepted RTT p99 | 5.024ms | 2.712ms |
| Maximum accepted RTT | 11.311ms | 10.846ms |
| Maximum age of last accepted measurement | 2.380s | 1.580s |
| Maximum model phase correction | 0.077ms | 0.080ms |
| Final estimated frequency correction | +10.077ppm | +8.981ppm |

Initial acquisition delays include time spent enabling the host firewall rule. Both clients began synchronizing almost simultaneously after traffic was allowed. These are 30-minute probe runs, not full 30-minute runs in the synchronized state.

There were gaps of up to 2.380s and 1.580s between accepted observations, below the default three-second holdover threshold. Backward-reading checks used samples taken roughly every 100ms. Specific application workloads and their timing were not recorded, so this is not a controlled Unity/load benchmark.

## What this does and does not show

The implementation maintained the synchronized state in this setup for roughly 27 minutes. It did not independently measure the clients' actual clock offset from the host or from each other.

In particular, **a model correction below 0.08ms does not establish accuracy within 0.08ms**. Unequal forward/reverse delays can bias the estimate. Rejection counts cover responses passed to the clock model, not total packet loss; timeouts and malformed/unmatched responses are excluded.

The test host was stopped after the completed logs were collected. Repeat with controlled workloads and an independent timing reference before drawing conclusions about an application's output synchronization.
