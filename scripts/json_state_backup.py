import argparse
import json
import os
import sys
from typing import List, Optional

REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if REPO_ROOT not in sys.path:
    sys.path.insert(0, REPO_ROOT)

from util.json_state import (  # noqa: E402
    JSON_STATE_INVENTORY,
    ensure_json_templates,
    export_json_state_bundle,
    restore_json_state_bundle,
    validate_json_value_for_spec,
)


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(
        description="Inventory, initialize, back up, verify, and restore SuDo_bot local json/ state files."
    )
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("inventory", help="List all json/ files, owning Cogs, and persistence modes.")

    p_init = sub.add_parser("init", help="Create any missing startup JSON files from json/templates.")
    p_init.add_argument("--dir", default="json", help="Target json directory (default: json)")
    p_init.add_argument("--templates", default="json/templates", help="Templates directory (default: json/templates)")

    p_backup = sub.add_parser("backup", help="Export mutable local json/ state files to a checksummed backup bundle.")
    p_backup.add_argument("--dir", default="json", help="Source json directory (default: json)")
    p_backup.add_argument("--output", required=True, help="Output backup bundle JSON path")

    p_restore = sub.add_parser("restore", help="Validate and restore a JSON state backup bundle.")
    p_restore.add_argument("--input", required=True, help="Input backup bundle JSON path")
    p_restore.add_argument("--dir", default="json", help="Target json directory (default: json)")
    p_restore.add_argument("--templates", default="json/templates", help="Templates directory (default: json/templates)")
    p_restore.add_argument("--dry-run", action="store_true", help="Validate bundle without modifying target files")

    p_verify = sub.add_parser("verify", help="Verify all required startup JSON files exist and match root schema types.")
    p_verify.add_argument("--dir", default="json", help="Target json directory (default: json)")

    args = parser.parse_args(argv)

    if args.command == "inventory":
        for spec in JSON_STATE_INVENTORY:
            state_flag = "mutable-state" if spec.mutable_user_state else "static-template"
            print(f"{spec.filename:26s} | {spec.persistence_mode:25s} | {state_flag:15s} | {spec.owner_module}")
        return 0

    if args.command == "init":
        created = ensure_json_templates(json_dir=args.dir, templates_dir=args.templates)
        print(f"[INIT] Created ({len(created)}): {', '.join(created) if created else '-'}")
        return 0

    if args.command == "backup":
        bundle = export_json_state_bundle(json_dir=args.dir)
        out_parent = os.path.dirname(os.path.abspath(args.output))
        if out_parent:
            os.makedirs(out_parent, exist_ok=True)
        with open(args.output, "w", encoding="utf-8") as f:
            json.dump(bundle, f, indent=2, ensure_ascii=False)
            f.write("\n")
        names = sorted(bundle["files"].keys())
        print(f"[BACKUP] Exported ({len(names)}): {', '.join(names) if names else '-'}")
        return 0

    if args.command == "restore":
        with open(args.input, "r", encoding="utf-8") as f:
            bundle = json.load(f)
        restored = restore_json_state_bundle(
            bundle=bundle,
            json_dir=args.dir,
            templates_dir=args.templates,
            dry_run=args.dry_run,
        )
        prefix = "[DRY-RUN]" if args.dry_run else "[RESTORE]"
        print(f"{prefix} Restored ({len(restored)}): {', '.join(restored) if restored else '-'}")
        return 0

    if args.command == "verify":
        for spec in JSON_STATE_INVENTORY:
            path = os.path.join(args.dir, spec.filename)
            if not os.path.exists(path):
                print(f"[ERROR] Missing required JSON file: {path}", file=sys.stderr)
                return 1
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
            validate_json_value_for_spec(spec, data)
        print(f"[VERIFY] All {len(JSON_STATE_INVENTORY)} JSON files in '{args.dir}' are valid.")
        return 0

    return 1


if __name__ == "__main__":
    raise SystemExit(main())
