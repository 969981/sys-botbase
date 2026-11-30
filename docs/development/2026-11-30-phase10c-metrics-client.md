# Phase 10C — firmware metrics client and device probe integration

dfec2f0 run 46358446158 passed 10/10 including ARM64 and host accumulator/profile tests. New DLL extension methods on ISwitchConnectionAsync support actual TCP and USB concrete transports, validate P1 stage, schema, numeric fields, framing and frequency; no interface contract changes. Explicit only, no auto probing or retry on unknown firmware. DevicePerformance final --metrics option collects 11 sequential stage counters before/after measured loop, excluding warmup and snapshot queries from host timer/allocation. Stores both snapshots and differences, averages and since-boot maxima (not interval max). Reject disabled, malformed, saturated, reset or incompatible counters. Snapshot traffic itself perturbs outer stages; nested timings overlap; no atomic snapshot or hardware result. Tests use TCP fixture, validate 22 query count and exact read delta; parser tests also cover USB NUL format, malformed fields, reset, disabled/saturated counters. Existing self-tests require zero diagnostic calls. USB hardware pending.

Example (use actual IP, known P1 firmware and Metrics=true; stop other clients):
dotnet DevicePerformance.dll wifi 192.168.1.123 6000 fast fast-fw 1000 fast-metrics.json --metrics

Optional memory range before --metrics; use only known readable addresses. No production firmware changes. Only usb-develop updated.
