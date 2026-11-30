# Phase 6A — public consumer source-build comparison — 2026-11-30

Previous Phase 5 run 46347290465 passed firmware/DLL/API/upstream shared-contract jobs; the benchmark harness failed CS0104 because two Decoder types were imported. 8536d82 qualifies the original decoder without changing shipping code.

Add a separate diagnostic workflow for two pinned public ACNHOrders source trees. Each runs baseline build, DLL-only replacement, then replacement with NLog 6.1.4 and LibUsbDotNet 3.0.224 aligned in a temporary project copy. Record exit codes, logs and exact candidate DLL SHA256 in the output directory. No consumer repository writes. DLL-only build failure is recorded, not hidden; baseline or dependency-aligned failure fails the diagnostic job. This is not a new release gate yet: establish baseline feasibility first. No private repository content or credentials in the public workflow. Native USB, unchanged full consumer IL and actual application behavior remain separate acceptance items.

ACNHOrders currently pins NLog 4.7.6 and references a checked-in SysBot.Base DLL. Matching assembly/API alone cannot ensure its old runtime dependency graph works with the upgraded library. Dependency alignment is a separate test, not a claim that untouched original applications already work.
