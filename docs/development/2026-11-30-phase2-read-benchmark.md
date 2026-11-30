# USB-Botbase Enhanced — Phase 2A/2B — 2026-11-30

Baseline: Phase 1 commit 512daebb3764fd25965e64243f988e55c70d482d; its build and release all 4 jobs / 7 assets passed.

## Changes
- Add independent host protocol test job as a prerequisite to bundle/publish. Actual firmware line/USB validation helpers are shared with the host tests; C argument parser is linked and tested under ASan/UBSan. Hardware transport is not emulated.
- Add opt-in concrete SwitchSocketAsync.ReadTransferSizeOverride (1..1 MiB) and ReadInterChunkDelayMilliseconds (>=0). Null preserves original chunk and pacing, including final delay. No legacy interface change; synchronous TCP and USB paths are unchanged. Existing write policy (including 4 KiB cap) is unchanged; read override never modifies MaximumTransferSize.
- Mock TCP runs actual DLL code, verifies contents, offsets, command counts, multi ordering, write isolation, short LF recovery and incomplete frame timeout. Benchmark 448-byte baseline and candidate 4/8/16/32/64/128/256 KiB and 1 MiB. These measurements are loopback only.
- Keep default 448 / 64 / 256 and no new negotiation or wire commands. Opt-in settings require prior hardware qualification.

## Remaining
Phase 1C upstream DLL and consumer cross-build/binary substitution, real Switch USB/Wi-Fi matrix, actual TCP/USB device framing and process transition stress, and firmware read-size limits under memory pressure. No hardware runner is available in this CI; do not treat local mock latency as console throughput. No new default, no PointerPeekMultiAsync yet.
