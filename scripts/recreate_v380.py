"""Rebuild standalone V380Decoder containers on a local Docker Engine."""
import argparse
import copy
import fcntl
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import time
from urllib.parse import quote

MARK = "io.v380decoder.recreate.transaction"
BACKUP = re.compile(r"^v380backup-[0-9a-f]{16}-")
ID = re.compile(r"^sha256:[0-9a-f]{64}$")


class RecreateError(Exception):
    pass


class DockerError(RecreateError):
    def __init__(self, method, status):
        self.status = status
        # The daemon's error body can contain command-line credentials.
        super().__init__(f"Docker {method} failed (HTTP {status})")


def command(args, *, cwd=None, env=None):
    try:
        result = subprocess.run(args, cwd=cwd, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                check=True)
    except (OSError, subprocess.CalledProcessError) as exc:
        # Never echo command arguments, remote URLs, or raw build output.
        raise RecreateError(f"{args[0]} {args[1]} failed; inspect it locally") from exc
    return result.stdout.strip()


def docker_socket(env=os.environ):
    if env.get("DOCKER_CONTEXT"):
        host = command(["docker", "context", "inspect", env["DOCKER_CONTEXT"],
                        "--format", "{{.Endpoints.docker.Host}}"], env=env)
    elif env.get("DOCKER_HOST"):
        host = env["DOCKER_HOST"]
    else:
        host = command(["docker", "context", "inspect",
                        "--format", "{{.Endpoints.docker.Host}}"], env=env)
    if not host.startswith("unix://"):
        raise RecreateError("Only a local Unix-socket Docker context is supported")
    path = Path(host[7:])
    if not path.is_absolute() or not stat.S_ISSOCK(path.stat().st_mode):
        raise RecreateError("Docker context does not identify a local Unix socket")
    return str(path.resolve())


class UnixConnection(http.client.HTTPConnection):
    def __init__(self, path):
        super().__init__("localhost", timeout=120)
        self.path = path

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(self.timeout)
        self.sock.connect(self.path)


class DockerAPI:
    def __init__(self, path):
        self.path = path
        self.prefix = ""
        version = self.call("GET", "/version")["ApiVersion"]
        if not re.fullmatch(r"1\.\d+", version) or int(version.split(".")[1]) < 41:
            raise RecreateError("Docker Engine API 1.41 or later is required")
        self.prefix = "/v" + version

    def call(self, method, path, body=None):
        conn = UnixConnection(self.path)
        try:
            data = json.dumps(body).encode() if body is not None else None
            conn.request(method, self.prefix + path, body=data,
                         headers={"Content-Type": "application/json"} if data else {})
            response = conn.getresponse()
            raw = response.read()
            if response.status not in (200, 201, 204, 304):
                raise DockerError(method, response.status)
            return json.loads(raw) if raw else None
        except (OSError, http.client.HTTPException, ValueError) as exc:
            raise RecreateError(f"Docker {method}: communication failed; operation may have completed") from exc
        finally:
            conn.close()

    def inspect(self, ident):
        return self.call("GET", "/containers/" + quote(ident, safe="") + "/json")

    def find(self, ident):
        try:
            return self.inspect(ident)
        except DockerError as exc:
            if exc.status == 404:
                return None
            raise

    def image(self, ident):
        return self.call("GET", "/images/" + quote(ident, safe="") + "/json")

    def containers(self):
        return self.call("GET", "/containers/json?all=1")

    def network(self, ident):
        return self.call("GET", "/networks/" + quote(ident, safe=""))

    def stop(self, ident, timeout):
        self.call("POST", f"/containers/{ident}/stop?t={timeout}")

    def rename(self, ident, name):
        self.call("POST", f"/containers/{ident}/rename?name=" + quote(name, safe=""))

    def policy(self, ident, policy):
        self.call("POST", f"/containers/{ident}/update", {"RestartPolicy": policy})

    def create(self, name, config):
        return self.call("POST", "/containers/create?name=" + quote(name, safe=""), config)["Id"]

    def start(self, ident):
        self.call("POST", f"/containers/{ident}/start")

    def remove(self, ident, force=False):
        self.call("DELETE", f"/containers/{ident}?v=0&force={int(force)}")

    def connect(self, network, ident, endpoint):
        self.call("POST", "/networks/" + quote(network, safe="") + "/connect",
                  {"Container": ident, "EndpointConfig": endpoint})


