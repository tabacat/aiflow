#!/usr/bin/env python3
"""End-to-end test: the server behind nginx (TLS) and a real aiflow node in docker compose.

    python3 dotnet/e2e/run.py

Needs Docker with compose v2 and Python 3.10+ (standard library only). Compose builds both images together from the
repository root: the server (dotnet/Dockerfile) and the node (dotnet/e2e/node/Dockerfile), both of the working tree.
E2E_PORT changes the host port of nginx (default 8443; in GitHub Actions a free port); E2E_KEEP=1 leaves the
containers and the node image for a look around (clean up with `docker compose -p aiflow-e2e down -v --rmi local`
and `docker image rm aiflow-e2e-node`). The network takes a /24 that no Docker network on the host uses.
In GitHub Actions the compose project is named after the run, so that parallel runs on one Docker host do not
share containers, ports, networks or images. Exit code 0: every step passed.
"""
from __future__ import annotations

import base64
import hashlib
import http.cookiejar
import ipaddress
import json
import os
import re
import socket
import ssl
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import zlib
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent
E2E = ROOT / "e2e"
WORK = E2E / ".work"
IN_CI = bool(os.environ.get("GITHUB_RUN_ID"))
PROJECT = (f"aiflow-e2e-{os.environ['GITHUB_RUN_ID']}-{os.environ.get('GITHUB_RUN_ATTEMPT') or '1'}"
           if IN_CI else "aiflow-e2e")
COMPOSE = ["docker", "compose", "-f", str(E2E / "docker-compose.yml"), "-p", PROJECT]
# The node image has an explicit name (the certs service runs it too), so `down --rmi local` keeps it: removed below.
NODE_IMAGE = f"{PROJECT}-node"
SUBNET_POOL = ipaddress.ip_network("10.213.0.0/16")  # the /24 of the test network is picked from it
ORIGIN = "https://aiflow.test"  # what the node signs; equals Aiflow__PublicOrigin of the server
NODE_NAME = "e2e-node"
USER = "e2e"
CHAT = "opencode-0000e2e0"  # the session that write_session() prepares
NET: dict[str, str] = {}  # E2E_SUBNET, E2E_SERVER_IP, E2E_NODE_IP for docker-compose.yml


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


PORT = int(os.environ.get("E2E_PORT") or 0) or (free_port() if IN_CI else 8443)
BASE = f"https://localhost:{PORT}"  # join_test_network() changes it in a containerized runner
JOINED: str | None = None  # the container that joined the test network


class StepFailed(Exception):
    pass


class ActionRefused(StepFailed):
    """The node ran the action and answered with an error."""


