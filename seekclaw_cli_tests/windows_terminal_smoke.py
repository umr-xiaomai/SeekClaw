"""Run SeekClaw's interactive entry point on Windows ConPTY with a local SSE provider.

Usage: python windows_terminal_smoke.py <path-to-seekclaw.exe> [--stream-history inline|native] [--trace <path>]
Dependencies: pywinpty 3.1.2, pyte 0.8.2. No model account is used.
"""

import argparse
import http.server
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import sys
import tempfile
import threading
import time

import pyte
import winpty


SHELL_HISTORY = [f"qa-shell-history-{number:02d}" for number in range(1, 23)]
DROP_STREAM = object()


class MockProvider(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        prompt = next((message.get("content") for message in reversed(request.get("messages", []))
                       if message.get("role") == "user"), None)
        self.server.requests.put((self.path, request.get("model"), request.get("stream"), prompt))
        if self.path != "/v1/chat/completions" or request.get("stream") is not True:
            self.send_error(400)
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        finish_reason = "stop"
        while (content := self.server.chunks.get()) is not None:
            if content is DROP_STREAM:
                return  # Close the TCP stream without a finish_reason or [DONE].
            if isinstance(content, dict):
                finish_reason = "tool_calls"
                delta = content
            else:
                delta = {"content": content}
            self.send_event({"choices": [{"index": 0, "delta": delta}]})
        self.send_event({"choices": [{"index": 0, "delta": {}, "finish_reason": finish_reason}]})
        self.send_event("[DONE]")

    def send_event(self, payload):
        data = payload if isinstance(payload, str) else json.dumps(payload)
        try:
            self.wfile.write(f"data: {data}\n\n".encode("ascii"))
            self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError):
            pass  # The test can close the child early after an assertion fails.

    def log_message(self, *_):
        pass


def transcript_text(rows):
    return "".join(row.lstrip(" •›#") for row in rows)


class TerminalScreen(pyte.Screen):
    # Preserve the width at which each row entered history. pyte's default
    # resize truncates the live grid and does not reflow old terminal rows.
    def __init__(self, columns, lines, write_input):
        self.scrollback = []
        self.history_clears = 0
        self.write_process_input = write_input
        super().__init__(columns, lines)

    def index(self):
        top, bottom = self.margins or (0, self.lines - 1)
        if top == 0 and self.cursor.y == bottom:
            row = self.buffer[0]
            self.scrollback.append("".join(row[x].data for x in range(self.columns)).rstrip())
        super().index()

    def erase_in_display(self, how=0, *args, **kwargs):
        if how == 3:
            self.scrollback.clear()
            self.history_clears += 1
        super().erase_in_display(how, *args, **kwargs)

    def scroll_up(self, count=1):
        # CSI S moves rows like IND on the bottom margin, without moving the cursor.
        saved_y = self.cursor.y
        self.cursor.y = self.margins.bottom if self.margins else self.lines - 1
        for _ in range(count or 1):
            self.index()
        self.cursor.y = saved_y


class TerminalStream(pyte.Stream):
    csi = {**pyte.Stream.csi, "S": "scroll_up"}