def name_of(container):
    return container["Name"].lstrip("/")


def restart_policy(container):
    policy = container["HostConfig"].get("RestartPolicy") or {}
    return {"Name": policy.get("Name") or "no", "MaximumRetryCount": policy.get("MaximumRetryCount", 0)}


def mount_identity(mount):
    return (mount["Type"], mount.get("Name") if mount["Type"] == "volume" else mount.get("Source"),
            bool(mount.get("RW", True)))


def preserve_mounts(original, host):
    """Reuse anonymous volumes, including ones from an image's VOLUME."""
    actual = {m["Destination"]: m for m in original.get("Mounts") or []}
    explicit = host.get("Mounts") or []
    targets = set((host.get("Tmpfs") or {}).keys())
    for mount in explicit:
        target = mount.get("Target")
        if not target or target in targets or mount.get("Type") not in ("volume", "bind", "tmpfs"):
            raise RecreateError("Unsupported or duplicate explicit mount")
        targets.add(target)
        if mount["Type"] == "volume" and not mount.get("Source"):
            source = actual.get(target, {}).get("Name")
            if not source:
                raise RecreateError("Cannot identify existing anonymous volume")
            mount["Source"] = source
    for spec in host.get("Binds") or []:
        parts = spec.split(":")
        # A target-only bind specification is an anonymous volume.
        if len(parts) == 1 and parts[0] in actual:
            target = parts[0]
            m = actual[target]
            if m["Type"] != "volume" or not m.get("Name"):
                raise RecreateError("Cannot identify existing anonymous volume")
            explicit.append({"Type": "volume", "Source": m["Name"], "Target": target,
                             "ReadOnly": not m.get("RW", True), "VolumeOptions": {"NoCopy": True}})
        elif len(parts) in (2, 3) and parts[1].startswith("/"):
            target = parts[1]
        else:
            raise RecreateError("Unsupported bind specification")
        if target in targets:
            raise RecreateError("Duplicate mount destination")
        targets.add(target)
    # Remove target-only anonymous specifications already converted above.
    host["Binds"] = [s for s in host.get("Binds") or [] if ":" in s] or None
    for target, mount in actual.items():
        kind = mount["Type"]
        if kind not in ("volume", "bind", "tmpfs"):
            raise RecreateError("Unsupported mount type")
        if target in targets:
            continue
        if kind != "volume" or not mount.get("Name"):
            raise RecreateError("Cannot safely reproduce an implicit mount")
        explicit.append({"Type": "volume", "Source": mount["Name"], "Target": target,
                         "ReadOnly": not mount.get("RW", True), "VolumeOptions": {"NoCopy": True}})
    host["Mounts"] = explicit or None


def endpoint_config(original, settings):
    result = {}
    if settings.get("Aliases"):
        result["Aliases"] = [alias for alias in settings["Aliases"]
                             if alias not in (original["Id"], original["Id"][:12])]
    for key in ("DriverOpts", "GwPriority"):
        if settings.get(key):
            result[key] = settings[key]
    return result


