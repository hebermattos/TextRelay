"""Verify the default Compose stack on a Linux Docker host, without sending SMS."""
import csv
import io
import json
import os
import subprocess
import time
import urllib.error
import urllib.request

INITIALIZERS = {"backup-init", "db-init", "provider-init"}
REQUIRED = INITIALIZERS | {
    "postgres", "postgres-backup", "redis", "rabbitmq-1", "rabbitmq-2",
    "rabbitmq-3", "rabbitmq-lb", "clickstack", "otel-collector",
    "hyperdx-auth", "api-1", "api-2", "haproxy", "worker", "ui",
}
QUEUES = {"sms.send", "sms.alert.evaluation", "sms.alert.rule-evaluation",
          "sms.reporting.overview"}


def command(*args):
    return subprocess.check_output(args, text=True, timeout=20, stderr=subprocess.DEVNULL)


def http(url):
    with urllib.request.urlopen(url, timeout=5) as response:
        if response.status != 200:
            raise RuntimeError(f"HTTP {response.status}")
        return response.read()


def check_services():
    services = set(command("docker", "compose", "config", "--services").split())
    if not REQUIRED <= services:
        raise AssertionError(f"Missing default services: {sorted(REQUIRED - services)}")
    for service in sorted(services):
        ids = command("docker", "compose", "ps", "-aq", service).split()
        if len(ids) != 1:
            raise AssertionError(f"{service}: expected one container, found {len(ids)}")
        state, restarts = json.loads(command("docker", "inspect", "--format",
            '[{{json .State}},{{json .RestartCount}}]', ids[0]))
        if state["OOMKilled"] or restarts:
            raise AssertionError(f"{service}: OOM or container restarts ({restarts})")
        if service in INITIALIZERS:
            if state["Status"] != "exited" or state["ExitCode"] != 0:
                raise AssertionError(f"{service}: initializer did not exit successfully")
        elif state["Status"] != "running" or state.get("Health", {}).get("Status", "healthy") != "healthy":
            raise AssertionError(f"{service}: not running and healthy")


def check_endpoints():
    http("http://localhost:8080/health")
    rows = csv.DictReader(io.StringIO(http("http://127.0.0.1:8404/stats;csv").decode().lstrip("# ")))
    backends = {row["svname"]: row["status"] for row in rows if row["pxname"] == "sms_api_servers"}
    for name in ("api1", "api2"):
        if backends.get(name) != "UP":
            raise AssertionError(f"HAProxy backend {name} is not UP")
    if b"<html" not in http("http://localhost:4200/").lower():
        raise AssertionError("Angular UI did not return HTML")
    http("http://localhost:18123/ping")
    try:
        http("http://localhost:8081/")
    except urllib.error.HTTPError as error:
        if error.code != 401:
            raise
    else:
        raise AssertionError("HyperDX proxy did not require authentication")


def check_worker():
    output = command("docker", "compose", "exec", "-T", "rabbitmq-1",
                     "rabbitmqctl", "-q", "list_queues", "name", "consumers", "--formatter", "json")
    queues = {row["name"]: int(row["consumers"]) for row in json.loads(output)}
    missing = {name for name in QUEUES if queues.get(name, 0) < 1}
    if missing:
        raise AssertionError(f"Worker consumers missing: {sorted(missing)}")


def main():
    deadline = time.monotonic() + float(os.getenv("E2E_STACK_TIMEOUT_SECONDS", "180"))
    last_failure = "No readiness checks completed"
    consecutive = 0
    while time.monotonic() < deadline:
        try:
            check_services()
            check_endpoints()
            check_worker()
            consecutive += 1
            if consecutive == 3:
                print("Default Compose stack ready; both API replicas and all Worker queues verified.")
                return
        except (AssertionError, RuntimeError, OSError, subprocess.SubprocessError, ValueError, KeyError) as error:
            consecutive = 0
            last_failure = str(error) if isinstance(error, AssertionError) else type(error).__name__
        time.sleep(5)
    raise RuntimeError(f"Compose stack failed readiness: {last_failure}")


if __name__ == "__main__":
    main()