class TerminalRun:
    def __init__(self, executable, cwd, profile, trace):
        powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        init = ('if (Get-Module PSReadLine) { Set-PSReadLineOption -HistorySaveStyle SaveNothing }; '
                'function prompt { if ($null -eq $global:LASTEXITCODE) { "QA-PS> " } '
                'else { "QA-PS-$global:LASTEXITCODE> " } }; '
                'function Start-QaCli { & $env:SEEKCLAW_PTY_EXE chat --model mock/pty-test }; '
                '1..22 | ForEach-Object { [Console]::WriteLine(("qa-shell-history-{0:d2}" -f $_)) }')
        self.pty = winpty.PtyProcess.spawn(
            [str(powershell), "-NoLogo", "-NoProfile", "-NoExit", "-Command", init], cwd=str(cwd),
            env=dict(os.environ, USERPROFILE=str(profile), SEEKCLAW_PTY_EXE=str(executable),
                     PYWINPTY_BACKEND="0", NO_PROXY="127.0.0.1"),
            dimensions=(9, 33), backend=winpty.Backend.ConPTY,
        )
        self.output = queue.Queue()
        self.screen = TerminalScreen(33, 9, self.pty.write)
        self.stream = TerminalStream(self.screen)
        self.failures = []
        self.trace = trace
        threading.Thread(target=self.read_pty, daemon=True).start()

    def read_pty(self):
        try:
            while True:
                self.output.put(self.pty.read(65536))
        except (EOFError, OSError):
            self.output.put(None)

    @property
    def rows(self):
        return [row.rstrip() for row in self.screen.display]

    @property
    def transcript(self):
        return transcript_text(self.screen.scrollback + self.rows)

    def frame(self, label, ready=None, minimum=0.0):
        chunks = []
        start = last_output = time.monotonic()
        while time.monotonic() - start < 8:
            try:
                block = self.output.get(timeout=0.05)
            except queue.Empty:
                now = time.monotonic()
                if now - start >= minimum and now - last_output >= 0.15 and (ready is None or ready()):
                    break
                continue
            if block is None:
                raise RuntimeError(f"ConPTY session ended during {label}: {self.rows!r}")
            self.stream.feed(block)
            chunks.append(block)
            last_output = time.monotonic()
        else:
            self.check(False, f"{label}: timed out waiting for screen update")
        raw = "".join(chunks)
        if self.trace:
            with self.trace.open("a", encoding="utf-8") as output:
                output.write(f"\n{label}\n{raw!r}\n{self.rows!r}\n")
        return raw

    def check(self, condition, message):
        if not condition:
            self.failures.append(message)
            print(f"FAIL {message}\n  viewport={self.rows!r}  history_tail={self.screen.scrollback[-3:]!r}", flush=True)

    def editor(self, text, *, narrow=False):
        cursor = self.screen.cursor
        self.check(cursor.y < len(self.rows) and self.rows[cursor.y] == f"› {text}",
                   f"editor {text!r} remains on the cursor row ({cursor.y + 1})")
        self.check(cursor.x == 2 + len(text), f"editor cursor is at the end of {text!r}")
        self.check(cursor.y + 2 < len(self.rows), "footer stays below the editor")
        if cursor.y + 2 < len(self.rows):
            footer = self.rows[cursor.y + 2]
            self.check("Edit" in footer and (narrow or "pty-test" in footer), f"footer is present for {text!r}")

    def resize(self, columns, rows, label):
        self.screen.resize(lines=rows, columns=columns)
        self.pty.setwinsize(rows, columns)
        self.frame(label, ready=lambda: "› z" in self.rows, minimum=0.40)
        self.editor("z", narrow=columns < 24)


def check_inline_review(terminal, body_start, last_delta):
    before_review = list(terminal.screen.scrollback)
    before_clears = terminal.screen.history_clears
    previous_chunks = set()
    for page in range(8):
        terminal.pty.write("\x1b[5~")  # PageUp
        terminal.frame(f"inline review page {page + 1}", minimum=0.20)
        page_text = transcript_text(terminal.rows)
        terminal.editor("z")
        previous_chunks.add(page_text)
        if page_text.count("共享前缀") == 2:
            break
    terminal.check(any(page.count("共享前缀") == 2 for page in previous_chunks),
                   "PageUp can revisit both completed paragraphs while the answer is still streaming")
    terminal.check(any(body_start in page for page in previous_chunks),
                   "PageUp can revisit the start of the unbroken long Chinese paragraph")
    oldest = terminal.rows
    terminal.pty.write("\x1b[6~")  # PageDown
    terminal.frame("inline review toward live tail", minimum=0.20)
    terminal.check(oldest != terminal.rows, "PageDown moves toward the live tail")
    terminal.pty.write("\x1b")  # Escape
    terminal.frame("exit inline review", ready=lambda: last_delta in transcript_text(terminal.rows))
    terminal.editor("z")
    terminal.check(terminal.screen.scrollback == before_review and terminal.screen.history_clears == before_clears,
                   "inline review preserves the existing native scrollback")


