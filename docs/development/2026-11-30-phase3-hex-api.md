# Phase 3A — legacy HEX encoding and DLL baseline gate — 2026-11-30

Phase 2 f57e695 CI 46345577300: all 5 jobs passed. Local TCP loopback data and command counts validated; legacy 32 KiB 74 commands 4843.986 ms, opt-in 32 KiB 1 command 0.732 ms, 1 MiB 1 command 13.402 ms. Host simulation only; no hardware throughput claim.

Changes:
- Replace per-byte printf in the firmware read paths (peek, peekInfinite, peekMulti through shared sendReadData) with bounded 2048-byte input / 4096-byte HEX output stack buffer, uppercase lookup and fwrite. Preserve exactly the legacy HEX bytes and single LF on success; USB path unchanged. Failed output stops the current read and frees its resources. Socket write-failure recovery remains a separate test item.
- Compile and run the actual shared encoder on host under sanitizers, check exact output and terminator for 13 sizes up to 1 MiB, all byte values; report non-sanitized host encoding timing separately. No device results.
- Pin the first dual-build release 54a4bbd as the public DLL reflection baseline. Check assembly identity, target framework, exported types, public members, parameter names/defaults and enum constants. Additive API allowed, removals or changed surface fail publish. This is a reflection regression gate, not complete ABI certification or upstream consumer testing.
- Original kwsch/SysBot.NET master 844c1f31face95bc8e1cfec9c9b7cbd9f7a62895 currently references NLog 6.1.4 and LibUsbDotNet 3.0.224, unlike our 5.4.0 / 2.2.75. Do not blindly upgrade or claim drop-in equivalence across versions. Upstream consumer cross-build and actual binary substitution remain separate tasks.
- Defaults 448/64/256 unchanged; no protocol negotiation, no new pointer API. Hardware tests remain outstanding.