def log(text: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {text}", flush=True)


def docker_subnets() -> list[ipaddress.IPv4Network]:
    """The IPv4 subnets of every Docker network on the host."""
    ids = subprocess.run(["docker", "network", "ls", "-q"], capture_output=True, text=True).stdout.split()
    if not ids:
        return []
    out = subprocess.run(["docker", "network", "inspect", "--format", "{{range .IPAM.Config}}{{.Subnet}} {{end}}", *ids],
                         capture_output=True, text=True).stdout
    subnets = []
    for token in out.split():
        try:
            subnet = ipaddress.ip_network(token, strict=False)
        except ValueError:
            continue
        if subnet.version == 4:
            subnets.append(subnet)
    return subnets


def pick_subnet(skip: tuple[str, ...] = ()) -> None:
    """Takes a /24 of SUBNET_POOL that overlaps no Docker network; the start point depends on the project name."""
    used = docker_subnets()
    candidates = list(SUBNET_POOL.subnets(new_prefix=24))
    start = zlib.crc32(PROJECT.encode("utf-8")) % len(candidates)
    for i in range(len(candidates)):
        subnet = candidates[(start + i) % len(candidates)]
        if str(subnet) in skip or any(subnet.overlaps(u) for u in used):
            continue
        NET.update(E2E_SUBNET=str(subnet), E2E_SERVER_IP=str(subnet[10]), E2E_NODE_IP=str(subnet[20]),
                   E2E_PROXY_IP=str(subnet[30]))
        log(f"network {subnet}")
        return
    raise StepFailed(f"every /24 of {SUBNET_POOL} overlaps a Docker network on this host")


def node_no_proxy() -> str:
    """NO_PROXY of the node: the test host goes directly to nginx, the rest keeps the runner's proxy and its list."""
    own = os.environ.get("NO_PROXY") or os.environ.get("no_proxy") or ""
    hosts = [urllib.parse.urlsplit(ORIGIN).hostname, "localhost", "127.0.0.1"]
    return ",".join(hosts + [h.strip() for h in own.split(",") if h.strip() and h.strip() not in hosts])


def compose(*args: str, check: bool = True, capture: bool = True, timeout: float = 120) -> subprocess.CompletedProcess:
    env = dict(os.environ, E2E_PORT=str(PORT), E2E_NODE_IMAGE=NODE_IMAGE, E2E_NO_PROXY=node_no_proxy(), **NET)
    p = subprocess.run([*COMPOSE, *args], env=env, text=True, encoding="utf-8", errors="replace",
                       capture_output=capture, timeout=timeout)
    if check and p.returncode != 0:
        out = ((p.stdout or "") + (p.stderr or "")).strip()
        raise StepFailed(f"docker compose {' '.join(args)} exited {p.returncode}:\n{out[-3000:]}")
    return p


def node_cli(*args: str, check: bool = True) -> subprocess.CompletedProcess:
    """The plugin CLI inside the node container, in the stub project."""
    return compose("exec", "-T", "node", "aiflow", *args, check=check, timeout=60)


def node_json(*args: str) -> Any:
    out = node_cli(*args).stdout
    try:
        return json.loads(out)
    except ValueError as e:
        raise StepFailed(f"aiflow {' '.join(args)} did not print JSON: {out[:500]}") from e


def wait_for(what: str, probe, timeout: float, interval: float = 1.0):
    """Polls probe() until it returns a truthy value; a deadline names the step that failed."""
    deadline = time.monotonic() + timeout
    last = None
    while True:
        try:
            value = probe()
            if value:
                return value
            last = None
        except (StepFailed, OSError, urllib.error.URLError) as e:
            last = e
        if time.monotonic() >= deadline:
            raise StepFailed(f"timed out after {timeout:.0f} s waiting for {what}" + (f" (last error: {last})" if last else ""))
        time.sleep(interval)


class Api:
    """The user API through nginx, with the cookie session and the antiforgery token, like the panel."""

    def __init__(self, cafile: Path):
        self.ctx = ssl.create_default_context(cafile=str(cafile))
        self.jar = http.cookiejar.CookieJar()
        # ProxyHandler({}): the test server is local, a proxy from the environment (a runner's HTTPS_PROXY) must not
        # carry these requests.
        self.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}),
            urllib.request.HTTPSHandler(context=self.ctx), urllib.request.HTTPCookieProcessor(self.jar))
        self.token: str | None = None

    def call(self, method: str, path: str, body=None, timeout: float = 30) -> tuple[int, Any]:
        data = None if body is None else json.dumps(body).encode("utf-8")
        headers = {"Accept": "application/json"}
        if data is not None:
            headers["Content-Type"] = "application/json"
        if method != "GET" and self.token:
            headers["X-Aiflow-Token"] = self.token
        req = urllib.request.Request(BASE + path, data=data, method=method, headers=headers)
        try:
            with self.opener.open(req, timeout=timeout) as r:
                raw = r.read()
                status = r.status
        except urllib.error.HTTPError as e:
            raw, status = e.read(), e.code
        try:
            parsed = json.loads(raw) if raw else None
        except ValueError:
            parsed = raw.decode("utf-8", "replace")[:300]
        return status, parsed

    def upload(self, project: str, data: bytes) -> str:
        """The id of a file for a message of the project. The body is the raw file, as the panel sends it."""
        url = f"{BASE}/api/files?project={urllib.parse.quote(project, safe='')}"
        headers = {"Content-Type": "application/octet-stream", "X-Aiflow-Token": self.token or ""}
        try:
            with self.opener.open(urllib.request.Request(url, data=data, method="POST", headers=headers), timeout=120) as r:
                return json.loads(r.read())["file"]
        except urllib.error.HTTPError as e:
            raise StepFailed(f"POST /api/files answered {e.code}: {e.read()[:300]!r}") from e

    def text(self, path: str) -> tuple[str, str]:
        """The content type and the whole text of a page or a file; anything but 200 fails the step."""
        try:
            with self.opener.open(BASE + path, timeout=30) as r:
                return r.headers.get("Content-Type") or "", r.read().decode("utf-8")
        except urllib.error.HTTPError as e:
            raise StepFailed(f"GET {path} answered {e.code}") from e

    def expect(self, method: str, path: str, body=None, statuses=(200,), timeout: float = 30) -> Any:
        status, data = self.call(method, path, body, timeout)
        if status not in statuses:
            raise StepFailed(f"{method} {path} answered {status}, expected {statuses}: {data}")
        return data

    def action(self, project: str, action: str, **fields) -> Any:
        """POST /api/action; a 202 is followed through GET /api/commands/<id> until the command is final."""
        status, data = self.call("POST", "/api/action", {"project": project, "action": action, **fields}, timeout=40)
        if status == 200:
            return data
        if status == 400 and isinstance(data, dict):
            raise ActionRefused(f"action {action} answered {status}: {data}")
        if status == 202 and isinstance(data, dict) and data.get("command"):
            command = data["command"]

            def done():
                c = self.expect("GET", f"/api/commands/{command}")
                if c["status"] in ("queued", "delivered"):
                    return None
                return c

            c = wait_for(f"command {action} ({command}) to finish", done, 120, 2)
            result = c.get("result") or {}
            if c["status"] != "done" or not result.get("ok"):
                raise ActionRefused(f"action {action} ended as {c['status']}: {result}")
            return result.get("data") or {"ok": True}
        raise StepFailed(f"action {action} answered {status}: {data}")

    def project(self, node_id: str) -> dict | None:
        state = self.expect("GET", "/api/state")
        for p in state.get("projects") or []:
            if str(p.get("key", "")).startswith(node_id + "/"):
                return p
        return None

    def server_now(self) -> str:
        return self.expect("GET", "/api/state")["now"]


