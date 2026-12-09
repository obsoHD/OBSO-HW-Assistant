#!/usr/bin/env python3
"""Regenerates catalog/index.json from the theme files in catalog/themes/.

Run it after adding or changing a theme:  python tools/update-catalog.py
It reads each theme's id, name, author, description, category and effect from the file itself and
fills in the SHA-256 and size. Standard library only. Pass --check to verify without writing.
"""
import hashlib
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATALOG = ROOT / "catalog"
THEMES = CATALOG / "themes"


def main() -> int:
    entries = []
    for path in sorted(THEMES.glob("*.json")):
        data = path.read_bytes()
        theme = json.loads(data.decode("utf-8"))
        if path.stem != theme.get("id"):
            print(f"{path.name}: file name must match the theme id '{theme.get('id')}'", file=sys.stderr)
            return 1
        entries.append({
            "id": theme["id"],
            "name": theme["name"],
            "author": theme.get("author", ""),
            "description": theme.get("description", ""),
            "category": theme.get("category", ""),
            "effect": theme["effect"],
            "file": f"themes/{path.name}",
            "sha256": hashlib.sha256(data).hexdigest(),
            "size": len(data),
        })
    text = json.dumps({"schema": 1, "themes": entries}, indent=2, ensure_ascii=False) + "\n"
    index = CATALOG / "index.json"
    if "--check" in sys.argv:
        if not index.exists() or index.read_bytes() != text.encode("utf-8"):
            print("catalog/index.json is out of date. Run tools/update-catalog.py", file=sys.stderr)
            return 1
        return 0
    index.write_text(text, encoding="utf-8", newline="\n")
    print(f"Wrote {index.relative_to(ROOT)} with {len(entries)} themes.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
