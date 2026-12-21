from dataclasses import dataclass
from datetime import datetime, timezone
import hashlib
import json
import os
import tempfile
from typing import Any, Dict, List


@dataclass(frozen=True)
class JsonStateFileSpec:
    filename: str
    owner_module: str
    root_type: str  # "dict" | "list" | "dict_or_list"
    persistence_mode: str  # "local-json" | "supabase-with-local-cache" | "static-template"
    mutable_user_state: bool
    description: str


JSON_STATE_INVENTORY: List[JsonStateFileSpec] = [
    JsonStateFileSpec(
        filename="bank.json",
        owner_module="cogs/property.py, util/bank_sys.py",
        root_type="dict",
        persistence_mode="local-json",
        mutable_user_state=True,
        description="銀行與錢包餘額、商店背包資料（仍寫入本機 JSON，正式切換需持久化卷或備份還原）。",
    ),
    JsonStateFileSpec(
        filename="item.json",
        owner_module="cogs/image.py",
        root_type="dict",
        persistence_mode="static-template",
        mutable_user_state=False,
        description="靜態圖片素材路徑對照範本（啟動時唯讀載入 ./img/gura_a.jpg）。",
    ),
    JsonStateFileSpec(
        filename="member_welcome.json",
        owner_module="cogs/member.py, cogs/portal_sync.py, util/welcome_store.py",
        root_type="dict",
        persistence_mode="supabase-with-local-cache",
        mutable_user_state=True,
        description="歡迎訊息與離開通知頻道設定（已由 Supabase PostgreSQL 持久化，本機檔案作為執行期快取）。",
    ),
    JsonStateFileSpec(
        filename="msg_manage_setting.json",
        owner_module="cogs/msg_manage.py, cogs/portal_sync.py, util/msg_manage_store.py",
        root_type="dict",
        persistence_mode="supabase-with-local-cache",
        mutable_user_state=True,
        description="訊息編輯／刪除紀錄頻道與排除清單設定（已由 Supabase PostgreSQL 持久化，本機檔案作為執行期快取）。",
    ),
    JsonStateFileSpec(
        filename="reminder.json",
        owner_module="cogs/reminder.py",
        root_type="dict_or_list",
        persistence_mode="local-json",
        mutable_user_state=True,
        description="待觸發提醒佇列（仍寫入本機 JSON）。",
    ),
    JsonStateFileSpec(
        filename="role_msg.json",
        owner_module="cogs/role.py",
        root_type="dict",
        persistence_mode="local-json",
        mutable_user_state=True,
        description="反應身分組綁定訊息與表情對照設定（仍寫入本機 JSON）。",
    ),
    JsonStateFileSpec(
        filename="setting.json",
        owner_module="cogs/error_handle.py",
        root_type="dict",
        persistence_mode="local-json",
        mutable_user_state=True,
        description="擁有者 Debug 錯誤通知伺服器與頻道設定（仍寫入本機 JSON）。",
    ),
]

SPEC_BY_FILENAME: Dict[str, JsonStateFileSpec] = {spec.filename: spec for spec in JSON_STATE_INVENTORY}


def _default_template_value(spec: JsonStateFileSpec) -> Any:
    if spec.filename == "item.json":
        return {"A": "./img/gura_a.jpg"}
    if spec.filename == "reminder.json":
        return []
    return {}


def validate_json_value_for_spec(spec: JsonStateFileSpec, value: Any) -> None:
    if spec.root_type == "dict" and not isinstance(value, dict):
        raise ValueError(f"{spec.filename} root must be a JSON object (dict), got {type(value).__name__}")
    if spec.root_type == "list" and not isinstance(value, list):
        raise ValueError(f"{spec.filename} root must be a JSON array (list), got {type(value).__name__}")
    if spec.root_type == "dict_or_list" and not isinstance(value, (dict, list)):
        raise ValueError(f"{spec.filename} root must be a JSON object or array, got {type(value).__name__}")


def _write_json_atomic(target_path: str, payload: Any) -> None:
    parent = os.path.dirname(os.path.abspath(target_path))
    if parent:
        os.makedirs(parent, exist_ok=True)
    fd, tmp_path = tempfile.mkstemp(prefix=".json_state_", suffix=".tmp", dir=parent or ".")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(payload, f, indent=4, ensure_ascii=False)
            f.write("\n")
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp_path, target_path)
    except Exception:
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass
        raise