def check_shell_history(terminal, original_scrollback, original_clears):
    history = terminal.screen.scrollback
    terminal.check(history[:len(original_scrollback)] == original_scrollback,
                   "PowerShell scrollback from before launch is an unchanged prefix")
    shell_rows = [row for row in history + terminal.rows if row.startswith("qa-shell-history-")]
    terminal.check(shell_rows == SHELL_HISTORY, "all pre-launch PowerShell rows survive exactly once and in order")
    terminal.check(terminal.screen.history_clears == original_clears,
                   "SeekClaw never clears the shell's native scrollback")


def expect_request(terminal, server, prompt, label):
    try:
        request = server.requests.get(timeout=8)
    except queue.Empty:
        raise RuntimeError(f"no loopback SSE request received for {label}") from None
    terminal.check(request == ("/v1/chat/completions", "pty-test", True, prompt),
                   f"{label} sent the expected user prompt to the loopback SSE provider (actual {request!r})")


def check_retry(terminal, server):
    prompt = "qaretry"
    submitted_row = f"› {prompt}"
    terminal.pty.write(prompt + "\r")
    expect_request(terminal, server, prompt, "first attempt")
    terminal.frame("retry test starts", ready=lambda: any("› Ask SeekClaw" in row for row in terminal.rows))
    terminal.pty.write("z")
    terminal.frame("editor during retry test", ready=lambda: "› z" in terminal.rows)
    abandoned_head = "abandoned-head"
    abandoned_tail = "abandoned-tail"
    server.chunks.put(abandoned_head + "\n\n" + "discarded draft\n\n" * 15 + abandoned_tail)
    terminal.frame("failed attempt reaches the viewport", ready=lambda: abandoned_tail in terminal.transcript)
    for _ in range(10):
        terminal.pty.write("\x1b[5~")
        terminal.frame("review the failed attempt", minimum=0.20)
        if abandoned_head in transcript_text(terminal.rows):
            break
    terminal.check(abandoned_head in transcript_text(terminal.rows),
                   "the draft is visible on an earlier page before the connection drops")
    server.chunks.put(DROP_STREAM)
    expect_request(terminal, server, prompt, "retry after the SSE connection closes")
    terminal.frame("retry notice and draft removal", ready=lambda: "retry #1" in terminal.transcript)
    terminal.check("abandoned-" not in terminal.transcript and "discarded draft" not in terminal.transcript,
                   "the incomplete SSE attempt is removed from the viewport and never enters native scrollback")
    terminal.editor("z")

    replacement = "retry-success\n\n" + "Replacement line\n\n" * 16 + "retry-final"
    server.chunks.put(replacement)
    terminal.frame("retry follows the live tail", ready=lambda: "retry-final" in transcript_text(terminal.rows))
    terminal.editor("z")
    server.chunks.put(None)
    terminal.frame("retry commits", ready=lambda: "retry-success" in transcript_text(terminal.screen.scrollback))
    terminal.check(terminal.transcript.count("retry-success") == 1 and terminal.transcript.count("retry-final") == 1,
                   "the replacement answer is committed once")
    terminal.check(terminal.transcript.count("retry #1") == 1 and "abandoned-" not in terminal.transcript,
                   "the retry notice survives once without the abandoned draft")
    terminal.check(server.requests.empty(), "the retry completed with exactly two streaming requests")
    return submitted_row