class PageSocket:
    """The WebSocket of a page to /api/live through nginx: JSON text messages, without extensions."""

    def __init__(self, api: Api):
        url = urllib.parse.urlsplit(BASE)
        raw = socket.create_connection((url.hostname, url.port or 443), timeout=30)
        self.sock = api.ctx.wrap_socket(raw, server_hostname=url.hostname)
        self.data = b""
        cookies = "; ".join(f"{c.name}={c.value}" for c in api.jar)
        self.sock.sendall("\r\n".join([
            "GET /api/live HTTP/1.1", f"Host: {url.netloc}", f"Origin: {ORIGIN}", f"Cookie: {cookies}", "Connection: Upgrade",
            "Upgrade: websocket", "Sec-WebSocket-Version: 13",
            "Sec-WebSocket-Key: " + base64.b64encode(os.urandom(16)).decode(), "", ""]).encode())
        while b"\r\n\r\n" not in self.data:
            self._read()
        head, self.data = self.data.split(b"\r\n\r\n", 1)
        if not head.startswith(b"HTTP/1.1 101 "):
            raise StepFailed(f"GET /api/live was not upgraded: {head.decode('utf-8', 'replace')[:300]}")

    def _read(self) -> None:
        part = self.sock.recv(65536)
        if not part:
            raise StepFailed("the server closed the page socket")
        self.data += part

    def _take(self, count: int) -> bytes:
        while len(self.data) < count:
            self._read()
        part, self.data = self.data[:count], self.data[count:]
        return part

    def _frame(self, opcode: int, payload: bytes) -> None:
        mask = os.urandom(4)
        size = struct.pack("!B", 0x80 | len(payload)) if len(payload) < 126 else struct.pack("!BH", 0x80 | 126, len(payload))
        self.sock.sendall(bytes([0x80 | opcode]) + size + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(payload)))

    def send(self, message: dict) -> None:
        self._frame(1, json.dumps(message).encode("utf-8"))

    def next(self, kind: str, timeout: float = 30) -> dict:
        """The next message of the type `kind`; the ones before it are skipped."""
        deadline = time.monotonic() + timeout
        text = b""
        while True:
            self.sock.settimeout(max(0.1, deadline - time.monotonic()))
            try:
                first, size = self._take(2)
                if size == 126:
                    size = struct.unpack("!H", self._take(2))[0]
                elif size == 127:
                    size = struct.unpack("!Q", self._take(8))[0]
                payload = self._take(size)
            except TimeoutError as e:
                raise StepFailed(f"no message `{kind}` on the page socket in {timeout:.0f} s") from e
            opcode = first & 15
            if opcode == 8:
                raise StepFailed("the server closed the page socket")
            if opcode == 9:
                self._frame(10, payload)
            elif opcode in (0, 1):
                text += payload
                if first & 0x80:
                    message, text = json.loads(text), b""
                    if message.get("type") == kind:
                        return message

    def close(self) -> None:
        self.sock.close()