def ensure_json_templates(json_dir: str = "json", templates_dir: str = "json/templates") -> List[str]:
    """
    Ensures every startup JSON file required by SuDo_bot Cogs exists in `json_dir`.
    Copies from `templates_dir` (or canonical empty template) ONLY when a target file is missing,
    never overwriting existing runtime or volume-mounted user state.
    """
    os.makedirs(json_dir, exist_ok=True)
    created: List[str] = []

    for spec in JSON_STATE_INVENTORY:
        target_path = os.path.join(json_dir, spec.filename)
        if os.path.exists(target_path) and os.path.getsize(target_path) > 0:
            continue

        template_path = os.path.join(templates_dir, spec.filename)
        if os.path.exists(template_path):
            with open(template_path, "r", encoding="utf-8") as tf:
                payload = json.load(tf)
        else:
            payload = _default_template_value(spec)

        validate_json_value_for_spec(spec, payload)
        _write_json_atomic(target_path, payload)
        created.append(spec.filename)

    return created


def export_json_state_bundle(json_dir: str = "json", include_static: bool = False) -> Dict[str, Any]:
    """
    Exports mutable local JSON state files from `json_dir` into a checksummed, schema-validated bundle
    suitable for pre-deploy backup and post-redeploy / rollback restoration.
    """
    files_bundle: Dict[str, Dict[str, Any]] = {}
    for spec in JSON_STATE_INVENTORY:
        if not include_static and not spec.mutable_user_state:
            continue

        src_path = os.path.join(json_dir, spec.filename)
        if not os.path.exists(src_path):
            continue

        with open(src_path, "r", encoding="utf-8") as f:
            raw_text = f.read()
        parsed = json.loads(raw_text) if raw_text.strip() else _default_template_value(spec)
        validate_json_value_for_spec(spec, parsed)

        canonical_bytes = json.dumps(parsed, sort_keys=True, ensure_ascii=False).encode("utf-8")
        sha256_hex = hashlib.sha256(canonical_bytes).hexdigest()
        files_bundle[spec.filename] = {
            "sha256": sha256_hex,
            "persistence_mode": spec.persistence_mode,
            "data": parsed,
        }

    return {
        "schema_version": 1,
        "exported_at_utc": datetime.now(timezone.utc).isoformat(),
        "files": files_bundle,
    }


def restore_json_state_bundle(
    bundle: Dict[str, Any],
    json_dir: str = "json",
    templates_dir: str = "json/templates",
    dry_run: bool = False,
) -> List[str]:
    """
    Validates checksums & root JSON schemas of a backup bundle and atomically restores each file into `json_dir`.
    Also ensures any remaining startup template files (such as `item.json`) are present.
    """
    if not isinstance(bundle, dict) or bundle.get("schema_version") != 1 or not isinstance(bundle.get("files"), dict):
        raise ValueError("Invalid JSON state backup bundle format or unsupported schema_version")

    validated_entries: List[tuple[JsonStateFileSpec, Any]] = []
    for filename, entry in bundle["files"].items():
        spec = SPEC_BY_FILENAME.get(filename)
        if spec is None:
            raise ValueError(f"Unknown JSON state filename in bundle: {filename}")
        if not isinstance(entry, dict) or "data" not in entry:
            raise ValueError(f"Malformed bundle entry for {filename}")

        data = entry["data"]
        validate_json_value_for_spec(spec, data)

        expected_sha = entry.get("sha256")
        if expected_sha:
            canonical_bytes = json.dumps(data, sort_keys=True, ensure_ascii=False).encode("utf-8")
            actual_sha = hashlib.sha256(canonical_bytes).hexdigest()
            if actual_sha != expected_sha:
                raise ValueError(f"Checksum mismatch for {filename}: expected {expected_sha}, got {actual_sha}")

        validated_entries.append((spec, data))

    if dry_run:
        return [spec.filename for spec, _ in validated_entries]

    ensure_json_templates(json_dir=json_dir, templates_dir=templates_dir)
    restored: List[str] = []
    for spec, data in validated_entries:
        target_path = os.path.join(json_dir, spec.filename)
        _write_json_atomic(target_path, data)
        restored.append(spec.filename)

    return restored