def check_subagent_progress(terminal, server):
    prompt = "qa-subagent"
    child_task = "Read the terminal smoke fixture"
    terminal.pty.write("\x08" + prompt + "\r")  # Replace the pending z from the previous turn.
    expect_request(terminal, server, prompt, "subagent parent")
    terminal.frame("subagent parent starts", lambda: any("to interrupt" in row for row in terminal.rows))
    terminal.pty.write("z")
    terminal.frame("editor during subagent turn", lambda: "› z" in terminal.rows)

    def tool_call(name, call_id, arguments, index=0):
        server.chunks.put({"tool_calls": [{"index": index, "id": call_id, "type": "function",
                           "function": {"name": name, "arguments": json.dumps(arguments)}}]})

    tool_call("invoke_subagent", "call-qa-child", {"role": "researcher", "task": child_task})
    server.chunks.put(None)
    try:
        child_request = server.requests.get(timeout=8)
    except queue.Empty:
        raise RuntimeError(f"no child request: {terminal.rows!r}") from None
    terminal.check(child_request[:3] == ("/v1/chat/completions", "pty-test", True) and child_task in child_request[3],
                   "the configured provider receives the child task")

    respond = "[researcher] Responding"
    server.chunks.put("Child ")
    terminal.frame("child responding", lambda: respond in terminal.transcript)
    terminal.check(terminal.transcript.count(respond) == 1, "child status occupies one live row")
    terminal.editor("z")
    before = len(terminal.screen.scrollback)
    for _ in range(4):
        for _ in range(10):
            server.chunks.put("research ")
        raw = terminal.frame("burst of identical child statuses", minimum=0.25)
        terminal.check(not raw, "identical child status bursts emit no VT output or composer repaint")
    terminal.check(len(terminal.screen.scrollback) == before and terminal.transcript.count(respond) == 1,
                   "duplicate Responding events do not advance history")

    preparing = "[researcher] Preparing tool call"
    for index in range(6):
        tool_call("read_file", f"call-qa-read-{index}", {"path": "fixture.txt"}, index)
    terminal.frame("repeated Preparing tool call", lambda: preparing in terminal.transcript)
    terminal.check(terminal.transcript.count(preparing) == 1 and respond not in terminal.transcript,
                   "Preparing tool call replaces the live Responding row")
    terminal.editor("z")
    server.chunks.put(None)
    server.requests.get(timeout=8)  # Child continues after reading the local fixture.
    server.chunks.put("Child research done")
    server.chunks.put(None)
    expect_request(terminal, server, prompt, "parent after child completion")
    server.chunks.put("Parent final answer")
    server.chunks.put(None)
    terminal.frame("child and parent finish", lambda: "Parent final answer" in terminal.transcript)
    terminal.check(respond not in terminal.transcript and preparing not in terminal.transcript,
                   "final scrollback contains no transient child status")
    terminal.check(terminal.transcript.count("[SubAgent: researcher] ✓") == 1
                   and terminal.transcript.count("Parent final answer") == 1,
                   "completed child and parent rows are written once")
    terminal.editor("z")