def write_session(sid: str) -> None:
    """A session of the stub project that nobody runs: its record and an empty log, as the service keeps them."""
    record = {"sid": sid, "tool": "opencode", "runner": "holder", "format": "aiflow-events/1", "root": "/work/webshop",
              "cwd": "/work/webshop", "status": "idle"}
    compose("exec", "-T", "node", "sh", "-c",
            'dir="$HOME/.aiflow/sessions/hosted"; mkdir -p "$dir"; printf "%s" "$2" > "$dir/$1.json"; : > "$dir/$1.jsonl"',
            "sh", sid, json.dumps(record))


def write_event(sid: str, seq: int, text: str) -> None:
    """One more event at the end of the log of the session."""
    event = {"v": 1, "seq": seq, "at": "2026-12-01T10:00:00Z", "turn": 1, "kind": "text", "id": f"p{seq}", "text": text}
    compose("exec", "-T", "node", "sh", "-c", 'printf "%s\\n" "$2" >> "$HOME/.aiflow/sessions/hosted/$1.jsonl"',
            "sh", sid, json.dumps(event))


def follow(api: Api, key: str, sid: str, after: int) -> PageSocket:
    page = PageSocket(api)
    page.send({"type": "chat", "sub": 1, "project": key, "sid": sid, "after": after})
    return page


def expect_events(message: dict, *expected: tuple[int, str]) -> None:
    got = [(e.get("seq"), e.get("text")) for e in message.get("events") or []]
    if got != list(expected):
        raise StepFailed(f"events of the chat: {got}, expected {list(expected)}")


def send_file(api: Api, key: str) -> None:
    """A file just under the limit of 10 MB goes through nginx to the disk of the node, and leaves the server.

    The node image has no agent, so the message itself cannot reach one: only the file is checked."""
    data = os.urandom(10 * 1024 * 1024 - 1000)
    file = api.upload(key, data)
    message = {"sid": CHAT, "text": "look at this", "files": [{"id": file, "name": "trace.bin"}]}
    try:
        api.action(key, "session_send", value=message)
    except ActionRefused as e:
        log(f"no agent took the message, as expected: {e}")
    saved = compose("exec", "-T", "node", "sh", "-c", 'sha256sum "$HOME/.aiflow/sessions/files/$1"/*', "sh", CHAT).stdout.split()
    if len(saved) != 2 or saved[0] != hashlib.sha256(data).hexdigest():
        raise StepFailed(f"the node should have one file with the bytes of the upload: {saved}")
    message["text"] = "once more"
    status, answer = api.call("POST", "/api/action", {"project": key, "action": "session_send", "value": message})
    if status != 410:
        raise StepFailed(f"the server should have no file after the node took it, but it answered {status}: {answer}")
    log(f"a file of {len(data)} bytes is on the disk of the node and not on the server")


