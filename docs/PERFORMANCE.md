# Measured performance

Measured 2026-12-21T15:37:35Z on the Linux build box, .NET 10.0.405, one shared vCPU.
These are measurements of the **bridge host** (the process that actually runs on the laptop).

| Phase | Resident memory | CPU |
| --- | --- | --- |
| Idle, 10 s, no traffic | 96.3 MB | 0.10% |
| Under load, 60 sequential tool calls | 105.8 MB | 58.33% |
| 10 s after the load stops | 113.4 MB | not sampled |

Throughput under this load: 100.0 tool calls per second (0.60s for 60 calls), single client, sequential.

## What is NOT measured

- **The WPF dashboard.** It is a Windows-only process and cannot run on this box. Its memory and CPU are
  UNMEASURED. Do not quote a number for it until it has run on the actual laptop.
- **The desktop engine under real use** (screenshots, UI Automation walks). It compiles but has never
  executed, so any figure would be invented.
- **Idle cost with the dashboard also open**, which is the real resting state on his machine.
- **Battery impact**, which is what he actually cares about for a gaming laptop. That needs Windows
  powercfg / Energy reports on the device.