def exercise(terminal, server, stream_history):
    terminal.frame("PowerShell starts", ready=lambda: "QA-PS>" in terminal.rows)
    original_scrollback = terminal.screen.scrollback.copy()
    original_clears = terminal.screen.history_clears
    terminal.check(len(original_scrollback) >= terminal.screen.lines and terminal.screen.cursor.y > 0,
                   "PowerShell has more than a screen of native history and a prompt below row zero")
    check_shell_history(terminal, original_scrollback, original_clears)
    terminal.pty.write("Start-QaCli\r")
    terminal.frame("startup", lambda: any("› Ask SeekClaw" in row for row in terminal.rows))
    placeholder = terminal.screen.cursor
    terminal.check(terminal.rows[placeholder.y].startswith("› Ask SeekClaw") and placeholder.x == 2,
                   "startup shows placeholder with an empty input cursor")
    idle = terminal.frame("idle", minimum=0.45)
    terminal.check(not re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", idle).strip(),
                   "idle terminal does not repaint visible text")
    prompt = "qahello"
    submitted_row = f"› {prompt}"
    terminal.pty.write(prompt)
    terminal.frame("editing", lambda: submitted_row in terminal.rows)
    terminal.editor(prompt)
    terminal.pty.write("\r")
    expect_request(terminal, server, prompt, "long answer")
    terminal.frame("waiting for provider", lambda: any("to interrupt" in row for row in terminal.rows))
    terminal.check(any("Thinking" in row for row in terminal.rows), "running status appears before the first delta")
    terminal.pty.write("z")
    terminal.frame("editing during a turn", lambda: "› z" in terminal.rows)
    terminal.editor("z")

    def send(label, chunk, ready_marker=None):
        server.chunks.put(chunk)
        ready = None if ready_marker is None else lambda: ready_marker in terminal.transcript
        return terminal.frame(label, ready, minimum=0.30)

    send("split Markdown prefix", "**共享")
    send("two identical complete paragraphs", "前缀**\n\n**共享前缀**\n\n", "共享前缀共享前缀")
    body_start = "流水长句起点"
    body = body_start + "甲乙丙丁戊己庚辛壬癸" * 14
    send("fill screen with a Chinese paragraph", body, body[-10:])
    terminal.editor("z")
    terminal.check(body[-10:] in terminal.transcript, "a long response shows its latest content while streaming")
    terminal.check("Thinking" not in "".join(terminal.rows), "answer replaces the transient thinking status")

    if stream_history == "native":
        history = transcript_text(terminal.screen.scrollback)
        terminal.check(history.count("共享前缀") == 2,
                       "both completed paragraphs are in native scrollback while the overlong answer is still streaming")

    composer_repaints = []
    deltas = [f"第{index}段甲乙丙丁戊己庚辛壬癸" for index in range(1, 7)]
    for index, delta in enumerate(deltas, 1):
        previous_history = terminal.screen.scrollback.copy()
        raw = send(f"CJK delta {index}", delta, delta)
        body += delta
        terminal.check(terminal.screen.scrollback[:len(previous_history)] == previous_history,
                       f"CJK delta {index} preserves the previous scrollback prefix")
        if "pty-test" in raw or "›" in raw:
            composer_repaints.append(index)
        terminal.editor("z")
    terminal.check(not composer_repaints, f"unchanged editor/footer repainted during CJK deltas {composer_repaints}")

    if stream_history == "inline":
        history = transcript_text(terminal.screen.scrollback)
        terminal.check("共享前缀" not in history and body_start not in history,
                       "the retryable draft stays outside native scrollback during streaming")
        check_inline_review(terminal, body_start, deltas[-1])

    before_markdown = terminal.screen.history_clears
    for word in ("粗体起点", "前后顺序"):
        span = word + "甲乙丙丁戊己庚辛壬癸" * 13
        send(f"open long emphasis {word}", "\n\n**" + span)
        if stream_history == "native" and word == "粗体起点":
            terminal.check(body in transcript_text(terminal.screen.scrollback),
                           "the complete long Chinese paragraph is in native scrollback before [DONE]")
        send(f"close long emphasis {word}", "**\n\n")
        body += span
    terminal.check(terminal.screen.history_clears == before_markdown,
                   f"long inline Markdown cleared native history {terminal.screen.history_clears - before_markdown} times")
    send("heading and inline code", "## MDSection\n\n`CodeBit` **BoldBit**\n\n尾声完结", "尾声完结")
    expected = "共享前缀共享前缀" + body + "MDSectionCodeBit BoldBit尾声完结"

    terminal.resize(13, 7, "shrink to 13 columns while streaming")
    tail = "追加窄窗结束"
    send("CJK delta across the narrow right edge", tail, tail)
    terminal.editor("z", narrow=True)
    terminal.resize(44, 11, "grow while streaming")
    server.chunks.put(None)
    terminal.frame("finish commits without another key", lambda: body_start in transcript_text(terminal.screen.scrollback))
    terminal.editor("z")
    terminal.check(tail in terminal.transcript, "the last delta remains visible in the completed answer")
    # Let the second turn push the completed answer's last visible rows into native history
    # before resizing again. pyte clips visible rows on shrink instead of modeling host reflow.
    check_shell_history(terminal, original_scrollback, original_clears)
    terminal.pty.write("\x08")
    terminal.frame("clear the editor before the next turn", ready=lambda: any("› Ask SeekClaw" in row for row in terminal.rows))
    retry_row = check_retry(terminal, server)

    history = terminal.screen.scrollback
    submitted = [index for index, row in enumerate(history) if row == submitted_row]
    retry = [index for index, row in enumerate(history) if row == retry_row]
    terminal.check(len(submitted) == len(retry) == 1 and submitted[0] < retry[0],
                   "the two prompt boundaries occur exactly once in native scrollback")
    if len(submitted) == len(retry) == 1 and submitted[0] < retry[0]:
        actual = transcript_text(history[submitted[0] + 1:retry[0]])
        terminal.check(actual.count("共享前缀") == 2, "both legitimate identical paragraphs appear exactly once each")
        for anchor in (body_start, *deltas):
            terminal.check(actual.count(anchor) == 1, f"answer contains exactly one copy of {anchor!r}")
        expected += tail
        mismatch = next((index for index, pair in enumerate(zip(actual, expected)) if pair[0] != pair[1]),
                        min(len(actual), len(expected)))
        terminal.check(actual == expected,
                       "entire answer between the two submitted prompts matches in native scrollback "
                       f"(first difference at {mismatch}, actual {actual[mismatch:mismatch + 30]!r}, "
                       f"expected {expected[mismatch:mismatch + 30]!r}, lengths {len(actual)}/{len(expected)})")
    terminal.check(not any("Ask SeekClaw" in row or "to interrupt" in row or "Edit · /" in row or "› z" in row
                           for row in terminal.screen.scrollback),
                   "the placeholder, editor, status, and footer never enter native history")
    terminal.resize(80, 16, "grow while idle")
    check_subagent_progress(terminal, server)
    terminal.pty.write("k")
    terminal.frame("next input", lambda: "› zk" in terminal.rows)
    terminal.editor("zk")
    terminal.pty.write("\x08\x08/exit\r")
    terminal.frame("return to PowerShell", ready=lambda: "QA-PS-0>" in terminal.rows)
    terminal.check("QA-PS-0>" in terminal.rows, "the CLI exits successfully into the same interactive PowerShell")
    check_shell_history(terminal, original_scrollback, original_clears)