def build_config(original, image, token, api):
    """Reject unsupported settings before changing any container."""
    config = copy.deepcopy(original["Config"])
    host = copy.deepcopy(original["HostConfig"])
    labels = config.get("Labels") or {}
    if any(key.startswith(("com.docker.compose.", "com.docker.swarm.")) for key in labels):
        raise RecreateError("Compose/Swarm-managed container; update via its orchestrator")
    if original["State"].get("Status") not in ("running", "exited", "created"):
        raise RecreateError("Container is paused, restarting, dead, or in another unsupported state")
    if any(host.get(key) for key in ("AutoRemove", "PublishAllPorts", "Links", "VolumesFrom", "ContainerIDFile")):
        raise RecreateError("Automatic removal, dynamic publishing, links or volumes-from are unsupported")
    if any(str(host.get(key, "")).startswith("container:")
           for key in ("NetworkMode", "PidMode", "IpcMode", "UTSMode")):
        raise RecreateError("Shared container namespaces are unsupported")
    for bindings in (host.get("PortBindings") or {}).values():
        if any(not str(b.get("HostPort") or "").isdigit() or int(b["HostPort"]) == 0 for b in bindings or []):
            raise RecreateError("Dynamically allocated host ports are unsupported")
    if config.get("MacAddress"):
        raise RecreateError("Explicit container MAC addresses are unsupported")
    preserve_mounts(original, host)

    mode = host.get("NetworkMode") or "default"
    networks = original.get("NetworkSettings", {}).get("Networks") or {}
    primary = "bridge" if mode == "default" else mode
    if primary not in networks:
        matches = [n for n, s in networks.items()
                   if s.get("NetworkID") and s["NetworkID"].startswith(primary)]
        if len(matches) == 1:
            primary = matches[0]
    if primary not in networks:
        # Never silently drop a disconnected primary network.
        raise RecreateError("Cannot identify primary network")
    if mode in ("host", "none") and len(networks) != 1:
        raise RecreateError("Unexpected additional network with host/none mode")
    extras = []
    endpoints = {}
    for network, settings in networks.items():
        ipam = settings.get("IPAMConfig") or {}
        if any(ipam.get(k) for k in ("IPv4Address", "IPv6Address", "LinkLocalIPs")) or settings.get("Links"):
            raise RecreateError("Static network addresses or endpoint links are unsupported")
        info = api.network(settings.get("NetworkID") or network)
        if info.get("Driver") not in ("bridge", "host", "null") or info.get("Scope") != "local":
            raise RecreateError("Only local bridge, host and none networks are supported")
        endpoint = endpoint_config(original, settings)
        if network == primary:
            if network not in ("host", "none", "bridge"):
                endpoints[network] = endpoint
        else:
            if network in ("host", "none"):
                raise RecreateError("Unsupported additional network")
            extras.append((info["Id"], endpoint))
    config["Image"] = image
    config["Labels"] = {**labels, MARK: token}
    if config.get("Hostname") == original["Id"][:12]:
        config["Hostname"] = ""
    config["HostConfig"] = host
    if endpoints:
        config["NetworkingConfig"] = {"EndpointsConfig": endpoints}
    return config, extras


def is_v380_image(image):
    # Recognize the application's launch command in the immutable image config,
    # not a mutable tag or a container name. This also handles old untagged
    # images and containers recreated with an image ID instead of a tag.
    config = image.get("Config") or {}
    argv = (config.get("Entrypoint") or []) + (config.get("Cmd") or [])
    return (argv[:1] in (["./V380Decoder"], ["/app/V380Decoder"], ["V380Decoder"])
            or (argv[:1] in (["dotnet"], ["/usr/bin/dotnet"], ["/usr/share/dotnet/dotnet"])
                and argv[1:2] in (["V380Decoder.dll"], ["./V380Decoder.dll"], ["/app/V380Decoder.dll"])))


def snapshot(api, reference=None):
    ref = api.inspect(reference) if reference else None
    if ref and BACKUP.match(name_of(ref)):
        raise RecreateError("A retained backup cannot be used as reference")
    originals = []
    recognized = {}
    for entry in api.containers():
        image_id = entry["ImageID"]
        if ref and image_id != ref["Image"]:
            continue
        obj = api.inspect(entry["Id"])
        if obj["Image"] != image_id:
            raise RecreateError("Container image changed during discovery; rerun preview")
        if BACKUP.match(name_of(obj)):
            continue
        if not ref:
            if image_id not in recognized:
                try:
                    recognized[image_id] = is_v380_image(api.image(image_id))
                except DockerError as exc:
                    if exc.status != 404:
                        raise
                    # Docker can retain a stopped container after its image is
                    # forcibly deleted. Fall back only to its saved launch
                    # config, never guess based on a name or tag.
                    recognized[image_id] = None
            if recognized[image_id] is None:
                if not is_v380_image(obj):
                    continue
            elif not recognized[image_id]:
                continue
        originals.append(obj)
    if ref and not any(o["Id"] == ref["Id"] for o in originals):
        raise RecreateError("Reference changed during discovery")
    if not originals:
        raise RecreateError("No V380Decoder containers found; set V380_REFERENCE for a custom image")
    old = tuple(sorted({o["Image"] for o in originals}))
    return old, sorted(originals, key=name_of)


