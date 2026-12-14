import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path.cwd().resolve()
PLAN_MODELS = [
    "gemini-3.5-flash-lite",
    "gemini-3.5-flash",
    "gemini-3.6-flash",
    "gemini-3-flash-preview",
    "gemini-2.5-flash",
    "gemini-3.1-flash-lite",
]
CODE_MODELS = [
    "gemini-3.6-flash",
    "gemini-3.5-flash",
    "gemini-3.5-flash-lite",
    "gemini-3-flash-preview",
    "gemini-2.5-flash",
    "gemini-3.1-flash-lite",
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
CS_ERROR_PATH_RE = re.compile(r"([A-Za-z0-9_./\\-]+\.(?:cs|cshtml|razor|csproj|html|js))\(\d+,\d+\):")


def run_cmd(args: list[str]) -> tuple[int, str]:
    proc = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    out = (proc.stdout or "") + ("\n" + proc.stderr if proc.stderr else "")
    return proc.returncode, out.strip()


def call_gemini_json(api_key: str, system_text: str, user_text: str, models: list[str]) -> tuple[dict, str]:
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

    for round_idx in range(2):
        saw_rate_limit = False
        for model in models:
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
                err_body = he.read().decode("utf-8", errors="replace")[:260]
                last_err = f"{model} HTTP {he.code}: {err_body}"
                print(f"  [Gemini round {round_idx + 1}] {model} -> HTTP {he.code}")
                if he.code in (429, 503):
                    saw_rate_limit = True
                    time.sleep(2)
                continue
            except Exception as ex:
                last_err = f"{model}: {ex}"
                print(f"  [Gemini round {round_idx + 1}] {model} -> {ex}")
                continue

        if round_idx == 0 and saw_rate_limit:
            print("  [RateLimit] All models busy/429 in round 1; sleeping 25s for per-minute quota recovery...")
            time.sleep(25)
        else:
            break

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


def read_budgeted_files(rel_paths: list[str], total_budget: int) -> list[str]:
    blobs: list[str] = []
    remaining = total_budget
    seen: set[str] = set()
    for rel in rel_paths:
        ok, fp, clean = is_safe_rel_path(rel)
        if not ok or fp is None or not fp.exists() or clean in seen:
            continue
        seen.add(clean)
        if remaining <= 1500:
            break

        text = fp.read_text(encoding="utf-8", errors="replace")
        per_file_cap = min(remaining, 26000)
        if len(text) > per_file_cap:
            head_len = int(per_file_cap * 0.35)
            tail_len = per_file_cap - head_len - 80
            text = (
                text[:head_len]
                + "\n\n/* [... TRUNCATED MIDDLE TO FIT FREE-TIER TOKEN BUDGET ...] */\n\n"
                + text[-max(tail_len, 1000):]
            )
        blobs.append(f"=== FILE: {clean} ===\n{text}")
        remaining -= len(text)
    return blobs


def resolve_existing_path(clean_rel: str, repo_paths: list[str]) -> str:
    candidate = (ROOT / clean_rel).resolve()
    if candidate.exists():
        return clean_rel

    target_name = Path(clean_rel).name.lower()
    matches = [p for p in repo_paths if Path(p).name.lower() == target_name]
    if len(matches) == 1:
        print(f"  [Apply] Auto-mapped {clean_rel} -> {matches[0]}")
        return matches[0]
    return clean_rel


def apply_edits(edits: list[dict], repo_paths: list[str]) -> list[str]:
    changed: list[str] = []
    for item in edits:
        rel = item.get("path", "")
        action = (item.get("action") or "replace").lower().strip()
        ok, full_path, clean = is_safe_rel_path(rel)
        if not ok or full_path is None:
            raise ValueError(clean)

        if action == "write":
            mapped_clean = resolve_existing_path(clean, repo_paths)
            mapped_full = (ROOT / mapped_clean).resolve()
            if full_path.exists() or mapped_full.exists() or mapped_clean in repo_paths:
                raise ValueError(
                    f"KHONG DUOC dung action='write' de ghi de file da ton tai '{mapped_clean}'! "
                    "Bat buoc dung action='replace' de sua dung doan can thiet va giu nguyen code cu."
                )
            full_path.parent.mkdir(parents=True, exist_ok=True)
            full_path.write_text(item.get("content", ""), encoding="utf-8")
        elif action == "replace":
            mapped_clean = resolve_existing_path(clean, repo_paths)
            ok2, mapped_path, clean = is_safe_rel_path(mapped_clean)
            if not ok2 or mapped_path is None or not mapped_path.exists():
                raise ValueError(f"File khong ton tai de replace: {clean}")
            old_text = mapped_path.read_text(encoding="utf-8", errors="replace")
            target_str = item.get("target", "")
            new_str = item.get("content", "")
            if not target_str or target_str not in old_text:
                raise ValueError(f"Khong tim thay doan target trong {clean}")
            mapped_path.write_text(old_text.replace(target_str, new_str, 1), encoding="utf-8")
        else:
            raise ValueError(f"Action khong ho tro ({action}) tai {clean}")

        if clean not in changed:
            changed.append(clean)
    return changed


def apply_with_retry(
    edits: list[dict],
    used_model: str,
    api_key: str,
    sys_code: str,
    repo_paths: list[str],
    models: list[str],
) -> tuple[list[str], str]:
    try:
        return apply_edits(edits, repo_paths), used_model
    except ValueError as first_err:
        print(f"  [Apply Retry] Edit error ({first_err}); asking Gemini to correct path/target...")
        time.sleep(2)
        mentioned = [e.get("path", "") for e in edits if e.get("path")]
        resolved_mentioned = [resolve_existing_path(m.replace("\\", "/").strip(), repo_paths) for m in mentioned]
        blobs = read_budgeted_files(resolved_mentioned, total_budget=48000)
        retry_user = (
            f"Loi khi ap dung JSON edits: {first_err}\n"
            "Hay kiem tra lai dung duong dan file va sao chep CHINH XAC tung ky tu doan `target` tu noi dung file ben duoi.\n\n"
            "DANH SACH FILE THAT TRONG REPO:\n" + "\n".join(repo_paths) + "\n\n"
            + ("\n\n".join(blobs) if blobs else "")
        )
        retry_res, retry_model = call_gemini_json(api_key, sys_code, retry_user, models)
        retry_edits = retry_res.get("edits") or []
        if not retry_edits:
            raise first_err
        return apply_edits(retry_edits, repo_paths), retry_model


def get_repo_files() -> tuple[list[str], list[str]]:
    rc, out = run_cmd(["git", "ls-files"])
    if rc != 0:
        return [], []
    labeled = []
    raw_paths = []
    for line in out.splitlines():
        p = line.strip()
        lower = p.lower()
        if not p or any(lower.startswith(fp) for fp in FORBIDDEN_PREFIXES):
            continue
        if lower.endswith((".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".woff2", ".md")):
            continue
        fp = (ROOT / p).resolve()
        size_kb = round(fp.stat().st_size / 1024.0, 1) if fp.exists() else 0.0
        labeled.append(f"{p} ({size_kb} KB)")
        raw_paths.append(p)
    return labeled, raw_paths


def extract_failing_files(build_out: str, fallback_files: list[str]) -> list[str]:
    found: list[str] = []
    for f in fallback_files:
        if f not in found:
            found.append(f)
    for m in CS_ERROR_PATH_RE.finditer(build_out):
        raw_p = m.group(1).replace("\\", "/")
        try:
            rel = Path(raw_p).resolve().relative_to(ROOT).as_posix()
        except Exception:
            rel = raw_p.lstrip("./")
        if rel not in found:
            found.append(rel)
    return found[:5]


def scan_diff_for_secrets() -> str | None:
    _, diff = run_cmd(["git", "diff"])
    for pat in SECRET_PATTERNS:
        m = pat.search(diff)
        if m:
            return f"Phat hien chuoi nhay cam trong git diff ({m.group(0)[:12]}...)"

    # Kiem tra chong code gia lap / placeholder trong cac dong code C# moi them
    stub_markers = (
        "for demonstration",
        "mock response",
        "dummy implementation",
        "notimplementedexception",
    )
    in_cs_file = False
    for line in diff.splitlines():
        if line.startswith("+++ "):
            in_cs_file = line.endswith(".cs")
            continue
        if in_cs_file and line.startswith("+") and not line.startswith("+++"):
            low = line.lower()
            for marker in stub_markers:
                if marker in low:
                    return f"Phat hien code gia lap / placeholder trong file .cs ('{marker}'). Phai code logic that!"
            if "await task.delay(" in low and "retry" not in low and "backoff" not in low:
                return "Phat hien 'await Task.Delay(...)' gia lap trong file .cs. Phai goi API / logic xu ly that!"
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
        print("[Callback] DEV_CALLBACK_SECRET is empty; skipping.")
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
            print(f"[Callback] HTTP {resp.status}")
    except Exception as ex:
        print(f"[Callback] Error: {ex}")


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

        files, repo_paths = get_repo_files()
        print(f"[Stage 1] Selecting up to 3 minimal files for job {job_code} ({mode})...")
        sys_plan = (
            "Ban la Senior .NET 9 & Vue/HTML Architect. Chon TOI DA 3 file thuc su can thiet de doc truoc khi code. "
            "Kiem tra ky cac file da co trong repo: neu da co Service/lenh tuong tu thi uu tien mo rong file do thay vi tao file trung nghiep vu; "
            "neu la tinh nang moi doc lap thi tao 1 Service nho + sua toi thieu trong file dieu phoi (VD ZaloMessageProcessorService.cs, Program.cs). "
            'Tra ve JSON duy nhat: {"files_to_read": ["path1", ...], "plan": "mo ta ngan"}.'
        )
        user_plan = f"CHẾ ĐỘ: {mode}\nYÊU CẦU:\n{task_prompt}\n\nDANH SÁCH FILE TRONG REPO:\n" + "\n".join(files)
        plan_res, plan_model = call_gemini_json(api_key, sys_plan, user_plan, PLAN_MODELS)
        to_read = (plan_res.get("files_to_read") or [])[:3]
        print(f"[Stage 1] ({plan_model}) Selected: {to_read}")

        file_blobs = read_budgeted_files(to_read, total_budget=65000)

        print("[Stage 2] Generating targeted edits...")
        sys_code = (
            "Ban la Senior .NET 9 C# & Frontend Engineer. Thuc hien yeu cau gon gang, 1 class 1 file, dung HttpClientFactory/DI chuan .NET 9 (neu tao service moi, nho dang ky Singleton trong Program.cs). "
            "TUYET DOI CAM viet code gia lap, placeholder, '// For demonstration', Task.Delay gia, NotImplementedException hay tra lai nguyen URL/input ban dau. Phai goi API/thu vien that va xu ly loi trung thuc. "
            "Neu tinh nang can lenh goi tu chat Zalo, PHAI dang ky lenh '/' tuong minh trong TryHandlePersonalUtilityCommandAsync (Services/ZaloMessageProcessorService.cs) va cap nhat BuildHelpMenuMessage (Services/AiReplyService.cs); KHONG chan/bat trom URL hay tin nhan thuong o dau ProcessIncomingMessageAsync gay xung dot /tomtat. "
            "Chi dung DUNG duong dan file co trong repo (VD Services/BotMongoContext.cs, KHONG phai Models/...). "
            "CHI dung action='write' cho file TAO MOI hoan toan chua ton tai trong repo; voi moi file DA TON TAI (nhu Models/BotConfigModel.cs, Services/*) BAT BUOC dung action='replace' thay doi dung doan can sua de khong xoa mat code cu. Tuyet doi khong chen API key/token. "
            'Tra ve JSON nghiem ngat: {"summary": "tom tat tieng Viet 1-2 cau kem cu phap lenh / cu the neu co", '
            '"edits": [{"path": "relative/path", "action": "replace"|"write", "target": "chuoi cu chinh xac neu replace", "content": "noi dung moi"}]}.'
        )
        user_code = (
            f"YÊU CẦU ({mode}):\n{task_prompt}\n\n"
            f"KẾ HOẠCH: {plan_res.get('plan', '')}\n\n"
            + ("\n\n".join(file_blobs) if file_blobs else "(Chua doc file nao)")
        )

        edit_res, used_model = call_gemini_json(api_key, sys_code, user_code, CODE_MODELS)
        summary = (edit_res.get("summary") or "Cập nhật tính năng theo yêu cầu.").strip()
        edits = edit_res.get("edits") or []
        if not edits:
            raise RuntimeError("AI khong tao duoc thay doi nao (edits rong).")

        changed_files, used_model = apply_with_retry(edits, used_model, api_key, sys_code, repo_paths, CODE_MODELS)
        print(f"[Apply] ({used_model}) Changed files: {changed_files}")

        print("[Build] Running dotnet build ZaloBotHSCB.csproj -c Release...")
        build_rc, build_out = run_cmd(["dotnet", "build", "ZaloBotHSCB.csproj", "-c", "Release"])
        for attempt in range(2):
            if build_rc == 0:
                break
            print(f"[Repair {attempt + 1}] Build failed, asking AI to fix...")
            time.sleep(3)
            repair_targets = extract_failing_files(build_out, changed_files)
            repair_blobs = read_budgeted_files(repair_targets, total_budget=50000)
            repair_user = (
                f"dotnet build -c Release BI LOI sau khi sua code. Hay sua loi ngay bang action='replace' cho file da co hoac action='write' cho file moi tao (KHONG ghi de mat code cu trong Models/BotConfigModel.cs hay Services/*).\n"
                f"DANH SACH FILE REPO:\n" + "\n".join(repo_paths) + "\n\n"
                f"LOI COMPILER:\n{build_out[-3500:]}\n\n" + "\n\n".join(repair_blobs)
            )
            rep_res, used_model = call_gemini_json(api_key, sys_code, repair_user, CODE_MODELS)
            rep_edits = rep_res.get("edits") or []
            if rep_edits:
                more, used_model = apply_with_retry(rep_edits, used_model, api_key, sys_code, repo_paths, CODE_MODELS)
                for m in more:
                    if m not in changed_files:
                        changed_files.append(m)
            build_rc, build_out = run_cmd(["dotnet", "build", "ZaloBotHSCB.csproj", "-c", "Release"])

        if build_rc != 0:
            cb_payload["buildOutput"] = build_out[-1500:]
            raise RuntimeError(f"dotnet build that bai sau 2 lan tu sua:\n{build_out[-800:]}")

        print("[SecretScan] Scanning git diff...")
        sec_err = scan_diff_for_secrets()
        if sec_err:
            raise RuntimeError(sec_err)

        _, status_out = run_cmd(["git", "status", "--porcelain"])
        if not status_out.strip():
            raise RuntimeError("Khong co thay doi nao trong repo sau khi ap dung edit.")

        print(f"[Push] Committing and pushing to {branch_name}...")
        run_cmd(["git", "add", "-A"])
        rc_c, out_c = run_cmd(["git", "commit", "-m", f"feat({job_code}): {summary[:65]}"])
        if rc_c != 0:
            raise RuntimeError(f"git commit that bai: {out_c}")

        rc_p, out_p = run_cmd(["git", "push", "-u", "origin", branch_name, "--force-with-lease"])
        if rc_p != 0:
            raise RuntimeError(f"git push that bai: {out_p}")

        print("[PR] Creating or reusing Pull Request...")
        pr_num = None
        pr_url = ""
        try:
            pr_num, pr_url = create_or_get_pr(repo, gh_token, branch_name, job_code, summary, task_prompt)
        except Exception as pr_ex:
            print(f"[PR] Skipping Actions-side PR creation ({pr_ex}); branch {branch_name} is pushed and Bot server will open PR.")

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
