"""Build public consumer in three isolated temporary copies. Never push consumer changes."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

source, candidate, report = [Path(x).resolve() for x in sys.argv[1:]]
report.mkdir(parents=True, exist_ok=True)

def sha(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()

def align(project):
    tree = ET.parse(project)
    root = tree.getroot()
    versions = {"NLog": "6.1.4", "LibUsbDotNet": "3.0.224"}
    for node in root.iter("PackageReference"):
        name = node.get("Include")
        if name in versions:
            node.set("Version", versions.pop(name))
    if versions:
        group = ET.SubElement(root, "ItemGroup")
        for name, version in versions.items():
            ET.SubElement(group, "PackageReference", Include=name, Version=version)
    tree.write(project, encoding="utf-8", xml_declaration=True)

rows = []
with tempfile.TemporaryDirectory(prefix="consumer-compat-") as temp:
    for mode in ("baseline", "dll-only", "dependency-aligned"):
        root = Path(temp) / mode
        shutil.copytree(source, root, ignore=shutil.ignore_patterns(".git", "bin", "obj"))
        project = root / "SysBot.ACNHOrders.csproj"
        dll = root / "deps/SysBot.Base.dll"
        original_hash = sha(dll)
        if mode != "baseline":
            shutil.copy2(candidate, dll)
        if mode == "dependency-aligned":
            align(project)
        output = root / "build-output"
        # Place output outside the SDK project's implicit compile glob.
        output = Path(temp) / (mode + "-out")
        log = report / (mode + ".log")
        with log.open("w", encoding="utf-8") as f:
            result = subprocess.run(
                ["dotnet", "build", str(project), "-c", "Release", "-o", str(output),
                 "-p:CopyLocalLockFileAssemblies=true"],
                stdout=f, stderr=subprocess.STDOUT, check=False,
            )
        resolved = output / "SysBot.Base.dll"
        copied = resolved.is_file() and sha(resolved) == sha(dll)
        rows.append({
            "mode": mode,
            "exit_code": result.returncode,
            "expected_dll_sha256": sha(dll),
            "original_dll_sha256": original_hash,
            "output_dll_hash_matches": copied,
            "build_passed": result.returncode == 0 and copied,
            "runtime_dependencies_present": {
                n: (output / n).is_file() for n in ("NLog.dll", "LibUsbDotNet.dll")
            },
        })
        print(f"{mode}: exit={result.returncode}, expected DLL copied={copied}", flush=True)
        if result.returncode:
            # Public source only. Limit displayed compiler output; full logs stay in artifact.
            errors = [line for line in log.read_text(errors="replace").splitlines()
                      if "error " in line.lower() or "error:" in line.lower()]
            for line in errors[:25]:
                print(line)
data = {
    "repository": os.getenv("CONSUMER_REPOSITORY"),
    "commit": os.getenv("CONSUMER_REF"),
    "candidate_sha256": sha(candidate),
    "scope": "source compilation and output DLL hash only; no device, bot startup or unchanged IL test",
    "results": rows,
}
(report / "consumer-build.json").write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
# Diagnostic workflow independent of release. DLL-only failures are evidence;
# baseline and dependency-aligned must pass for this job to succeed.
if not rows[0]["build_passed"] or not rows[2]["build_passed"]:
    raise SystemExit("Baseline or dependency-aligned consumer build did not pass")
