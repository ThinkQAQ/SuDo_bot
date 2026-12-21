import argparse
import os
import sys

# Ensure project root is on sys.path when invoked directly as `python scripts/import_welcome_to_supabase.py`
_REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if _REPO_ROOT not in sys.path:
    sys.path.insert(0, _REPO_ROOT)

from dotenv import load_dotenv  # noqa: E402
from util.supabase_welcome import (  # noqa: E402
    SupabaseWelcomeClient,
    import_legacy_msg_manage_json_to_supabase,
    import_legacy_welcome_json_to_supabase,
)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Import legacy member_welcome.json (and optional msg_manage_setting.json) into Supabase PostgreSQL."
    )
    parser.add_argument(
        "--file",
        default="json/member_welcome.json",
        help="Path to legacy member_welcome.json (default: json/member_welcome.json)",
    )
    parser.add_argument(
        "--msg-file",
        default=None,
        help="Optional path to legacy msg_manage_setting.json to import into guild_message_log_settings.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate and preview guild IDs to import without sending requests to Supabase.",
    )
    parser.add_argument(
        "--force",
        action="store_true",
        help="Overwrite existing Supabase welcome_guild_settings rows even if already configured.",
    )
    args = parser.parse_args(argv)

    load_dotenv()
    client = SupabaseWelcomeClient()
    if not args.dry_run and not client.is_configured:
        print(
            "Error: SUPABASE_URL and SUPABASE_SERVICE_ROLE_KEY must be set in environment or .env.",
            file=sys.stderr,
        )
        return 1

    try:
        summary = import_legacy_welcome_json_to_supabase(
            json_path=args.file,
            client=client,
            dry_run=args.dry_run,
            force=args.force,
        )
    except Exception as exc:
        print(f"Import failed: {exc}", file=sys.stderr)
        return 1

    mode_label = "DRY-RUN" if args.dry_run else ("FORCE-IMPORT" if args.force else "IMPORT")
    print(f"[{mode_label}] Imported guilds ({len(summary['imported'])}): {', '.join(summary['imported']) or '-'}")
    print(f"[{mode_label}] Skipped guilds  ({len(summary['skipped'])}): {', '.join(summary['skipped']) or '-'}")

    if args.msg_file:
        try:
            msg_summary = import_legacy_msg_manage_json_to_supabase(
                json_path=args.msg_file,
                client=client,
                dry_run=args.dry_run,
                force=args.force,
            )
        except Exception as exc:
            print(f"Message-log import failed: {exc}", file=sys.stderr)
            return 1
        print(
            f"[{mode_label}:MSG-LOG] Imported guilds ({len(msg_summary['imported'])}): "
            f"{', '.join(msg_summary['imported']) or '-'}"
        )
        print(
            f"[{mode_label}:MSG-LOG] Skipped guilds  ({len(msg_summary['skipped'])}): "
            f"{', '.join(msg_summary['skipped']) or '-'}"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