def stable_fields(container):
    # Docker's inspect response does not guarantee mount order (mounts are
    # collected from a map). Aliases, links and generated DNS names are also
    # unordered. Compare complete values, not the incidental collection order.
    mounts = sorted(container.get("Mounts") or [], key=lambda m: m["Destination"])
    networks = copy.deepcopy(container.get("NetworkSettings", {}).get("Networks") or {})
    for endpoint in networks.values():
        for key in ("Aliases", "Links", "DNSNames"):
            if key in endpoint:
                endpoint[key] = sorted(endpoint[key] or [])

    # Keep all other values, including runtime network IDs/addresses, intact:
    # an externally reconnected network or restarted container still requires
    # a new preview rather than applying a stale recreation plan.
    return {"Id": container["Id"], "Name": container["Name"], "Image": container["Image"],
            "Config": container["Config"], "HostConfig": container["HostConfig"],
            "Mounts": mounts, "State.Status": container["State"].get("Status"),
            "State.StartedAt": container["State"].get("StartedAt"),
            "RestartCount": container.get("RestartCount"), "NetworkSettings.Networks": networks}


def require_unchanged(original, current):
    before, after = stable_fields(original), stable_fields(current)
    changed = [key for key in before if before[key] != after[key]]
    if changed:
        # Field names are useful diagnostics without exposing passwords,
        # environment variables, container arguments or arbitrary values.
        raise RecreateError(f"{name_of(original)}: configuration changed since preview "
                            f"({', '.join(changed)}); rerun preview")


def require_same_snapshot(old, originals, current_old, current):
    if current_old != old or [o["Id"] for o in current] != [o["Id"] for o in originals]:
        raise RecreateError("Container selection changed; rerun preview")
    for original, updated in zip(originals, current):
        require_unchanged(original, updated)


def verify_layout(original, new, api):
    before = {m["Destination"]: mount_identity(m) for m in original.get("Mounts") or []}
    after = {m["Destination"]: mount_identity(m) for m in new.get("Mounts") or []}
    # A new image may add a new mount but existing data must still be mounted.
    if any(after.get(target) != value for target, value in before.items()):
        raise RecreateError("Replacement did not retain existing mount mappings")
    networks = lambda c: {n: v.get("NetworkID") or api.network(n)["Id"] for n, v in
                          (c.get("NetworkSettings", {}).get("Networks") or {}).items()}
    if networks(original) != networks(new):
        raise RecreateError("Replacement did not retain existing networks")


def wait_running(api, ident, seconds):
    end = time.monotonic() + seconds
    while True:
        obj = api.inspect(ident)
        state = obj["State"]
        health = (state.get("Health") or {}).get("Status")
        if not state.get("Running") or state.get("Restarting") or obj.get("RestartCount", 0):
            raise RecreateError("Replacement exited or restarted during startup")
        if health == "unhealthy":
            raise RecreateError("Replacement reports unhealthy")
        if time.monotonic() >= end:
            if health not in (None, "healthy"):
                raise RecreateError("Replacement health check did not become healthy in time")
            return
        time.sleep(min(0.5, max(0, end - time.monotonic())))


def rollback_one(api, original, backup, token):
    name, ident = name_of(original), original["Id"]
    occupant = api.find(name)
    if occupant and occupant["Id"] != ident:
        if (occupant["Config"].get("Labels") or {}).get(MARK) != token:
            raise RecreateError("Original name is occupied by an unrelated container")
        api.remove(occupant["Id"], force=True)
    saved = api.inspect(ident)
    if name_of(saved) != name:
        if name_of(saved) != backup or api.find(name):
            raise RecreateError("Original container was renamed externally")
        api.rename(ident, name)
    api.policy(ident, restart_policy(original))
    if original["State"]["Running"] and not api.inspect(ident)["State"]["Running"]:
        api.start(ident)
    current = api.inspect(ident)
    if name_of(current) != name or current["State"]["Running"] != original["State"]["Running"]:
        raise RecreateError("Original state could not be restored")


