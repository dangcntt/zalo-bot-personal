import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path.cwd().resolve()
GEMINI_MODELS = [
    "gemini-3.6-flash",
    "gemini-3.5-flash",
    "gemini-3.5-flash-lite",
    "gemini-2.5-flash",
]
FORBIDDEN_PREFIXES = (
    ".git/",
    ".github/",
    "scripts/ai_coder.py",
    "appsettings",
    ".env",
    "dockerfile",
    ".gitignore",
)
SECRET_PATTERNS = [
    re.compile(r"AIza[0-9A-Za-z_\-]{20,}"),
    re.compile(r"AQ\.Ab[0-9A-Za-z_\-]{15,}"),
    re.compile(r"sk-or-v1-[0-9a-fA-F]{16,}"),
    re.compile(r"ghp_[0-9A-Za-z]{20,}"),
    re.compile(r"github_pat_[0-9A-Za-z_]{20,}"),
    re.compile(r"mongodb\+srv://[^\s\"']+"),
    re.compile(r"\b\d{12,}:[A-Za-z0-9]{25,}\b"),
]


def run_cmd(args: list[str]) -> tuple[int, str]:
    proc = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    out = (proc.stdout or "") + ("\n" + proc.stderr if proc.stderr else "")
    return proc.returncode, out.strip()


def call_gemini_json(api_key: str, system_text: str, user_text: str) -> tuple[dict, str]:
    payload = {
        "system_instruction": {"parts": [{"text": system_text}]},
        "contents": [{"role": "user", "parts": [{"text": user_text}]}],
        "generationConfig": {
            "temperature": 0.2,
            "maxOutputTokens": 8192,
            "responseMimeType": "application/json",
        },
    }
    raw_bytes = json.dumps(payload).encode("utf-8")
    last_err = "Unknown error"

    for model in GEMINI_MODELS:
        url = f"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent"
        req = urllib.request.Request(
            url,
            data=raw_bytes,
            method="POST",
            headers={"Content-Type": "application/json", "x-goog-api-key": api_key},
        )
        try:
            with urllib.request.urlopen(req, timeout=90) as resp:
                body = resp.read().decode("utf-8", errors="replace")
            data = json.loads(body)
            parts = data["candidates"][0]["content"]["parts"]
            text = "".join(p.get("text", "") for p in parts).strip()
            text = re.sub(r"^```(?:json)?\s*|\s*```$", "", text, flags=re.IGNORECASE | re.DOTALL).strip()
            return json.loads(text), model
        except urllib.error.HTTPError as he:
            err_body = he.read().decode("utf-8", errors="replace")[:300]
            last_err = f"{model} HTTP {he.code}: {err_body}"
            continue
        except Exception as ex:
            last_err = f"{model}: {ex}"
            continue

    raise RuntimeError(f"All Gemini models failed: {last_err}")


def is_safe_rel_path(rel_path: str) -> tuple[bool, Path | None, str]:
    clean = (rel_path or "").replace("\\", "/").strip().lstrip("./")
    if not clean or clean.startswith("/") or ".." in clean.split("/"):
        return False, None, f"Duong dan khong hop le: {rel_path}"

    lower = clean.lower()
    if any(lower.startswith(p) for p in FORBIDDEN_PREFIXES):
        return False, None, f"Khong duoc phep sua file nhay cam: {clean}"

    target = (ROOT / clean).resolve()
    try:
        target.relative_to(ROOT)
    except ValueError:
        return False, None, f"Path thoat khoi repo: {clean}"

    return True, target, clean


def apply_edits(edits: list[dict]) -> list[str]:
    changed: list[str] = []
    for item in edits:
        rel = item.get("path", "")
        action = (item.get("action") or "replace").lower().strip()
        ok, full_path, clean = is_safe_rel_path(rel)
        if not ok or full_path is None:
            raise ValueError(clean)

        if action == "write":
            full_path.parent.mkdir(parents=True, exist_ok=True)
            full_path.write_text(item.get("content", ""), encoding="utf-8")
        elif action == "replace":
            if not full_path.exists():
                raise ValueError(f"File khong ton tai de replace: {clean}")
            old_text = full_path.read_text(encoding="utf-8", errors="replace")
            target_str = item.get("target", "")
            new_str = item.get("content", "")
            if not target_str or target_str not in old_text:
                raise ValueError(f"Khong tim thay doan target trong {clean}")
            full_path.write_text(old_text.replace(target_str, new_str, 1), encoding="utf-8")
        else:
            raise ValueError(f"Action khong ho tro ({action}) tai {clean}")

        if clean not in changed:
            changed.append(clean)
    return changed


