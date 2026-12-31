# Measured performance

Two sets of numbers, from two different machines. Neither is his laptop.

## On Windows, both processes running (the real resting state)

Measured 2026-12-21 on a GitHub Actions `windows-latest` runner: 2 vCPU, the shipping host started
with its default configuration, the dashboard launched next to it, then both sampled over 10 seconds
with nothing else happening. From the `windows e2e` run for commit 5ed1b42.

| Process | Resident memory | CPU, percent of one core | CPU, percent of the 2-core machine |
| --- | --- | --- | --- |
| Bridge host (`InstinctBridgeX.exe`) | 80.8 MB | 7.03% | 3.52% |
| Dashboard (`InstinctBridgeXDashboard.exe`) | 125.0 MB | 8.91% | 4.45% |

Read these honestly: the dashboard polls the bridge for status, so "idle" here is not 0%. A runner's
CPU accounting is also coarse, and two vCPUs make any percentage noisy. What the numbers do show is
the order of magnitude - about 206 MB resident together, and single-digit percent of one core while
sitting open doing nothing.

## On Linux, the bridge host alone

Measured 2026-12-21T15:37:35Z on the Linux build box, .NET 10.0.405, one shared vCPU.

| Phase | Resident memory | CPU |
| --- | --- | --- |
| Idle, 10 s, no traffic | 96.3 MB | 0.10% |
| Under load, 60 sequential tool calls | 105.8 MB | 58.33% |
| 10 s after the load stops | 113.4 MB | not sampled |

Throughput under this load: 100.0 tool calls per second (0.60s for 60 calls), single client, sequential.

## What is NOT measured

- **His laptop.** Every number above comes from a shared CI runner, not from his machine. Different CPU,
  different RAM, different disk.
- **The desktop engine under sustained real use** - a long UI Automation walk, repeated screenshots.
  Single calls were timed in the audit journal (46 to 276 ms for a window capture), but nothing longer.
- **Battery impact**, which is what he actually cares about for a gaming laptop. That needs Windows
  powercfg / Energy reports on the device itself.

## The Rust core

From 1.20.0 the release notes quote the Rust core and the .NET host side by side: binary size, idle memory and time to
listening, measured by the `core` job in CI on both platforms. The first measurement of the core, on Linux with a
release build: 345,088 bytes, 1,908 KB idle RSS, 15 ms to listening. `docs/CORE.md` keeps the table and says where each
number comes from.
