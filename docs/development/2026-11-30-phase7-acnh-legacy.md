# Phase 7A — ACNH Legacy variant

Phase 6B run 46348127785 passed seven jobs, including sync fragmented read and short-frame recovery. Consumer run 46348127783 confirmed both original builds pass and both replacement modes fail CS0246 RegionScreenshotComparer.

Add opt-in AcnhLegacy=true build using screenshot compatibility implementation from SysBot.Platform acnh-rc4. Standard build excludes it and has no ImageSharp dependency. ACNH diagnostic workflow builds this variant and runs screenshot smoke tests before three-mode consumer comparison. ImageSharp 2.1.12 matches the pinned consumers; dependency upgrades are separate. No consumer source changes, no release claim for this variant yet. Further missing API/ABI or dependency mismatches may emerge. Hardware and allocation benchmarking outstanding.
