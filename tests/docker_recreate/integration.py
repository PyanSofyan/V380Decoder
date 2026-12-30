"""Integration test against disposable containers on the CI runner's Docker Engine."""
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
from unittest.mock import Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import recreate_v380 as r


def run(*args, **kwargs):
    return subprocess.check_output(["docker", *args], text=True, **kwargs).strip()


def build(directory, tag, body, *, recognized=True):
    launch = ('WORKDIR /app\nCOPY V380Decoder /app/V380Decoder\n'
              'RUN chmod +x /app/V380Decoder\nENTRYPOINT ["./V380Decoder"]\n'
              if recognized else "")
    # Use a harmless executable with the real image's entrypoint to test
    # discovery without a full camera or .NET/FFmpeg build.
    (directory / "V380Decoder").write_text('#!/bin/sh\nexec "$@"\n')
    (directory / "Dockerfile").write_text("FROM busybox:1.38.0\n" + body + "\n" + launch +
                                         'VOLUME ["/anonymous"]\nCMD ["sleep", "600"]\n')
    iid = directory / "iid"
    run("build", "--iidfile", str(iid), "-t", tag, str(directory))
    return iid.read_text().strip()


def main():
    prefix = "v380-recreate-ci-" + secrets.token_hex(4)
    label = "io.v380decoder.recreate.ci=" + prefix
    primary, secondary, volume = (prefix + "-" + x for x in ("primary", "secondary", "volume"))
    a, b, unrelated = (prefix + "-" + x for x in ("a", "b", "unrelated"))
    tags = [prefix + ":" + x for x in ("old", "new", "bad", "old2", "unrelated")]
    api = r.DockerAPI(r.docker_socket())
    try:
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            old = build(directory, tags[0], "RUN touch /old-only\nLABEL version=old")
            new = build(directory, tags[1], "RUN touch /old-only\nLABEL version=new")
            bad = build(directory, tags[2], "LABEL version=bad")
            old2 = build(directory, tags[3], "RUN touch /old-only\nLABEL version=old2")
            other = build(directory, tags[4], "LABEL version=unrelated", recognized=False)
            run("network", "create", primary)
            run("network", "create", secondary)
            run("volume", "create", volume)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            run("run", "-d", "--name", a, "--label", label, "--restart", "unless-stopped",
                "--network", primary, "--network-alias", "camera-a",
                "--publish", f"127.0.0.1:{port}:8000", "-e", "TEST_ENV=retained",
                "-v", volume + ":/named", "--mount", "type=volume,target=/explicit",
                old, "sleep", "600")
            run("network", "connect", "--alias", "extra-a", secondary, a)
            run("exec", a, "sh", "-c", "echo retained >/anonymous/file; echo named >/named/file; echo explicit >/explicit/file")
            run("run", "-d", "--name", b, "--label", label, "--network", primary,
                old2, "sh", "-c", "test -f /old-only && exec sleep 600")
            run("run", "-d", "--name", unrelated, "--label", label, other)
            old_unrelated_id = api.inspect(unrelated)["Id"]
            # The old explicit selector still limits updates to a single image.
            _, subset = r.snapshot(api, a)
            assert [r.name_of(x) for x in subset] == [a]
            images, originals = r.snapshot(api)
            assert set(images) == {old, old2}, images
            assert [r.name_of(x) for x in originals] == [a, b], [r.name_of(x) for x in originals]
            original_ids = {r.name_of(x): x["Id"] for x in originals}
            publish = Mock()
            # First replacement works; the second exits due to the missing file.
            try:
                r.recreate(api, originals, bad, 1, publish)
            except r.RecreateError:
                pass
            else:
                raise AssertionError("Expected failed startup")
            publish.assert_not_called()
            for name in (a, b):
                assert api.inspect(name)["Id"] == original_ids[name]
                assert api.inspect(name)["State"]["Running"]
                assert api.inspect(name)["Image"] == (old if name == a else old2)
            assert r.restart_policy(api.inspect(a))["Name"] == "unless-stopped"
            assert api.inspect(unrelated)["Id"] == old_unrelated_id
            # Verify successful replacement, while an intentionally stopped
            # container remains stopped and retains its existing mounts.
            run("stop", b)
            _, originals = r.snapshot(api)
            # Docker can enumerate multiple mount points in different orders.
            # Deliberately reorder the preview, so we exercise that case even
            # when the daemon happens to return the same order twice.
            for original in originals:
                original["Mounts"] = list(reversed(original.get("Mounts") or []))
            r.recreate(api, originals, new, 1, publish)
            publish.assert_called_once()
            assert api.inspect(a)["Image"] == new
            assert api.inspect(a)["State"]["Running"]
            assert api.inspect(b)["Image"] == new
            assert not api.inspect(b)["State"]["Running"]
            assert api.inspect(unrelated)["Id"] == old_unrelated_id
            replacement = api.inspect(a)
            assert "TEST_ENV=retained" in replacement["Config"]["Env"]
            assert replacement["Config"]["Cmd"] == ["sleep", "600"]
            assert replacement["HostConfig"]["PortBindings"]["8000/tcp"][0]["HostPort"] == str(port)
            assert r.restart_policy(replacement)["Name"] == "unless-stopped"
            assert set(replacement["NetworkSettings"]["Networks"]) == {primary, secondary}
            assert "camera-a" in replacement["NetworkSettings"]["Networks"][primary]["Aliases"]
            assert "extra-a" in replacement["NetworkSettings"]["Networks"][secondary]["Aliases"]
            for directory, expected in (("/anonymous", "retained"), ("/named", "named"), ("/explicit", "explicit")):
                assert run("exec", a, "cat", directory + "/file") == expected
            for name, ident in original_ids.items():
                saved = api.inspect(ident)
                assert r.BACKUP.match(r.name_of(saved))
                assert not saved["State"]["Running"]
                assert r.restart_policy(saved)["Name"] == "no"
            images, selected = r.snapshot(api)
            # The retained images are still recognized, but backups must not
            # be included in the next update.
            assert images == (new,), images
            assert [r.name_of(x) for x in selected] == [a, b]
            print("Docker integration: multi-image discovery, rollback, running/stopped states, networks, ports, mounts and unrelated container verified.")
    finally:
        # Cleanup only uniquely labelled fixtures created by this invocation.
        for ident in run("ps", "-aq", "--filter", "label=" + label).splitlines():
            subprocess.run(["docker", "rm", "-f", "-v", ident], check=False)
        for network in (primary, secondary):
            subprocess.run(["docker", "network", "rm", network], check=False)
        subprocess.run(["docker", "volume", "rm", volume], check=False)
        for tag in tags:
            subprocess.run(["docker", "image", "rm", tag], check=False)


if __name__ == "__main__":
    main()
