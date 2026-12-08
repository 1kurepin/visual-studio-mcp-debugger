"""Verify managed Freeze/Thaw on a dedicated local IIS test application."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import threading
import time
from urllib.parse import urlencode, urlsplit, urlunsplit
from urllib.request import build_opener, HTTPRedirectHandler, ProxyHandler, Request
import uuid
import xml.etree.ElementTree as ET


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Client:
    def __init__(self, args):
        self.instance = str(args.ide)
        self.sequence = 0
        self.replies = queue.Queue()
        self.process = subprocess.Popen(
            [str(args.shim), "--profile", "managed", "--cwd", str(args.solution.parent)],
            env=dict(os.environ, VSDBGMCP_DATA_DIR=str(args.data)),
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
        )
        threading.Thread(target=self.receive, daemon=True).start()
        try:
            self.request("initialize", {
                "protocolVersion": "2025-11-25", "capabilities": {},
                "clientInfo": {"name": "managed-iis-freeze-test", "version": "1"},
            })
            self.send({"method": "notifications/initialized"})
            tools = {t["name"]: t["inputSchema"]["properties"]
                     for t in self.request("tools/list", {})["tools"]}
            assert {"generation", "stopId", "frozen"} <= tools["freeze"].keys()
            assert "waitForStopId" in tools["debug_state"] and "expected" in tools["go"]
        except BaseException:
            self.close()
            raise

    def receive(self):
        try:
            for line in self.process.stdout:
                self.replies.put(json.loads(line))
        finally:
            self.replies.put(None)

    def send(self, message):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        self.process.stdin.flush()

    def begin(self, method, params):
        self.sequence += 1
        self.send({"id": self.sequence, "method": method, "params": params})
        return self.sequence

    def finish(self, request_id):
        deadline = time.monotonic() + 40
        while True:
            reply = self.replies.get(timeout=max(.01, deadline - time.monotonic()))
            if reply is None:
                raise RuntimeError("The test MCP client disconnected.")
            if reply.get("id") == request_id:
                if "error" in reply:
                    raise RuntimeError(reply["error"])
                return reply["result"]

    def request(self, method, params):
        return self.finish(self.begin(method, params))

    def begin_tool(self, name, **arguments):
        return self.begin("tools/call", {"name": name, "arguments": dict(arguments, instance=self.instance)})

    def finish_tool(self, request):
        result = self.finish(request)
        if result.get("isError"):
            raise RuntimeError(self.text(result))
        return result

    def call(self, name, **arguments):
        return self.finish_tool(self.begin_tool(name, **arguments))

    @staticmethod
    def text(result):
        return "\n".join(part["text"] for part in result["content"] if part["type"] == "text")

    def cut(self):
        self.process.kill()
        self.process.wait(timeout=5)

    def close(self):
        try:
            if self.process.poll() is None:
                self.process.stdin.close()
                try:
                    self.process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self.cut()
        finally:
            self.process.stdout.close()


def poll(read, accept, label, timeout=12):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = read()
        if accept(value):
            return value
        time.sleep(.15)
    raise AssertionError(f"Timed out observing {label}")


def process_start(pid):
    result = subprocess.check_output(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
         f"(Get-Process -Id {pid} -ErrorAction Stop).StartTime.ToUniversalTime().ToString('o')"],
        text=True, timeout=12,
    )
    return datetime.fromisoformat(result.strip().replace("Z", "+00:00"))


def verify_worker(args, start):
    appcmd = Path(os.environ["SystemRoot"]) / "System32/inetsrv/appcmd.exe"
    selector = f"/apppool.name:{args.pool}"
    workers = ET.fromstring(subprocess.check_output([appcmd, "list", "wp", selector, "/xml"], timeout=12))
    applications = ET.fromstring(subprocess.check_output([appcmd, "list", "app", selector, "/xml"], timeout=12))
    assert [int(worker.attrib["WP.NAME"]) for worker in workers] == [args.worker], "IIS worker changed."
    assert len(applications) == 1, "Use a dedicated IIS pool with one test application."
    assert process_start(args.worker) == start, "IIS worker lifetime changed."


def http(args, label):
    nonce = f"{label}-{uuid.uuid4().hex}"
    url = urlsplit(args.url)
    query = "&".join(filter(None, (url.query, urlencode({"freezeProbe": nonce}))))
    request = Request(urlunsplit(url._replace(query=query)),
                      headers={"Connection": "close", "Cache-Control": "no-cache"})
    started = time.monotonic()
    with build_opener(ProxyHandler({}), NoRedirect()).open(request, timeout=65) as response:
        payload = response.read(500_000)
        assert response.status == 200 and args.marker.encode() in payload, "Unexpected test response."
        ended = time.monotonic()
        return {"request": nonce, "status": 200, "finished": ended, "elapsedMs": round((ended - started) * 1000)}


def run_case(args, observe, owner, worker_start, disconnect):
    owned_breakpoint = None
    setting_breakpoint = False
    attached = False
    target = None
    request = None
    source_location = f"{args.source}:{args.line}".casefold()

    def state(client=observe, **params):
        snapshot = client.call("debug_state", **params)["structuredContent"]
        if snapshot["mode"] in ("break", "run"):
            processes = snapshot["processes"]
            assert [row["pid"] for row in processes] == [args.worker]
            assert processes[0]["isDebugged"] and not processes[0]["isRemote"]
            if execution := snapshot.get("execution"):
                started = datetime.fromisoformat(execution["processStartedUtc"].replace("Z", "+00:00"))
                assert execution["pid"] == args.worker and abs((started - worker_start).total_seconds()) < .01
        return snapshot

    def mode(value):
        return poll(state, lambda s: s["mode"] == value and (value != "break" or s.get("execution")), value)

    def points():
        return Client.text(observe.call("bp_list"))

    def breakpoint_id(bound=True):
        for line in points().splitlines():
            if source_location not in line.casefold():
                continue
            marker = r"bound" if bound else r"(?:bound|UNBOUND)"
            match = re.match(rf"^#(\d+)\s+on\s+{marker}\b", line)
            if match:
                return int(match[1])
        return None

    def hold(bucket, states):
        def find():
            snapshot = state(stopId=target["stopId"])
            return next((row for row in snapshot["threadFreezes"][bucket]
                         if all(row.get(key) == value for key, value in target.items())), None)
        return poll(find, lambda row: row and row["state"] in states, f"hold state {states}")

    def cleanup():
        snapshot = state()
        if snapshot["mode"] == "design":
            return
        assert snapshot["mode"] in ("run", "break"), "Debugger state is unknown."
        if setting_breakpoint and (point := owned_breakpoint or breakpoint_id(False)):
            observe.call("bp_remove", id=point)
        if snapshot["threadFreezes"]["activeCount"]:
            assert target and snapshot["threadFreezes"]["activeCount"] == 1
            if snapshot["mode"] == "run":
                observe.call("pause")
                mode("break")
            if owner.process.poll() is None:
                owner.call("freeze", **target, frozen=False)
            hold("recent", {"released", "lost"})
        if state()["mode"] == "break":
            observe.call("go", expected=mode("break")["execution"])
        mode("run")
        observe.call("detach", pid=args.worker)
        mode("design")

    verify_worker(args, worker_start)
    initial = mode("design")
    assert not initial.get("buildBusy") and not initial["threadFreezes"]["activeCount"]
    assert state(owner)["mode"] == "design"
    assert "No breakpoints" in points(), "Use a clean experimental Visual Studio profile."
    with ThreadPoolExecutor(max_workers=1) as executor:
        try:
            attached = True
            observe.call("attach", pid=args.worker)
            generation = mode("run")["sessionGeneration"]
            http(args, "warm")
            if args.module:
                observe.call("wait", **{"for": "module:" + args.module, "timeoutSeconds": 8})
            setting_breakpoint = True
            observe.call("bp_set", file=str(args.source), line=args.line, requestId=uuid.uuid4().hex)
            owned_breakpoint = poll(breakpoint_id, bool, "bound source breakpoint")
            wait = owner.begin_tool("wait", timeoutSeconds=20, structured=True)
            request = executor.submit(http, args, "original")
            result = owner.finish_tool(wait)
            event = next(json.loads(p["text"]) for p in reversed(result["content"]) if p["text"].startswith("{"))
            stop = event["stop"]
            assert stop["Pid"] == args.worker and stop["BreakpointId"] == owned_breakpoint
            assert Path(stop["Frame"]["File"]).resolve() == args.source and stop["Frame"]["Line"] == args.line
            first = state(owner, waitForStopId=stop["StopId"])
            assert first["stopVerification"] == "matched" and first["sessionGeneration"] == generation
            target = {"pid": args.worker, "generation": generation, "thread": stop["ThreadId"], "stopId": stop["StopId"]}
            observe.call("bp_remove", id=owned_breakpoint)
            assert "No breakpoints" in points()
            owned_breakpoint, setting_breakpoint = None, False
            owner.call("freeze", **target, frozen=True)
            assert f'{target["thread"]}(managed hold)' in Client.text(observe.call("threads", depth=1))
            owner.call("go", expected=first["execution"])
            mode("run")
            parallel = http(args, "parallel")
            hold("active", {"tracked"})
            assert not request.done(), "The original request finished while its thread was held."
            pending = None
            if disconnect:
                owner.cut()
                pending = hold("active", {"recovering", "awaiting-break"})["state"]
                assert not request.done()
            observe.call("pause")
            mode("break")
            if not disconnect:
                owner.call("freeze", **target, frozen=False)
            released = hold("recent", {"released"})
            assert released["remainingSuspendCount"] == 0 and not request.done()
            observe.call("go", expected=mode("break")["execution"])
            original = request.result(timeout=14)
            assert original["finished"] > parallel["finished"]
            assert mode("run")["threadFreezes"]["activeCount"] == 0
            detach = time.monotonic()
            assert original["finished"] < detach
            observe.call("detach", pid=args.worker)
            attached = False
            assert mode("design")["threadFreezes"]["activeCount"] == 0 and "No breakpoints" in points()
            verify_worker(args, worker_start)
            return {"case": "disconnect" if disconnect else "explicit-thaw", "worker": args.worker,
                    "original": original, "parallel": parallel, "pendingRecovery": pending, "released": released,
                    "detachRequested": detach, "postDetach": http(args, "post-detach")}
        except BaseException:
            if attached:
                cleanup()
            raise


def main():
    if not __debug__:
        raise SystemExit("Run this smoke test without Python's optimization flag.")
    parser = argparse.ArgumentParser(description=__doc__)
    for path in ("shim", "data", "solution", "source", "output"):
        parser.add_argument("--" + path, type=Path, required=True)
    for field in ("ide", "worker", "line"):
        parser.add_argument("--" + field, type=int, required=True)
    for field in ("pool", "url", "marker"):
        parser.add_argument("--" + field, required=True)
    parser.add_argument("--module", help="Optional expected managed module basename or prefix.")
    args = parser.parse_args()
    for field in ("shim", "data", "solution", "source"):
        setattr(args, field, getattr(args, field).resolve(strict=True))
    if os.name != "nt" or min(args.ide, args.worker, args.line) < 1:
        parser.error("Use Windows and provide positive IDE, worker and breakpoint identifiers.")
    url = urlsplit(args.url)
    if (url.scheme not in ("http", "https") or url.hostname not in ("localhost", "127.0.0.1", "::1")
            or url.username or url.password or url.fragment or not args.marker):
        parser.error("Use an exact loopback test URL and a nonempty public response marker.")
    discovery = args.data / f"inst-{args.ide}.json"
    assert list(args.data.glob("inst-*.json")) == [discovery], "Use an isolated discovery directory."
    record = {key.lower(): value for key, value in json.loads(discovery.read_text(encoding="utf-8-sig")).items()}
    workspace = {key.lower(): value for key, value in record["workspace"].items()}
    assert record["pid"] == args.ide and record["elevated"] and record["contract"] >= 17
    assert Path(workspace["file"]).resolve() == args.solution, "Selected IDE has a different solution."
    start = process_start(args.worker)
    http(args, "preflight")
    with args.output.open("x", encoding="utf-8") as evidence:
        for disconnect in (False, True):
            clients = []
            try:
                clients.append(Client(args))
                clients.append(Client(args))
                evidence.write(json.dumps(run_case(args, *clients, start, disconnect)) + "\n")
                evidence.flush()
            finally:
                for client in reversed(clients):
                    client.close()


if __name__ == "__main__":
    main()
