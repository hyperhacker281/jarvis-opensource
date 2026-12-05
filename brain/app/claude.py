"""Runs Claude Code headless (`claude -p`) on the owner's subscription (CLAUDE_CODE_OAUTH_TOKEN from `claude setup-token`)."""
import json, logging, os, subprocess

log = logging.getLogger("jarvis.claude")
MODELS = {"claude-sonnet-5-5": "Sonnet 5.5 (balanced)", "claude-opus-5-5": "Opus 5.5 (best)", "claude-haiku-5-5": "Haiku 5.5 (fastest)"}
DEFAULT_MODEL = "claude-haiku-5-5"
HOME = os.path.join(os.environ.get("JARVIS_DATA", "/data"), "claude-home")


class ClaudeError(RuntimeError):
    pass


def available():
    return bool(os.environ.get("CLAUDE_CODE_OAUTH_TOKEN"))


def run(prompt, *, model=DEFAULT_MODEL, tools="", schema=None, timeout=900):
    """One Claude call. `tools` is a comma list of built-in tools ('' = none). Returns the parsed JSON answer."""
    if not available():
        raise ClaudeError("No Claude token configured (CLAUDE_CODE_OAUTH_TOKEN)")
    if model not in MODELS:
        model = DEFAULT_MODEL
    os.makedirs(HOME, exist_ok=True)
    cmd = ["claude", "-p", "--model", model, "--output-format", "json", "--no-session-persistence", "--tools", tools]
    if tools:
        cmd += ["--allowedTools", tools]
    if schema:
        cmd += ["--json-schema", json.dumps(schema)]
    env = dict(os.environ, HOME=HOME, DISABLE_AUTOUPDATER="1", CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1")
    env.pop("ANTHROPIC_API_KEY", None)
    p = subprocess.run(cmd, input=prompt, capture_output=True, text=True, timeout=timeout, env=env, cwd=HOME)
    if p.returncode != 0:
        raise ClaudeError((p.stderr or p.stdout)[-500:])
    try:
        out = json.loads(p.stdout)
    except ValueError:
        raise ClaudeError("Claude returned something that is not JSON: " + p.stdout[-300:])
    if out.get("is_error"):
        raise ClaudeError(str(out.get("result"))[:500])
    data = out.get("structured_output")
    if data is None:
        text = (out.get("result") or "").strip()
        if text.startswith("```"):
            text = text.split("\n", 1)[1].rsplit("```", 1)[0]
        start = text.find("{")
        data = json.loads(text[start:text.rfind("}") + 1])
    log.info("claude %s: %s turns, cost %s", model, out.get("num_turns"), out.get("total_cost_usd"))
    return data
