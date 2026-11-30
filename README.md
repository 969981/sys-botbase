# usb-botbase
A Nintendo Switch (CFW) sys-module that allows users to remote control their Switch via sockets or USB via a config file, as well as read and write to a game's memory. This can be used to create bots for games and other fun automation projects.

## Features:
### Remote Control:
- Set controller state
- Simulate button press, hold, and release
- Simulate touch screen drawing

### Memory Reading and Writing:
- Read/write x amount bytes of consecutive memory from RAM based on:
    1. Absolute memory address
    2. Address relative to main nso base
    3. Address relative to heap base

### Screen Capture:
- Capture current screen and return as JPG

## Disclaimer:
This project was created for the purpose of development for bot automation. The creators and maintainers of this project are not liable for any damages caused or bans received. Use at your own risk.

## Installation
1. Download [latest release](https://github.com/Koi-3088/usb-botbase/releases/latest) and extract into your Nintendo Switch SD card.
2. Open the `config.cfg` located in `atmosphere/contents/430000000000000B` using your favorite text editor.
3. Change text to `wifi` if you want to connect wirelessly using sockets, or `usb` if you want to connect using a USB cable. Defaults to `usb`.
4. Restart your Switch.
5. Follow [SysBot's usb-botbase setup guide](https://github.com/kwsch/SysBot.NET/wiki/Configuring-a-new-USB-Connection).

When installed correctly, usb-botbase will make your docked joy-con's home button glow on switch bootup. If this does not happen, usb-botbase is not installed correctly.

![](joycon-glow.gif)

## usb-develop performance profiles (experimental)

Use the versioned [usb-develop prereleases](https://github.com/969981/sys-botbase/releases), not the upstream latest release. Install **one** firmware ZIP and reboot.

- `usb-develop-wifi.zip` / `usb-develop-usb.zip`: Legacy aliases.
- `usb-develop-wifi-legacy.zip` / `usb-develop-usb-legacy.zip`: original 50 ms main-loop wait.
- `usb-develop-wifi-fast.zip` / `usb-develop-usb-fast.zip`: zero successful-loop wait; Wi-Fi requests TCP_NODELAY, USB keeps a 1 ms idle/error backoff when zero is configured.

All packages contain identical NSP bytes. `config.cfg` remains exactly `wifi` or `usb`. An independent `performance.cfg` under `atmosphere/contents/430000000000000B/` is loaded at boot:

```ini
[Performance]
Mode=Fast
# Optional overrides:
# MainLoopSleepTime=0
# TcpNoDelay=true
```

Missing or malformed performance configuration falls back to Legacy. Legacy packages explicitly overwrite performance.cfg to prevent stale Fast settings. TCP_NODELAY is best effort on firmware; runtime `configure mainLoopSleepTime` remains supported. No new protocol, negotiation, or port. Old DLLs need no configuration API, but can still change firmware pacing via existing commands.

For the enhanced DLL only, configure while idle:

```csharp
socket.ApplyPerformanceProfile(PerformanceProfile.Fast);
// For verified large-read-capable Wi-Fi firmware ONLY:
socket.ApplyPerformanceProfile(PerformanceProfile.Fast, verifiedLargeReads: true);
// Revert profile-managed settings:
socket.ApplyPerformanceProfile(PerformanceProfile.Legacy);
```

The async and sync Wi-Fi extensions enable local TCP_NODELAY and remove artificial read pacing; default chunk limit is unchanged unless explicitly opted into 32 KiB reads. USB extension accepts the profile alone and sets read pacing to 0/1 ms. Neither changes write chunk limits, write pacing, nor sends configuration commands to the console. Firmware and DLL profiles are independent. Standard and ACNH Legacy DLLs remain separate choices. Fast is experimental until real Switch TCP/USB testing; host CI is not device certification.

### Optional firmware metrics

Add `Metrics=true` under `[Performance]` in performance.cfg and reboot. Default is false for both presets. The explicit read-only command `getPerfStats <stage>` returns one ASCII line (TCP LF or USB length-prefixed NUL-terminated ASCII); it is not sent by legacy applications. Use a separate test session, not concurrent with other untagged clients. Format:

`P1 stage enabled tickFrequency count totalTicks maxTicks bytes errors`

Stages: command, rx, lock, attach, detach, metadata, read, hex, flush, usbtx, sleep. Counts are cumulative since boot; query before/after to compare deltas. Stages overlap (command includes nested SVC and HEX/USB output), so do not sum. HEX includes stdio writes; flush is separate and can include actual socket blocking. USB rx measures payload only, not idle header wait. Read bytes are attempted bytes; read errors count failed SVCs. Metadata success means the outer function returned through its normal path, not every inner API succeeded. Command errors are not inferred from legacy response content. Queries exclude command/nested metrics, but may affect rx/lock/flush/sleep. Enabled timing has measurement overhead; no histogram or physical results yet.

The enhanced DLL exposes `GetFirmwarePerformanceAsync(stage, token)` and `GetFirmwarePerformanceSnapshotAsync(token)` on the async connection interface, with explicit supported concrete TCP/USB transports. No calls occur by default. DevicePerformance supports a final `--metrics` argument for P1-capable firmware with Metrics=true. Do not use it on unsupported firmware: the legacy protocol has no capability negotiation, and a timeout may require reconnect. The tool queries all 11 stages after warmup and after the measured loop. JSON contains raw snapshots and deltas; since-boot maxima are not interval maxima. Metrics are cumulative, non-atomic, and overlapping. Use a dedicated client and reboot before a controlled comparison. Counter reset, disabled, malformed or saturated metrics fail the requested metrics test rather than fabricating numbers.

### Relative read lifecycle

`peek`, `peekMain`, `peekMulti`, and `peekMainMulti` resolve the base and execute the read with one command-scoped debug handle. They do not fetch title version or build ID. A fresh active PID is resolved each time and rechecked after base discovery. The legacy requirement for a valid main module is retained even for heap reads; zero/invalid base and overflowing ranges fail with the existing empty-read response (LF or zero USB length). No cached handles or bases across requests. Absolute reads, pointer chains, writes and explicit identity queries retain their existing paths. The metadata metric now includes lightweight base discovery in addition to explicit full metadata queries; compare by command type. Hardware timing and process-switch races remain to be validated.

### Pointer read lifecycle

`pointerPeek` and `pointerPeekMulti` use one command-scoped debug handle for all dereferences and final payload reads. The multi parser validates the complete batch before process attachment (up to the existing 40 chains). Chain order, signed jumps, final non-dereferenced offset, response framing and full-response allocation are unchanged. The active PID is checked after base discovery and again after chain resolution; the handle stays bound to the original process. No across-command caching, automatic retries, or writes are introduced. Pointer address-only queries and pointer writes are unchanged. A failed chain aborts the full batch with the legacy empty-read response. Host fixtures verify address arithmetic, not live process behavior.

### Selective identity queries

`getMainNsoBase`, `getHeapBase`, `getTitleID`, `getTitleVersion`, and `getBuildID` now request only the necessary field, with the original attach/main-module validity gate and a fresh active PID recheck. Build ID and base come from the same loader module result. No cross-request cache; full metadata callers and all command response formatting remain as before (including historical USB Build ID length and missing-module behavior). Version query still uses the existing NS implementation. Host tests validate the field selection plan and module selection rule; device IPC timing and compatibility remain unmeasured.

### Small read buffers and optional MultiRead coalescing

Read response buffers up to 1024 bytes use a local 16-byte-aligned buffer; larger allocations retain heap ownership and the existing response boundaries. No cross-request cache. Both profiles share this optimization; command parser/other allocations are not eliminated.

Optional `CoalesceReads=true` in performance.cfg (reboot required) merges consecutive nonempty, exactly adjacent entries in original order up to 32 KiB in MultiRead payload reads. Default false for both Legacy and Fast. It applies to absolute, relative and pointer batch payloads; pointer dereferences remain independent. It never sorts, fills gaps, merges overlaps, or skips zero-sized barriers. The wire format and output byte order remain the same for stable readable memory. Live-memory observation boundaries and failures crossing mappings can differ; no automatic retries or extra reads are introduced. Enable only after device validation, and compare the read counter with Metrics=true.

### Small command buffers

The parser keeps a private command copy using a local 1024-byte buffer (including NUL) and a local vector of 16 argument pointers. Larger inputs/vectors use independent heap fallback. The original 4096 argument limit, delimiters, callback lifetime, empty command handling and unchanged echo input remain. USB receive also uses a local 1024-byte buffer for declared payload plus NUL; larger frames use heap fallback. No retained USB receive buffer, no wire framing changes, no claims about allocations internal to libnx. This eliminates explicit receive/parser/response allocations for typical small read commands in the application path, not every allocation in the firmware or OS.

### Legacy write parameter decoding

The scalar HEX/decimal decoder converts valid digit pairs directly instead of calling `strtoul` for every byte. Odd-length input still pads the first digit with zero; malformed pairs use the original `strtoul` behavior, including the historical lowercase-x prefix rule. Output ownership stays heap-based because freeze entries retain the decoded data. Failed allocation now returns NULL with size zero and the five command callers skip the write/freeze operation. No new write command or reply. Host tests compare all non-NUL byte pairs in both bases, odd digits and representative legacy arguments, and benchmark decode only. Physical-device timing and SIMD implementation are not yet established.

### ARM64 HEX SIMD

AArch64 builds with NEON enabled use 16-byte table lookup/interleaved uppercase HEX encoding and 32-character validated HEX decode. All invalid vector blocks fall back to the permissive scalar decoder without writing partial SIMD results; odd digits, tails and decimal input preserve legacy behavior. Non-ARM64 builds use scalar automatically; define LEGACY_HEX_FORCE_SCALAR for diagnostic builds. No new protocol or persistent buffers. ARM64 Linux QEMU tests verify selected NEON and forced scalar paths, not physical Switch speed; firmware build is a separate ARM64 target.

### Extended HEX metrics

The original eleven P1 counters and default DLL snapshot stay compatible. With Metrics=true, newer firmware additionally supports `getPerfStats hexencode` (pure encoding, input bytes) and `getPerfStats hexwrite` (stdio write, accepted ASCII bytes), one sample per block. Query explicitly with GetFirmwarePerformanceAsync; ExtendedHexStages exposes names. Existing hex counter still includes both stages and measurement overhead; flush remains separate and stdio write is not actual network delivery. No extra sampling with metrics off. Production block stays 2048 input bytes; host tests compare 512/2048/4096/8192/16384 blocks. No new block config until hardware evidence.

### Experimental TCP output block sizes and extended probe

Both default profiles retain 2048 raw bytes per HEX output block. To compare larger blocks on a real device, explicitly set HexBlockBytes=4096 or 8192 in performance.cfg and reboot. Only memory-read HEX output uses this option; small responses stay on the original path, USB is unaffected, and an extra fixed 16KiB BSS scratch region is reserved. No heap allocations or new wire framing. Invalid/duplicate config falls back to Legacy. The option is experimental, not a measured speedup. DevicePerformance --metrics-extended collects all 13 stages before and after the measurement (26 queries). Use only firmware supporting both newer stages, with Metrics=true. --metrics still collects the original 11; without either option no diagnostic commands are sent. Firmware label is supplied by operator; compare separate runs with the same device, workload and network.

### USB response failure isolation and direct destination reads

Legacy four-byte little-endian response header and one payload call remain unchanged. Invalid response sizes, short headers or short payloads mark the USB response stream broken; no payload is sent after a short header, no retries or extra echo frames are issued, and the command loop reinitializes USB before continuing. Host tests cover framing and short writes; device reinitialization requires real hardware verification.

DLL raw Read(byte[]) receives directly into the caller's buffer after validating header size, avoiding the intermediate array and copy. If the destination is too small or I/O fails, disconnect and reconnect before reuse; a failed read may leave partial bytes in the caller's buffer. Existing byte[]-returning APIs still allocate their owned result. Default read pacing, native endpoint chunk size and command framing are unchanged.

### Experimental USB read policies

For real-device comparison, `UsbSvcReadBytes=32768`, `65536`, or `131072` changes only the SVC chunk cap of contiguous USB reads (peek/peekMain/peekAbsolute); default 22016 for both profiles. TCP, Pointer and MultiRead retain their existing SVC boundaries. `UsbAlignedBuffers=true` requests page-aligned response allocations for USB reads >=4096 bytes, rounded to whole pages; no caching and no extra payload bytes sent. Both flags are independent, boot-only and experimental. Allocation failure returns the normal empty-read response; no retry. Larger SVC calls can change live-memory observation and failure boundaries. The libnx upstream synchronous USB path uses a bounce buffer for unaligned pointers and direct buffer for page-aligned pointers ([source](https://github.com/switchbrew/libnx/blob/34f912a264724258699fe18b3751c26e62dec9bc/nx/source/runtime/devices/usb_comms.c)); the exact installed libnx revision is not yet verified. USB frame and host endpoint chunk size are unchanged. DevicePerformance allows explicit known readable USB ranges up to 128KiB; Wi-Fi remains capped at 32KiB. Compare Metrics=true on physical hardware before enabling either experimental option.

### Experimental host USB payload cap

SwitchUSB.ReadTransferSizeOverride (null by default) accepts 4096/8192/16384/32768/65536/131072 bytes. Set while idle; both host profiles keep the legacy LibUsbDotNet default unless explicitly overridden. The cap is captured once per response and only changes payload request length, never the 4-byte header, command framing, timeout or write chunk size. Partial successful reads advance by actual bytes; zero/invalid progress and native errors disconnect. DevicePerformance USB accepts --usb-chunk=32768 before the optional metrics flag and records the requested override. Physical USB validation is required; this is synchronous endpoint I/O, not native async URB pipelining.

### TCP delay diagnostics

Linux-only `python3 tests/tcp-delay-diagnostic.py --report reports/tcp-delay-diagnostic.json` compares server TCP_NODELAY, receiver TCP_QUICKACK hints (default/delayed/quick), single vs split response writes (deliberate 1ms gap), and independent 50ms post-response application pacing. All cases verify exact response bytes. Latency percentiles and counts >=30/40ms are diagnostic, not release performance thresholds. This is a synthetic localhost fixture, not the DLL or Switch network stack, and TCP_QUICKACK is a transient hint rather than a guaranteed ACK schedule. No production transport settings change. Use physical-device measurements and packet capture to attribute any actual ~40ms delay.

### Single-pass argument vector and publication fallback

The parser no longer scans separators to estimate an argument count. It tokenizes the private mutable copy once with the original delimiters and grows the argument vector only for actual tokens, from 16 up to 4096 entries. Larger commands can require several geometric allocations; common commands retain zero explicit parser heap allocations. Original input, callback contract, nested parsing and overflow rejection remain. Host differential tests compare against the previous implementation; the benchmark includes callback cost and is not a Switch measurement.

Verified release files are uploaded as an Actions artifact before attempting prerelease publication. A GitHub Release permission failure still fails the publish step; no permission bypass or release overwrite is attempted. The artifact remains available to authorized users for 30 days.

### Experimental complete small TCP read responses

`TcpCoalesceSmallReplies=true` (boot-only, default false in both profiles) emits the uppercase HEX and LF of read responses up to 1024 binary bytes through a single initial stdio write. Partial writes retain existing progress/error handling, and command-level flush, locks, echo and large streaming behavior remain. No direct socket send, no USB change, no promised packet boundary. Applies to contiguous, pointer and multi read results within the size limit. hexwrite byte metrics exclude LF as before, but timing now includes the combined LF write. Linux synthetic delay diagnostic observed ~41ms with deliberately split small replies and Nagle enabled; this is evidence for an experiment, not physical Switch timing.

### Experimental direct small TCP replies

`TcpDirectSmallReplies=true` (boot-only, default false in both profiles) implies coalescing for read responses <=1024 binary bytes. The dispatcher keeps the original stdout binding and output lock, flushes preceding logs, then sends the complete HEX+LF frame to the current command socket. A failed send is never replayed; echo is suppressed and the dispatcher drops the client. Normal logs, echo, non-read responses, asynchronous completion ownership, USB and large reads keep existing routes. The send is synchronous and can block like the existing stdio path; no claim of fewer kernel calls, packet boundaries or improved hardware performance. The existing hexwrite counter includes the preceding flush and socket send time in this mode (ASCII bytes still exclude LF). The final command flush remains separately measured. Host socketpair tests verify ordering and client isolation; physical Switch testing is required.

### USB asynchronous transfer research

`tests/UsbAsyncPrototype` is a test-only project, not shipped as a production USB transport. It audits the actual restored LibUsbDotNet assembly for async/endpoint APIs, then exercises a simulated completion-based legacy frame session. It verifies stable command buffers, exact headers, partial payload progress, serialized ownership, and cancellation without releasing the session before the outstanding endpoint task settles. A failed or cancelled in-flight frame poisons the session; no automatic replay. No actual native transfer is submitted and no existing USB API, default profile, or firmware behavior is changed. The upstream protected async transfer API lacks a CancellationToken parameter; native adapter and safe cancellation/cleanup require further investigation.

### USB native transfer lifetime model

The pinned package informational version is 3.0.224+a89bc81569. Public ReadAsync/WriteAsync APIs exist, but source at that revision exposes ownership concerns: on SubmitTransfer error the dictionary entry and native transfer are not explicitly removed/freed; completion is published before unpin/free. The test-only lifetime model uses simulated driver status and real managed pin/unmanaged scratch ownership to verify cleanup-before-publication, failed submission, cancellation outcomes, duplicate completion and races. It is not a replacement native driver and cannot prove LibUsbDotNet is safe. Production transport remains synchronous; no use of the affected API until a safe adapter/dependency and physical validation are established.

### Native USB API smoke and handle leases

Linux CI compiles against the system libusb headers and runs a no-device native smoke test: version/ABI offsets, allocation/free, cancellation of unsubmitted transfers (NOT_FOUND), and bounded event processing with device discovery disabled. No hardware is opened, claimed or submitted to. It validates the installed Linux library, not Windows or the NuGet native runtime. A separate test-only SafeHandle lease model retains native handle references during an outstanding transfer, tests exactly-once release and close/completion races. SafeHandle ownership does not replace interface/context shutdown serialization. Cancellation of a successfully submitted native transfer still requires the terminal callback; do not free it on cancel return. The production USB path is unchanged.

### Managed/native ABI witness and event pump

Linux CI builds a test-only C shim against the installed libusb headers and checks its layout against C# sequential struct metadata (pointer size, total size, 12 offsets). It performs 1024 native allocation/field round trips and non-flight cancellations, plus 32 no-device event context cycles with a bounded pump, interrupt, thread join, and only then context release. No production P/Invoke, no actual USB transfer submission, and no Windows ABI claim. A real adapter still needs pending-transfer drain and device/interface lifecycle coordination before context shutdown.

### Pending USB transfer drain model

The test-only PendingTransferRegistry atomically closes admission, snapshots active transfer lifetimes, requests cancellation without holding the registry lock, and publishes drain only after all cleanup-owned completions and cancellation dispatch finish. A timed-out or cancelled drain wait does not release native resources or reopen admission. Duplicate close shares the same drain task; a new connection needs a new registry. Rejected registration remains caller-owned. Fixtures cover cancel outcomes, inline completion, pre-submit cancellation, 256 register/close races and 128 parallel completions. Real interface/device/context shutdown and a native adapter are not implemented here; production transport is unchanged.

### Native callback bridge fixture

The Linux test-only native shim allocates real libusb transfer objects, attaches a pinned C# buffer and rooted callback, checks outgoing bytes in C and invokes the callback through the native function pointer with synthetic completion data. The bridge combines FrameSession, TransferLifetime and PendingTransferRegistry, verifying a 128KiB frame, timeout/cancel/disconnect mapping and cleanup on synthetic submit failure or rejected admission. No device is opened or claimed, no libusb_submit_transfer is called, and no production adapter or hardware throughput claim is made. The test uses the Linux Cdecl callback ABI; Windows requires independent validation.

### Native connection prototype

The test-only Linux C shim includes a connection candidate path using VID/PID 057E:3000, the legacy last physical port selector, configuration 1 and interface 0 alternate 0 with bulk endpoints 0x81/0x01. It rejects ambiguous devices and validates descriptors before opening, refuses to change an active configuration or detach a driver, claims interface and selects alternate 0, with rollback on failure. CI exercises only a no-discovery context and synthetic descriptor fixtures; actual open/claim/alternate selection has not been exercised. A separate managed ConnectionDrain model waits for all transfer cleanup, stops/joins event pump, then releases interface, closes device and frees context. Failed pump shutdown retains later resources. No production integration, no native device submission, no hardware certification.

### Explicit native USB version probe (experimental, Linux only)

The test project now contains an explicitly invoked physical-device probe, not part of the release DLL. It uses the same port/descriptor checks, a discovery-enabled native context, real libusb submit/cancel, callback-owned cleanup, registry drain and event-thread join. It sends only the read-only `getVersion` command with legacy USB framing. Do not run other clients against the same device concurrently. Compile the shim and invoke manually on Linux with libusb >=1.0.27 and .NET 10:

```sh
cc -std=gnu11 -O2 -shared -fPIC tests/usb-native-abi-shim.c $(pkg-config --cflags --libs libusb-1.0) -o /tmp/libusb-prototype-abi.so
LD_LIBRARY_PATH="/tmp:${LD_LIBRARY_PATH:-}" dotnet run --project tests/UsbAsyncPrototype/UsbAsyncPrototype.csproj -c Release -- --native-probe 1
```

Replace 1 with the actual last physical port number. No configuration change, driver detach, memory access, retry or automatic probe in CI. CI verifies 128 null-device wrapper rejections (does not call libusb_submit_transfer on null), cleanup and prior callback fixtures. A timeout abandons the outer wait, never frees an outstanding transfer; failed drain retains resources until the standalone process exits. Physical submit/cancel and successful device communication are not yet verified; Windows ABI and production integration remain pending.

### Windows x64 native ABI gate

A separate Windows runner builds the C witness with MSYS2 UCRT64 and its installed libusb package (version recorded, not the production NuGet native runtime). The shim exports Cdecl entry points; the managed callback uses Winapi to match libusb LIBUSB_CALL on Windows and the platform default on Linux. The Windows test verifies pointer/structure size, 12 offsets, 1024 native field round trips, 135 frame callbacks, six error terminal statuses and 128 guarded null-device rejections. No device discovery, event context or physical connection is attempted in Windows CI: libusb's NO_DEVICE_DISCOVERY option applies only to Linux. The Windows x64 test is a release gate but does not prove x86/ARM64 Windows ABI, actual WinUSB/libusbK behavior, or hardware performance. No production DLL dependency change.

## Credits
- Big thank you to [jakibaki](https://github.com/jakibaki/sys-netcheat) for a great sysmodule base to learn and work with, as well as being helpful on the ReSwitched Discord!
- Thanks to RTNX on Discord for bringing to my attention a nasty little bug that would very randomly cause RAM poking to go bad and the switch (sometimes) crashing as a result.
- Thanks to Anubis for stress testing!
- Thanks to FishGuy for the initial USB-Botbase implementation.