def recreate(api, originals, image, seconds, publish, *, remove_backups=False):
    token = secrets.token_hex(8)
    prepared = [(obj, build_config(obj, image, token, api)) for obj in originals]
    changed = []
    try:
        for obj, (config, extras) in prepared:
            name, ident = name_of(obj), obj["Id"]
            require_unchanged(obj, api.inspect(ident))
            backup = f"v380backup-{token}-{name}"
            if api.find(backup):
                raise RecreateError("Backup name collision")
            print(f"{name}: retaining original {ident[:12]} as {backup}; "
                  f"restart policy: {restart_policy(obj)['Name']} "
                  f"(max retries {restart_policy(obj)['MaximumRetryCount']}); "
                  f"originally {'running' if obj['State']['Running'] else 'stopped'}", flush=True)
            changed.append((obj, backup))
            # Track before mutation, including a request whose reply was lost.
            api.policy(ident, {"Name": "no", "MaximumRetryCount": 0})
            if obj["State"]["Running"]:
                timeout = obj["Config"].get("StopTimeout")
                api.stop(ident, timeout if isinstance(timeout, int) and timeout >= 0 else 15)
            api.rename(ident, backup)
            new_id = api.create(name, config)
            for net, endpoint in extras:
                api.connect(net, new_id, endpoint)
            verify_layout(obj, api.inspect(new_id), api)
            if obj["State"]["Running"]:
                api.start(new_id)
                wait_running(api, new_id, seconds)
                verify_layout(obj, api.inspect(new_id), api)
            print(f"{name}: replacement {new_id[:12]} "
                  f"({'running' if obj['State']['Running'] else 'stopped'})", flush=True)
        # Recheck earlier replacements after the last startup check.
        for obj, _ in changed:
            if obj["State"]["Running"]:
                replacement = api.inspect(name_of(obj))
                wait_running(api, replacement["Id"], 0)
        publish()
    except BaseException:
        print("Update failed; attempting to restore originals.", file=sys.stderr, flush=True)
        for obj, backup in reversed(changed):
            try:
                rollback_one(api, obj, backup, token)
                print(f"Restored {name_of(obj)}", file=sys.stderr, flush=True)
            except Exception:
                print(f"ROLLBACK FAILED for {name_of(obj)}; original ID {obj['Id']}; "
                      f"backup name {backup}. Inspect before cleanup.", file=sys.stderr, flush=True)
        raise
    if remove_backups:
        for obj, backup in changed:
            try:
                api.remove(obj["Id"])
            except RecreateError:
                print(f"WARNING: backup {backup} was retained", file=sys.stderr, flush=True)
    else:
        print("Original containers retained with restart disabled. Remove only after validating streams.")
    print("Recreation complete (no live RTSP/media validation performed).")


def source_check(directory, expected=None):
    def git(*args):
        return command(["git", *args], cwd=directory)
    if Path(git("rev-parse", "--show-toplevel")).resolve() != directory:
        raise RecreateError("V380_DIR must point to the root of the Git repository")
    origin = git("remote", "get-url", "origin")
    # The checkout's origin is the configured source of truth. By default
    # accept GitHub V380Decoder repositories (including forks), not an
    # arbitrary repository or a credential-bearing URL. An explicit override
    # preserves the former exact-origin check and permits a renamed fork.
    match = re.fullmatch(r"(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)"
                         r"([A-Za-z0-9-]+/[A-Za-z0-9_.-]+?)(?:\.git)?", origin)
    if not match:
        raise RecreateError("Unexpected Git origin (URL not displayed)")
    repository = match.group(1).lower()
    if (expected and repository != expected.lower()) or (
            not expected and repository.split("/")[1] != "v380decoder"):
        raise RecreateError("Unexpected Git origin (URL not displayed)")
    if git("branch", "--show-current") != "main":
        raise RecreateError("Expected local main branch")
    if git("status", "--porcelain", "--untracked-files=normal"):
        raise RecreateError("Git working tree is not clean")
    return git


def update_source(git):
    git("fetch", "--no-tags", "origin", "main")
    git("merge-base", "--is-ancestor", "HEAD", "FETCH_HEAD")
    git("merge", "--ff-only", "FETCH_HEAD")
    if git("rev-parse", "HEAD") != git("rev-parse", "FETCH_HEAD"):
        raise RecreateError("Local main does not match fetched upstream main")