def get_repo_files() -> list[str]:
    rc, out = run_cmd(["git", "ls-files"])
    if rc != 0:
        return []
    files = []
    for line in out.splitlines():
        p = line.strip()
        lower = p.lower()
        if not p or any(lower.startswith(fp) for fp in FORBIDDEN_PREFIXES):
            continue
        if lower.endswith((".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".woff2")):
            continue
        files.append(p)
    return files


def scan_diff_for_secrets() -> str | None:
    _, diff = run_cmd(["git", "diff"])
    for pat in SECRET_PATTERNS:
        m = pat.search(diff)
        if m:
            return f"Phat hien chuoi nhay cam trong git diff ({m.group(0)[:12]}...)"
    return None


def create_or_get_pr(repo: str, token: str, branch: str, job_code: str, summary: str, prompt: str) -> tuple[int | None, str]:
    owner = repo.split("/")[0]
    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "ZaloBot-AICoder",
        "Content-Type": "application/json",
    }

    list_url = f"https://api.github.com/repos/{repo}/pulls?state=open&head={urllib.parse.quote(f'{owner}:{branch}')}"
    req = urllib.request.Request(list_url, headers=headers, method="GET")
    with urllib.request.urlopen(req, timeout=20) as resp:
        existing = json.loads(resp.read().decode("utf-8"))
    if existing:
        pr = existing[0]
        return pr.get("number"), pr.get("html_url", "")

    pr_payload = {
        "title": f"feat({job_code}): {prompt[:72]}",
        "head": branch,
        "base": "main",
        "body": f"## AI Dev Job `{job_code}`\n\n**Yêu cầu:** {prompt}\n\n**Tóm tắt thay đổi:** {summary}\n\n> Build `dotnet build -c Release` & quét bảo mật đã PASS. Chờ chủ sở hữu duyệt `/duyet {job_code}` trên Zalo.",
    }
    create_req = urllib.request.Request(
        f"https://api.github.com/repos/{repo}/pulls",
        data=json.dumps(pr_payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )
    with urllib.request.urlopen(create_req, timeout=25) as resp:
        created = json.loads(resp.read().decode("utf-8"))
    return created.get("number"), created.get("html_url", "")


def send_callback(callback_url: str, secret: str, payload: dict) -> None:
    if not callback_url:
        return
    if not secret:
        print("Warning: DEV_CALLBACK_SECRET is empty; skipping signed callback.")
        return

    req = urllib.request.Request(
        callback_url,
        data=json.dumps(payload).encode("utf-8"),
        method="POST",
        headers={
            "Content-Type": "application/json",
            "X-Dev-Callback-Secret": secret,
            "User-Agent": "ZaloBot-AICoder",
        },
    )
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            print(f"Callback HTTP {resp.status}")
    except Exception as ex:
        print(f"Callback error: {ex}")


def main() -> int:
    job_code = os.environ.get("JOB_CODE", "D000").strip()
    branch_name = os.environ.get("BRANCH_NAME", "").strip()
    mode = os.environ.get("MODE", "code").strip()
    task_prompt = os.environ.get("TASK_PROMPT", "").strip()
    callback_url = os.environ.get("CALLBACK_URL", "").strip()
    api_key = os.environ.get("GEMINI_API_KEY", "").strip()
    gh_token = os.environ.get("GITHUB_TOKEN", "").strip()
    cb_secret = os.environ.get("DEV_CALLBACK_SECRET", "").strip()
    repo = os.environ.get("GITHUB_REPOSITORY", "").strip()

    cb_payload = {
        "jobCode": job_code,
        "ok": False,
        "branchName": branch_name,
        "compareUrl": f"https://github.com/{repo}/compare/main...{branch_name}" if repo and branch_name else "",
    }

    try:
        if not api_key:
            raise RuntimeError("Thieu secret GEMINI_API_KEY trong GitHub Repository Secrets.")
        if not task_prompt or not branch_name:
            raise RuntimeError("Thieu TASK_PROMPT hoac BRANCH_NAME.")

        files = get_repo_files()
        sys_plan = (
            "Ban la Senior .NET 9 & Vue/HTML Full-Stack Architect. Nhiem vu: chon ra cac file can doc de thuc hien yeu cau. "
            'Tra ve JSON duy nhat: {"files_to_read": ["path1", ...], "plan": "mo ta ngan"}. Toi da 8 file.'
        )
        user_plan = f"CHẾ ĐỘ: {mode}\nYÊU CẦU:\n{task_prompt}\n\nDANH SÁCH FILE TRONG REPO:\n" + "\n".join(files)
        plan_res, used_model = call_gemini_json(api_key, sys_plan, user_plan)
        to_read = (plan_res.get("files_to_read") or [])[:8]

        file_blobs = []
        for rel in to_read:
            ok, fp, clean = is_safe_rel_path(rel)
            if ok and fp is not None and fp.exists():
                content = fp.read_text(encoding="utf-8", errors="replace")[:120_000]
                file_blobs.append(f"=== FILE: {clean} ===\n{content}")

        sys_code = (
            "Ban la Senior .NET 9 C# va Frontend Engineer. Chi sua cac file can thiet, giu nguyen kien truc du an, "
            "1 class 1 file, khong chen bat ky API key/token nao. "
            'Tra ve JSON nghiem ngat: {"summary": "tom tat tieng Viet 1-2 cau", '
            '"edits": [{"path": "relative/path", "action": "replace"|"write", "target": "chuoi cu chinh xac neu replace", "content": "noi dung moi"}]}.'
        )
        user_code = (
            f"YÊU CẦU ({mode}):\n{task_prompt}\n\n"
            f"KẾ HOẠCH DỰ KIẾN: {plan_res.get('plan', '')}\n\n"
            + ("\n\n".join(file_blobs) if file_blobs else "(Chua doc file nao)")
        )

        edit_res, used_model = call_gemini_json(api_key, sys_code, user_code)
        summary = (edit_res.get("summary") or "Cập nhật tính năng theo yêu cầu.").strip()
        edits = edit_res.get("edits") or []
        if not edits:
            raise RuntimeError("AI khong tao duoc thay doi nao (edits rong).")

        changed_files = apply_edits(edits)

        # Build + up to 2 self-repair retries
        build_rc, build_out = run_cmd(["dotnet", "build", "ZaloBotHSCB.csproj", "-c", "Release"])
        for attempt in range(2):
            if build_rc == 0:
                break
            repair_blobs = []
            for rel in changed_files:
                fp = (ROOT / rel).resolve()
                if fp.exists():
                    repair_blobs.append(f"=== CURRENT FILE: {rel} ===\n{fp.read_text(encoding='utf-8', errors='replace')[:120_000]}")
            repair_user = (
                f"dotnet build -c Release BI LOI sau khi sua code. Hay sua loi ngay.\n"
                f"LOI COMPILER:\n{build_out[-4000:]}\n\n" + "\n\n".join(repair_blobs)
            )
            rep_res, used_model = call_gemini_json(api_key, sys_code, repair_user)
            rep_edits = rep_res.get("edits") or []
            if rep_edits:
                more = apply_edits(rep_edits)
                for m in more:
                    if m not in changed_files:
                        changed_files.append(m)
            build_rc, build_out = run_cmd(["dotnet", "build", "ZaloBotHSCB.csproj", "-c", "Release"])

        if build_rc != 0:
            cb_payload["buildOutput"] = build_out[-1500:]
            raise RuntimeError(f"dotnet build that bai sau 2 lan tu sua:\n{build_out[-800:]}")

        sec_err = scan_diff_for_secrets()
        if sec_err:
            raise RuntimeError(sec_err)

        _, status_out = run_cmd(["git", "status", "--porcelain"])
        if not status_out.strip():
            raise RuntimeError("Khong co thay doi nao trong repo sau khi ap dung edit.")

        run_cmd(["git", "add", "-A"])
        rc_c, out_c = run_cmd(["git", "commit", "-m", f"feat({job_code}): {summary[:65]}"])
        if rc_c != 0:
            raise RuntimeError(f"git commit that bai: {out_c}")

        rc_p, out_p = run_cmd(["git", "push", "-u", "origin", branch_name, "--force-with-lease"])
        if rc_p != 0:
            raise RuntimeError(f"git push that bai: {out_p}")

        pr_num, pr_url = create_or_get_pr(repo, gh_token, branch_name, job_code, summary, task_prompt)

        cb_payload.update(
            {
                "ok": True,
                "pullRequestNumber": pr_num,
                "pullRequestUrl": pr_url,
                "summary": f"[{used_model}] {summary}",
                "changedFiles": changed_files,
                "buildOutput": "Build succeeded (0 errors).",
            }
        )
        print(f"SUCCESS: PR #{pr_num} {pr_url}")
        return 0
    except Exception as ex:
        cb_payload["ok"] = False
        cb_payload["error"] = str(ex)[:1500]
        print(f"FAILED: {ex}", file=sys.stderr)
        return 1
    finally:
        send_callback(callback_url, cb_secret, cb_payload)


if __name__ == "__main__":
    sys.exit(main())
