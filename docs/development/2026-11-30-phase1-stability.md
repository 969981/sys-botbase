# USB-Botbase Enhanced — Phase 1 / 2026-11-30

Baseline: 54a4bbdd3d1aeb39e6b3cfa278320d051ae7abfd (first dual-build prerelease).
Scope: firmware robustness; legacy successful TCP HEX/newline and USB binary/length framing, public DLL API and default transfer configuration remain unchanged.

## Changes
- P0: bounded config line, case-insensitive wifi, default USB, CRLF supported.
- P0: checked read ranges/aggregate size, malloc failure, no full USB-only allocation for Wi-Fi, cleanup; failed reads emit empty legacy-format response (USB zero length rather than silence). Wi-Fi partial streamed failure still terminates the existing frame.
- P0: validate pointerPeekMulti grammar, 40-chain original capacity, signed offsets and numeric parse; reject failed traversal instead of reading at a derived invalid address.
- P0: per-client bounded TCP line assembly, fragmented/coalesced lines, input allocation and disconnect cleanup. Commands retain per-client order; pipelined commands may execute within the same poll iteration rather than one per poll. TCP max command remains 22,015 bytes before LF.
- P0: USB header and payload length validation, heap allocation rather than variable stack allocation. Legacy length includes two CRLF bytes even if host omits them; accept both forms. New 1 MiB USB command ceiling and 4096-token parser ceiling guard resource exhaustion. Malformed/short frames reset USB transport; physical reconnection behavior must be tested.
- P1: clear debug handles on close, bind metadata and pointer traversal to a specific PID, recheck process after freeze wait and refresh heap, free superseded queued touch/key/click resources, fix zero-argument parser leak and NIFM success cleanup.
- No persistent debug handle or game memory cache introduced. Separate metadata/read requests can still race a game transition; full operation PID ownership, all remaining allocations and long-duration leak testing remain follow-up work.

## Large read evidence
- SysBot.NET commit 0dc986e2132428b1f0d217ca70200ad71e080fe3 (2021-01-28) added delays to avoid connection overload, changed 468 to 448 for alignment; this is client policy, not a kernel limit.
- Atmosphere Mesosphere kern_svc_debug.cpp ReadDebugProcessMemory validates nonzero size and address overflow, then KDebugBase::ReadMemory traverses memory regions. No 448-byte limit in those implementations.
- Current firmware peekInfinite splits internally at MAX_LINE_LENGTH=22016 and Wi-Fi encodes as HEX; firmware heap is 0x480000. Large reads require transport, mapped-range, timing and memory-pressure verification.
- Keep DLL defaults unchanged in this phase; test read-only 4/8/16/32/64/128 KiB on original and new firmware before making a new default. Do not change write chunk sizes implicitly.
- PointerPeek is current single-chain DLL API; pointerPeekMulti is firmware wire command; PointerPeekMultiAsync is a proposed opt-in DLL API, not implemented in this phase.

## Validation
CI compile/package/release requested; hardware USB framing, TCP fragmentation/ordering, malformed inputs, process transitions, freeze behavior and 8/24h stress are not certified by CI compilation alone. No claimed speedup or long-running leak-free guarantee.