def interrupted(signum, _frame):
    # Only the first termination signal interrupts the transaction; subsequent
    # signals must not interrupt rollback.
    signal.signal(signal.SIGINT, signal.SIG_IGN)
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
    raise RecreateError(f"Interrupted by signal {signum}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--dry-run", action="store_true", help="Preview only (default)")
    modes.add_argument("--apply", action="store_true", help="Build and replace containers")
    parser.add_argument("--remove-backups", action="store_true",
                        help="Remove stopped originals after successful startup checks")
    parser.add_argument("--refresh-dependencies", action="store_true",
                        help="Also bypass cached build layers to refresh packages")
    args = parser.parse_args()
    if args.remove_backups and not args.apply:
        parser.error("--remove-backups requires --apply")
    if args.refresh_dependencies and not args.apply:
        parser.error("--refresh-dependencies requires --apply")
    reference = os.environ.get("V380_REFERENCE") or None
    directory = Path(os.environ.get("V380_DIR") or Path(__file__).resolve().parents[1]).resolve()
    expected = os.environ.get("V380_EXPECTED_REPOSITORY") or None
    tag = os.environ.get("V380_IMAGE", "v380decoder:latest")
    try:
        seconds = int(os.environ.get("V380_CHECK_SECONDS", "5"))
        if not 1 <= seconds <= 600:
            raise ValueError
    except ValueError:
        raise RecreateError("V380_CHECK_SECONDS must be an integer from 1 to 600") from None
    if tag.startswith("-") or not tag or "@" in tag or ID.fullmatch(tag):
        raise RecreateError("V380_IMAGE must be a Docker image tag")
    path = docker_socket()
    api = DockerAPI(path)
    git = source_check(directory, expected)
    old, originals = snapshot(api, reference)
    for obj in originals:
        try:
            build_config(obj, obj["Image"], "preview", api)
        except RecreateError as exc:
            raise RecreateError(f"{name_of(obj)}: {exc}") from exc
    print(f"Docker socket: {path}\nDestination tag: {tag}\nExisting images ({len(old)}):")
    for image_id in old:
        print(f"  {image_id}")
    print("Affected containers:")
    for obj in originals:
        print(f"  {name_of(obj)} ({obj['State']['Status']}, {obj['Image'][:19]})")
    if not args.apply:
        print("Preview only; nothing changed. Repeat with --apply to proceed.")
        return

    # Pin CLI build/tag to the same daemon used by the HTTP API.
    env = {k: v for k, v in os.environ.items() if k not in ("DOCKER_CONTEXT", "DOCKER_HOST")}
    def docker(*args):
        return command(["docker", "--host", "unix://" + path, *args], cwd=directory, env=env)

    lock_path = Path(tempfile.gettempdir()) / ("v380-recreate-" + hashlib.sha256(path.encode()).hexdigest() + ".lock")
    fd = os.open(lock_path, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "w") as lock:
        info = os.fstat(lock.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid():
            raise RecreateError("Unsafe recreation lock file")
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RecreateError("Another recreation is in progress on this Docker socket") from None
        apply(api, git, docker, old, originals, reference, tag, seconds, args.remove_backups,
              refresh_dependencies=args.refresh_dependencies)


def build_args(iid, refresh_dependencies=False):
    return ("build", "--pull", *(("--no-cache",) if refresh_dependencies else ()),
            "--iidfile", str(iid), ".")


def apply(api, git, docker, old, originals, reference, tag, seconds, remove_backups,
          refresh_dependencies=False):
    current_old, current = snapshot(api, reference)
    require_same_snapshot(old, originals, current_old, current)
    update_source(git)
    with tempfile.TemporaryDirectory(prefix="v380-build-") as tmp:
        iid = Path(tmp) / "image-id"
        print("Building new image (tag left untouched until successful replacement)...", flush=True)
        docker(*build_args(iid, refresh_dependencies))
        new = iid.read_text().strip()
    if not ID.fullmatch(new) or api.image(new)["Id"] != new:
        raise RecreateError("Build did not return a local immutable image ID")
    # Detect selection/state/settings changes during the Git/build phase,
    # including when the build returns an image already in use.
    current_old, current = snapshot(api, reference)
    require_same_snapshot(old, originals, current_old, current)
    pending = [obj for obj in originals if obj["Image"] != new]
    if not pending:
        docker("image", "tag", new, tag)
        print("Image unchanged; containers were not recreated.")
        return
    for obj in originals:
        if obj["Image"] == new:
            print(f"{name_of(obj)}: already up to date; leaving unchanged.")
    recreate(api, pending, new, seconds, lambda: docker("image", "tag", new, tag),
             remove_backups=remove_backups)


if __name__ == "__main__":
    signal.signal(signal.SIGINT, interrupted)
    signal.signal(signal.SIGTERM, interrupted)
    try:
        main()
    except RecreateError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
    except Exception:
        # Do not expose raw inspection data, CLI arguments, or secrets.
        print("ERROR: unexpected recreation failure; inspect Docker locally.", file=sys.stderr)
        sys.exit(1)
