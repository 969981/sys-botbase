# Phase 5 CI correction

Run 46347290465: firmware, DLL, API baseline and upstream common contract passed; protocol harness failed compilation with CS0104 (System.Text.Decoder vs SysBot.Base.Decoder). Qualify the legacy benchmark decoder explicitly. No shipping source changes; publication remains gated. Hardware validation still outstanding.