def check_redirected_output(terminal, server, executable, cwd, profile):
    server.chunks.put("Redirected plain answer")
    server.chunks.put(None)
    result = subprocess.run([str(executable), "chat", "--model", "mock/pty-test"],
                            cwd=cwd, env=dict(os.environ, USERPROFILE=str(profile), NO_PROXY="127.0.0.1"),
                            input=b"qa-redirected", capture_output=True, timeout=12)
    terminal.check(result.returncode == 0 and result.stdout.count(b"Redirected plain answer") == 1,
                   f"the redirected CLI exits successfully and writes the answer once: {result.stderr!r}")
    terminal.check(b"\x1b" not in result.stdout and b"\x1b" not in result.stderr,
                   "redirected output has no ANSI frame or cursor sequences")
    expect_request(terminal, server, "qa-redirected", "redirected chat")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--trace", type=Path, help="write raw VT output and viewport rows per frame")
    parser.add_argument("--stream-history", choices=("inline", "native"), default="inline",
                        help="inline (default) checks PageUp/PageDown during streaming and native history after "
                             "completion. The native diagnostic also requires native history during streaming and "
                             "is expected to fail under the current retry/rollback contract.")
    args = parser.parse_args()
    executable = args.executable.resolve(strict=True)
    if args.trace:
        args.trace.write_text("", encoding="utf-8")
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), MockProvider) as server, \
            tempfile.TemporaryDirectory(prefix="seekclaw-pty-") as directory:
        server.chunks = queue.Queue()
        server.requests = queue.Queue()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        root = Path(directory)
        profile = root / "profile"
        config = profile / ".seekclaw"
        config.mkdir(parents=True)
        cwd = root / "workspace"
        cwd.mkdir()
        (cwd / "fixture.txt").write_text("terminal smoke fixture\n", encoding="utf-8")
        (config / "cli-theme").write_text("dark\n", encoding="utf-8")
        (config / "config.json").write_text(json.dumps({
            "provider": "mock", "model": "pty-test", "routing": {"failoverEnabled": False,
                        "retry": {"maxAttempts": 2, "baseDelaySeconds": 0.2, "maxDelaySeconds": 0.6}},
            "providers": [{"id": "mock", "baseUrl": f"http://127.0.0.1:{server.server_port}/v1",
                           "apiKey": "fake", "models": [{"id": "pty-test", "contextWindow": 32768, "maxOutput": 1024}]}],
        }), encoding="utf-8")
        terminal = TerminalRun(executable, cwd, profile, args.trace)
        try:
            exercise(terminal, server, args.stream_history)
            check_redirected_output(terminal, server, executable, cwd, profile)
        finally:
            server.chunks.put(None)
            terminal.pty.close(force=True)
            server.shutdown()
    if terminal.failures:
        raise SystemExit(f"{len(terminal.failures)} ConPTY regression check(s) failed")
    print("Windows ConPTY interactive terminal regression checks passed")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    if os.name != "nt":
        raise SystemExit("This smoke test needs Windows ConPTY.")
    main()
