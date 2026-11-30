"""Generate or verify a portable SysBot.Base build inventory."""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath

MANIFEST = "DLL-MANIFEST.json"
REQUIRED_PACKAGES = {"nlog", "libusbdotnet"}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def inventory(root, acnh=False):
    required_packages = REQUIRED_PACKAGES | ({"sixlabors.imagesharp"} if acnh else set())
    files = {}
    for path in sorted(root.rglob("*")):
        if not path.is_file():
            continue
        name = path.relative_to(root).as_posix()
        if name == MANIFEST:
            continue
        files[name] = {
            "size": path.stat().st_size,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
        }
    for name in ("SysBot.Base.dll", "SysBot.Base.deps.json", "SDK-VERSION.txt"):
        require(name in files and files[name]["size"] > 0, f"Missing or empty: {name}")
    sdk = (root / "SDK-VERSION.txt").read_text(encoding="utf-8-sig").strip()
    require(sdk.startswith("10."), f"Unexpected SDK: {sdk}")
    deps = json.loads((root / "SysBot.Base.deps.json").read_text(encoding="utf-8-sig"))
    target_name = deps["runtimeTarget"]["name"]
    require(target_name.startswith(".NETCoreApp,Version=v10.0"), f"Unexpected target: {target_name}")
    target = deps["targets"][target_name]
    packages = {}
    direct = set()
    for library, entry in sorted(target.items()):
        package = library.split("/", 1)[0].lower()
        runtime = []
        for kind in ("runtime", "native", "resources", "runtimeTargets"):
            for asset, metadata in sorted(entry.get(kind, {}).items()):
                p = PurePosixPath(asset)
                if p.name == "_._":
                    continue
                if kind == "resources":
                    candidates = [f"{metadata.get('locale', p.parent.name)}/{p.name}", asset]
                elif kind == "runtimeTargets":
                    # Portable builds retain RID-specific assets under runtimes/.
                    candidates = [asset]
                else:
                    candidates = [p.name, asset]
                found = next((n for n in candidates if n in files and files[n]["size"] > 0), None)
                require(found is not None, f"Missing {kind} asset from {library}: {asset}")
                runtime.append({"kind": kind, "asset": asset, "file": found})
        if package in required_packages:
            require(any(a["kind"] == "runtime" and a["file"].lower().endswith(".dll") for a in runtime),
                    f"No managed runtime DLL found for {library}")
            direct.add(package)
        packages[library] = runtime
    require(direct == required_packages, f"Missing dependency packages: {required_packages - direct}")
    require(acnh == any(k.lower().startswith("sixlabors.imagesharp/") for k in packages), "Unexpected ImageSharp variant dependency")
    return {"sdk": sdk, "target": target_name, "packages": packages, "files": files}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("generate", "verify"))
    parser.add_argument("directory", type=Path)
    parser.add_argument('--acnh', action='store_true')
    args = parser.parse_args()
    result = inventory(args.directory, args.acnh)
    manifest = args.directory / MANIFEST
    if args.mode == "generate":
        manifest.write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    else:
        require(manifest.is_file(), "Missing DLL manifest")
        require(json.loads(manifest.read_text(encoding="utf-8")) == result,
                "DLL dependency manifest or file checksum mismatch")
    for package, assets in result["packages"].items():
        print(f"{package}: " + ", ".join(a["file"] for a in assets))
    print(f"Verified {len(result['files'])} files; SDK {result['sdk']}; {result['target']}")


if __name__ == "__main__":
    main()