def node_requests() -> int:
    """How many /node/v2/ requests the node made so far, by the nginx access log."""
    log_text = compose("exec", "-T", "proxy", "cat", "/var/log/nginx/e2e-access.log").stdout
    node_ip = NET["E2E_NODE_IP"]
    return sum(1 for line in log_text.splitlines() if line.startswith(node_ip + " ") and "/node/v2/" in line)


def start_services() -> None:
    """docker compose up; when the network was not created (another run took the subnet meanwhile), another subnet."""
    up = ("up", "-d", "--build")
    for attempt in range(3):
        if compose(*up, check=False, capture=False, timeout=1800).returncode == 0:
            return
        network = subprocess.run(["docker", "network", "inspect", f"{PROJECT}_e2e"], capture_output=True)
        if network.returncode == 0 or attempt == 2:
            raise StepFailed(f"docker compose {' '.join(up)} failed (its output is above)")
        log(f"the network on {NET['E2E_SUBNET']} was not created: trying another subnet")
        compose("down", "-v", "--remove-orphans", check=False)
        pick_subnet(skip=(NET["E2E_SUBNET"],))


def own_container() -> str | None:
    """This process's container when it runs in a container of the same Docker daemon (a containerized runner
    with the Docker socket), else None. Docker sets the container hostname; on a plain host it names no container."""
    name = socket.gethostname()
    p = subprocess.run(["docker", "container", "inspect", "--format", "{{.Id}}", name], capture_output=True, text=True)
    if p.returncode != 0:
        return None
    return p.stdout.strip() or None


def join_test_network() -> None:
    """In a container, the published port is on the daemon's host: join the test network and call nginx directly."""
    global BASE, JOINED
    container = own_container()
    if not container:
        return
    p = subprocess.run(["docker", "network", "connect", f"{PROJECT}_e2e", container], capture_output=True, text=True)
    if p.returncode != 0:
        raise StepFailed(f"docker network connect {PROJECT}_e2e {container[:12]}: {p.stderr.strip()}")
    JOINED = container
    BASE = f"https://{NET['E2E_PROXY_IP']}"
    proxies = sorted(k for k in os.environ if k.lower() in ("http_proxy", "https_proxy", "all_proxy"))
    log(f"running in container {container[:12]}: joined the test network, nginx at {BASE}"
        + (f" (ignoring {', '.join(proxies)})" if proxies else ""))


def leave_test_network() -> None:
    if JOINED:
        subprocess.run(["docker", "network", "disconnect", "-f", f"{PROJECT}_e2e", JOINED], capture_output=True)


def step(n: int, title: str) -> None:
    log(f"step {n}: {title}")


def check_panel(api: Api) -> None:
    """The signed-in user gets the panel page, and the script and the style that it names come from the image too."""
    kind, page = api.text("/")
    files = re.findall(r'(?:src|href)="(/assets/[^"]+\.(?:js|css))"', page)
    if not kind.startswith("text/html") or "__AIFLOW_" in page or {f.rsplit(".", 1)[1] for f in files} != {"js", "css"}:
        raise StepFailed(f"GET / is not the panel page ({kind}, files {files}): {page[:500]}")
    for file in files:
        kind, text = api.text(file)
        if not kind.startswith("text/javascript" if file.endswith(".js") else "text/css") or not text:
            raise StepFailed(f"GET {file} answered {kind} with {len(text)} characters")
    log(f"the panel page and {len(files)} files of it")


