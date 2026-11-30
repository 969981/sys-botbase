# Phase 7C — ACNH dual package and release gates

Run 46349052432 on 609b4c8: both pinned public ACNHOrders consumers passed baseline, DLL-only and dependency-aligned builds (6/6, output DLL hash matched); screenshot and delegate log smoke passed. Source compatibility is established for these pinned versions; full runtime compatibility remains unproven.

Add ACNH DLL Windows packaging job and separate manifest requiring ImageSharp, retain standard package without ImageSharp. Include ACNH zip in same versioned prerelease and combined bundle, preserving existing assets. Public consumer matrix becomes reusable release gate; all three modes required. Add a narrow old-compiled consumer smoke using original ACNH DLL references and executing the unchanged test IL against the candidate with aligned runtime dependencies; not full bot IL, startup or native USB. No changes in other repositories. Standard and ACNH variants mutually exclusive. Hardware and private consumers remain pending.
