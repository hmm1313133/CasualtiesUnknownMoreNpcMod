#!/usr/bin/env python3
"""
CUMoreNpcMod release packager.

Copies the deployed plugin (DLL + Lang/ + skinpacks/) from the BepInEx
plugins directory into a flat-root zip at Release/CUMoreNpcMod_v<ver>.zip.

Usage:
  python scripts/make_release.py                     # auto-detect version
  python scripts/make_release.py --version 0.7.0.0   # explicit version
  python scripts/make_release.py --gamepath "E:/SteamLibrary/steamapps/common/Casualties Unknown"  # override game path
"""

import argparse
import os
import re
import shutil
import sys
import zipfile
from pathlib import Path
from typing import Dict, Optional, Set

# ── Resolve repo root (parent of scripts/) ──
SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
VARS_TARGETS = REPO_ROOT / "vars.targets"
RELEASE_DIR = REPO_ROOT / "Release"
PLUGIN_CS = REPO_ROOT / "CUMoreNpcMod" / "Plugin.cs"
ASSEMBLY_NAME = "CUMoreNpcMod"


def parse_vars_targets(path: Path) -> Dict[str, str]:
    """Extract BaseGamePath, PluginDirName etc. from vars.targets."""
    result = {}
    if not path.exists():
        return result
    text = path.read_text(encoding="utf-8")
    for m in re.finditer(r"<(\w+)>(.*?)</\1>", text):
        result[m.group(1)] = m.group(2).strip()
    return result


def detect_version(plugin_cs: Path) -> Optional[str]:
    """Read ModVersion const from Plugin.cs."""
    if not plugin_cs.exists():
        return None
    text = plugin_cs.read_text(encoding="utf-8-sig")
    m = re.search(r'ModVersion\s*=\s*"([^"]+)"', text)
    return m.group(1) if m else None


def copy_tree_filtered(src: Path, dst: Path, exclude_exts: Optional[Set[str]] = None):
    """Recursively copy src into dst, skipping excluded extensions."""
    if exclude_exts is None:
        exclude_exts = set()
    dst.mkdir(parents=True, exist_ok=True)
    for item in src.iterdir():
        if item.is_dir():
            copy_tree_filtered(item, dst / item.name, exclude_exts)
        else:
            if item.suffix.lower() in exclude_exts:
                continue
            shutil.copy2(item, dst / item.name)


def main():
    parser = argparse.ArgumentParser(description="Package CUMoreNpcMod release zip.")
    parser.add_argument("--version", help="Version string (auto-detected from Plugin.cs if omitted)")
    parser.add_argument("--gamepath", help="Game root path (auto-detected from vars.targets if omitted)")
    args = parser.parse_args()

    # ── Determine version ──
    version = args.version or detect_version(PLUGIN_CS)
    if not version:
        print("ERROR: Could not detect version from Plugin.cs and --version not provided.", file=sys.stderr)
        sys.exit(1)

    # ── Determine game path ──
    vars_data = parse_vars_targets(VARS_TARGETS)
    game_path = args.gamepath or vars_data.get("BaseGamePath")
    if not game_path:
        print("ERROR: Could not determine game path (vars.targets missing or --gamepath not provided).", file=sys.stderr)
        sys.exit(1)

    plugin_dir_name = vars_data.get("PluginDirName", ASSEMBLY_NAME)
    plugin_deploy_dir = Path(game_path) / "BepInEx" / "plugins" / plugin_dir_name
    dll_path = plugin_deploy_dir / f"{ASSEMBLY_NAME}.dll"

    if not dll_path.exists():
        print(f"ERROR: DLL not found at {dll_path}. Build the project first.", file=sys.stderr)
        sys.exit(1)

    print(f"Version:     {version}")
    print(f"Game path:   {game_path}")
    print(f"Plugin dir:  {plugin_deploy_dir}")
    print()

    # ── Staging ──
    staging = RELEASE_DIR / f".staging_v{version}"
    if staging.exists():
        shutil.rmtree(staging)
    staging.mkdir(parents=True)

    exclude_exts = {".pdb", ".xml", ".csv"}

    # DLL at root
    shutil.copy2(dll_path, staging / dll_path.name)
    print(f"  + {dll_path.name}")

    # Lang/
    lang_src = plugin_deploy_dir / "Lang"
    if lang_src.exists():
        copy_tree_filtered(lang_src, staging / "Lang", exclude_exts)
        for f in sorted((staging / "Lang").iterdir()):
            print(f"  + Lang/{f.name}")
    else:
        print("  ! Lang/ not found in deploy dir, skipping")

    # skinpacks/ (only README.txt, not user-downloaded packs)
    skinpacks_src = plugin_deploy_dir / "skinpacks"
    if skinpacks_src.exists():
        staging_skinpacks = staging / "skinpacks"
        staging_skinpacks.mkdir(exist_ok=True)
        readme = skinpacks_src / "README.txt"
        if readme.exists():
            shutil.copy2(readme, staging_skinpacks / readme.name)
            print(f"  + skinpacks/README.txt")
        else:
            print("  ! skinpacks/README.txt not found")
    else:
        print("  ! skinpacks/ dir not found in deploy dir, skipping")

    # ── Zip ──
    zip_path = RELEASE_DIR / f"{ASSEMBLY_NAME}_v{version}.zip"
    if zip_path.exists():
        zip_path.unlink()

    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as zf:
        for root, _dirs, files in os.walk(staging):
            for fn in sorted(files):
                full = Path(root) / fn
                arc = full.relative_to(staging).as_posix()
                zf.write(full, arc)

    shutil.rmtree(staging)

    size_kb = zip_path.stat().st_size / 1024
    print()
    print(f"Created: {zip_path}")
    print(f"Size:    {size_kb:.1f} KB")


if __name__ == "__main__":
    main()