def scenario() -> None:
    log(f"building and starting the services (project {PROJECT}, port {PORT}, node image {NODE_IMAGE})")
    start_services()
    join_test_network()

    WORK.mkdir(exist_ok=True)
    cafile = WORK / "ca.crt"
    wait_for("the CA certificate in the proxy", lambda: compose("cp", "proxy:/certs/ca.crt", str(cafile)) and cafile.is_file(), 60, 2)
    api = Api(cafile)

    def healthy():
        status, _ = api.call("GET", "/healthz", timeout=5)
        return status == 200

    wait_for("GET /healthz through nginx", healthy, 180, 2)

    log("test sign-in")
    api.expect("POST", "/e2e/login", {"user": USER, "groups": ["aiflow"]}, statuses=(204,))
    session = api.expect("GET", "/api/session")
    if session.get("user") != USER or not session.get("token"):
        raise StepFailed(f"GET /api/session after the test sign-in: {session}")
    api.token = session["token"]
    check_panel(api)

    step(1, "a one-time code from the server, and aiflow node join with it")
    pairing = api.expect("POST", "/api/nodes/pairings")
    if pairing.get("origin") != ORIGIN or not re.fullmatch(r"(?:[0-9A-Z]{4}-){3}[0-9A-Z]{4}", pairing.get("code") or ""):
        raise StepFailed(f"POST /api/nodes/pairings answered no code for {ORIGIN}: {sorted(pairing)}")
    state = api.expect("GET", f"/api/nodes/pairings/{pairing['id']}")
    if state != {"status": "waiting"}:
        raise StepFailed(f"a new code should wait: {state}")
    p = node_cli("node", "join", ORIGIN, "--code", pairing["code"], "--name", NODE_NAME, check=False)
    if p.returncode != 0:
        raise StepFailed(f"aiflow node join exited {p.returncode}:\n{p.stdout}{p.stderr}")
    node_id = next((line.split(":", 1)[1].strip() for line in p.stdout.splitlines() if line.startswith("node_id:")), "")
    if not node_id:
        raise StepFailed(f"aiflow node join printed no node_id:\n{p.stdout}")

    step(2, "both sides are connected at once, and the code is used")
    status = node_json("node", "status", "--json")
    if status.get("status") != "approved" or status.get("node_id") != node_id:
        raise StepFailed(f"node status after join should be approved for {node_id}: {status}")
    state = api.expect("GET", f"/api/nodes/pairings/{pairing['id']}")
    mine = state.get("node") or {}
    if state.get("status") != "used" or (mine.get("id"), mine.get("name"), mine.get("status")) != (node_id, NODE_NAME, "approved"):
        raise StepFailed(f"the code should be used by {node_id} named {NODE_NAME}: {state}")
    again = node_cli("node", "join", ORIGIN, "--code", pairing["code"], "--new-key", check=False)
    if again.returncode == 0:
        raise StepFailed("a second computer joined with the used code")
    if node_json("node", "status", "--json").get("node_id") != node_id:
        raise StepFailed("a refused join changed the node")

    step(3, "the snapshot appears in /api/state")
    project = wait_for("the node's project in GET /api/state", lambda: api.project(node_id), 60)
    key = project["key"]
    if project.get("name") != "webshop" or (project.get("node") or {}).get("name") != NODE_NAME:
        raise StepFailed(f"unexpected project in /api/state: name={project.get('name')} node={project.get('node')}")
    log(f"project {key}")

    step(4, "pause through /api/action, and the node's queue is paused")
    api.action(key, "pause")
    queue = node_json("status", "--json")
    if not queue.get("paused"):
        raise StepFailed(f"aiflow status --json on the node does not show a paused queue: paused={queue.get('paused')}")
    wait_for("paused in the next snapshot", lambda: (api.project(node_id) or {}).get("paused"), 60)

    step(5, "enqueue, and the task appears in the snapshot")
    result = api.action(key, "enqueue", value={"title": "E2E smoke task", "text": "Created by the end-to-end test."})
    task_id = result.get("id") if isinstance(result, dict) else None
    if not task_id:
        raise StepFailed(f"enqueue returned no task id: {result}")

    def task_in_snapshot():
        p = api.project(node_id) or {}
        return any(t.get("id") == task_id for t in p.get("tasks") or [])

    wait_for(f"task {task_id} in the snapshot", task_in_snapshot, 60)
    log(f"task {task_id} is in the snapshot")

    step(6, "a chat of a session: its history, a new event over the WebSockets, and a file of a message")
    wait_for("the chat socket of the node", lambda: ((api.project(node_id) or {}).get("node") or {}).get("live"), 60)
    write_session(CHAT)
    write_event(CHAT, 1, "hello")
    write_event(CHAT, 2, "see /work/webshop/README.md")
    history = api.expect("GET", f"/api/session/{CHAT}/history?project={urllib.parse.quote(key, safe='')}")
    expect_events(history, (1, "hello"), (2, "see <project>/README.md"))
    page = follow(api, key, CHAT, after=2)
    page.next("session")  # the node follows the log now: the next event is a live one
    write_event(CHAT, 3, "live")
    expect_events(page.next("events"), (3, "live"))
    page.close()
    log("the history and the new event came through nginx")
    send_file(api, key)

    step(7, "stop the server: the node keeps running queue passes")
    stopped_at = api.server_now()
    before = node_json("node", "status", "--json")
    compose("stop", "server")
    try:
        still_up = api.call("GET", "/healthz", timeout=10)[0] == 200
    except OSError:
        still_up = False
    if still_up:
        raise StepFailed("the server still answers after docker compose stop server")
    start_passes = int(before.get("passes") or 0)

    def passes_advanced():
        s = node_json("node", "status", "--json")
        return int(s.get("passes") or 0) >= start_passes + 2 and s.get("last_pass_at") != before.get("last_pass_at")

    wait_for("two more queue passes on the node while the server is stopped", passes_advanced, 90, 2)
    log("the node made queue passes without the server")

    step(8, "start the server: the node reconnects")
    compose("start", "server")
    wait_for("GET /healthz after the server start", healthy, 120, 2)

    def reconnected():
        p = api.project(node_id) or {}
        node = p.get("node") or {}
        return node.get("online") and str(node.get("snapshot_at") or "") > stopped_at

    wait_for("a new snapshot from the node after the server start", reconnected, 150, 2)
    log("the node reconnected and sent a new snapshot")

    wait_for("the chat socket of the node after the server start",
             lambda: ((api.project(node_id) or {}).get("node") or {}).get("live"), 60)
    write_event(CHAT, 4, "after the restart")
    page = follow(api, key, CHAT, after=3)
    expect_events(page.next("events"), (4, "after the restart"))
    page.close()
    log("the chat goes on after the restart")

    step(9, "revoke the node: the node gets revoked and stops connecting")
    revoked = api.expect("POST", f"/api/nodes/{node_id}/revoke")
    if revoked.get("status") != "revoked":
        raise StepFailed(f"revoke answered {revoked}")
    wait_for("node status revoked on the node",
             lambda: node_json("node", "status", "--json").get("status") == "revoked", 90)
    # A long-poll that was already open may still finish: nginx logs it at its end, up to AIFLOW_NODE_WAIT (5 s in
    # docker-compose.yml) after the revoke. Wait past it with a margin before counting.
    time.sleep(10)
    count = node_requests()
    log(f"watching the nginx log for 30 s ({count} node requests so far)")
    time.sleep(30)
    later = node_requests()
    if later != count:
        raise StepFailed(f"the revoked node still connects: {later - count} /node/v2/ requests in 30 s")
    log("the revoked node makes no more requests")


def main() -> int:
    ok = False
    started = time.monotonic()
    try:
        pick_subnet()
        compose("down", "-v", "--remove-orphans", check=False)
        scenario()
        ok = True
        log(f"PASSED in {time.monotonic() - started:.0f} s")
    except StepFailed as e:
        log(f"FAILED: {e}")
    except Exception as e:  # noqa: BLE001 — any crash is a failure with the logs below
        log(f"FAILED with {type(e).__name__}: {e}")
    finally:
        if not ok:
            print("\n===== docker compose logs =====", flush=True)
            compose("logs", "--no-color", "--timestamps", check=False, capture=False)
        leave_test_network()  # before `down`: a network with a foreign endpoint is not removed
        if os.environ.get("E2E_KEEP") == "1":
            log("E2E_KEEP=1: the containers keep running")
        else:
            # --rmi local: the server image is named after the project; a run-named project would leave one per run.
            compose("down", "-v", "--remove-orphans", "--rmi", "local", check=False)
            subprocess.run(["docker", "image", "rm", "-f", NODE_IMAGE], capture_output=True)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
