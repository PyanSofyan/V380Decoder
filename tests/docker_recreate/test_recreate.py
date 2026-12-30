import copy
import contextlib
import io
from pathlib import Path
import sys
import unittest
from unittest.mock import patch, Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import recreate_v380 as r

OLD = "sha256:" + "a" * 64
NEW = "sha256:" + "b" * 64


def container(name="cam", running=True, ident=None):
    ident = ident or (name.encode().hex() * 64)[:64]
    return {
        "Id": ident, "Name": "/" + name, "Image": OLD, "RestartCount": 0,
        "Config": {"Image": "test:old", "Hostname": ident[:12], "Cmd": ["--password", "private"],
                   "Env": ["SECRET=private"], "Labels": {"test": "yes"}},
        "HostConfig": {"NetworkMode": "default", "RestartPolicy": {"Name": "always", "MaximumRetryCount": 0}},
        "State": {"Status": "running" if running else "exited", "Running": running},
        "Mounts": [],
        "NetworkSettings": {"Networks": {"bridge": {"NetworkID": "bridge-id"}}},
    }


class FakeDocker:
    def __init__(self, *objects, fail=None):
        self.objects = {o["Id"]: copy.deepcopy(o) for o in objects}
        self.fail = fail
        self.actions = []
        self.new_count = 0
        self.images = {o["Image"]: {"Id": o["Image"],
                                    "Config": {"Entrypoint": ["./V380Decoder"]}}
                       for o in objects}
        self.images.setdefault(NEW, {"Id": NEW, "Config": {"Entrypoint": ["./V380Decoder"]}})

    def image(self, ident):
        return copy.deepcopy(self.images[ident])

    def network(self, name):
        return {"Id": name if name.endswith("-id") else name + "-id",
                "Scope": "local", "Driver": "host" if name.startswith("host") else "bridge"}

    def containers(self):
        return [{"Id": c["Id"], "ImageID": c["Image"]} for c in self.objects.values()]

    def find(self, key):
        return next((copy.deepcopy(o) for o in self.objects.values()
                     if key in (o["Id"], r.name_of(o))), None)

    def inspect(self, key):
        obj = self.find(key)
        if obj is None:
            raise r.DockerError("GET", 404)
        return obj

    def policy(self, key, policy):
        self.objects[key]["HostConfig"]["RestartPolicy"] = copy.deepcopy(policy)
        self.actions.append(("policy", key))

    def stop(self, key, timeout):
        self.objects[key]["State"].update(Status="exited", Running=False)
        self.actions.append(("stop", key))

    def rename(self, key, name):
        self.objects[key]["Name"] = "/" + name
        self.actions.append(("rename", key))
        if self.fail == "rename-response" and name.startswith("v380backup-"):
            raise r.RecreateError("Lost rename response")

    def create(self, name, config):
        self.new_count += 1
        ident = "new-" + str(self.new_count)
        obj = container(name, False, ident)
        obj["Config"] = {k: copy.deepcopy(v) for k, v in config.items()
                         if k not in ("HostConfig", "NetworkingConfig")}
        obj["Image"] = config["Image"]
        obj["HostConfig"] = copy.deepcopy(config["HostConfig"])
        self.objects[ident] = obj
        self.actions.append(("create", ident))
        if self.fail == "create-response":
            raise r.RecreateError("Lost create response")
        return ident

    def start(self, key):
        if self.fail == "second-start" and key == "new-2":
            raise r.RecreateError("Start failed")
        self.objects[key]["State"].update(Status="running", Running=True)
        self.actions.append(("start", key))

    def remove(self, key, force=False):
        self.actions.append(("remove", key))
        del self.objects[key]

    def connect(self, network, key, endpoint):
        self.actions.append(("connect", key))


class BuildTests(unittest.TestCase):
    def test_build_pulls_fresh_base_images(self):
        self.assertEqual(r.build_args(Path("image-id")),
                         ("build", "--pull", "--iidfile", "image-id", "."))

    def test_refresh_dependencies_also_bypasses_cache(self):
        self.assertEqual(r.build_args(Path("image-id"), True),
                         ("build", "--pull", "--no-cache", "--iidfile", "image-id", "."))


class SourceTests(unittest.TestCase):
    def check_origin(self, origin, expected=None):
        directory = Path("/example/repo")
        responses = [str(directory), origin, "main", ""]
        with patch.object(r, "command", side_effect=responses):
            return r.source_check(directory, expected)

    def test_origin_inferred_from_original_or_fork(self):
        for origin in ("https://github.com/PyanSofyan/V380Decoder",
                       "https://github.com/AspirantDrago/V380Decoder.git",
                       "git@github.com:AspirantDrago/V380Decoder.git",
                       "ssh://git@github.com/AspirantDrago/V380Decoder"):
            with self.subTest(origin=origin):
                self.check_origin(origin)

    def test_explicit_origin_override(self):
        self.check_origin("https://github.com/owner/custom-name.git", "owner/custom-name")
        with self.assertRaises(r.RecreateError):
            self.check_origin("https://github.com/owner/V380Decoder", "different/V380Decoder")

    def test_reject_unrelated_or_credential_bearing_origin(self):
        for origin in ("https://github.com/owner/OtherProject",
                       "https://user:private@github.com/owner/V380Decoder",
                       "https://github.com.example.com/owner/V380Decoder"):
            with self.subTest(origin=origin), self.assertRaises(r.RecreateError) as err:
                self.check_origin(origin)
            self.assertNotIn("private", str(err.exception))


class ConfigTests(unittest.TestCase):
    def setUp(self):
        self.original = container()
        self.api = FakeDocker(self.original)

    def build(self):
        return r.build_config(self.original, NEW, "transaction", self.api)

    def test_preserve_arguments_environment_labels_policy_and_original(self):
        before = copy.deepcopy(self.original)
        result, extras = self.build()
        self.assertEqual(self.original, before)
        self.assertEqual(result["Cmd"], before["Config"]["Cmd"])
        self.assertEqual(result["Env"], before["Config"]["Env"])
        self.assertEqual(result["Labels"]["test"], "yes")
        self.assertEqual(result["Labels"][r.MARK], "transaction")
        self.assertEqual(result["HostConfig"]["RestartPolicy"], before["HostConfig"]["RestartPolicy"])
        self.assertEqual(result["Image"], NEW)
        self.assertEqual(result["Hostname"], "")
        self.assertEqual(extras, [])

    def test_preserve_anonymous_implicit_and_explicit_volumes(self):
        self.original["HostConfig"]["Mounts"] = [{"Type": "volume", "Target": "/explicit", "ReadOnly": True}]
        self.original["HostConfig"]["Binds"] = ["/legacy", "named:/named:ro", "/host:/bind:rw"]
        self.original["Mounts"] = [
            {"Type": "volume", "Name": "one", "Destination": "/implicit", "RW": True},
            {"Type": "volume", "Name": "two", "Destination": "/explicit", "RW": False},
            {"Type": "volume", "Name": "three", "Destination": "/legacy", "RW": True},
            {"Type": "volume", "Name": "named", "Destination": "/named", "RW": False},
            {"Type": "bind", "Source": "/host", "Destination": "/bind", "RW": True},
        ]
        config, _ = self.build()
        host = config["HostConfig"]
        mounts = {m["Target"]: m for m in host["Mounts"]}
        self.assertEqual([mounts[x]["Source"] for x in ("/implicit", "/explicit", "/legacy")],
                         ["one", "two", "three"])
        self.assertTrue(mounts["/explicit"]["ReadOnly"])
        self.assertEqual(host["Binds"], ["named:/named:ro", "/host:/bind:rw"])

    def test_custom_primary_and_extra_network(self):
        self.original["HostConfig"]["NetworkMode"] = "primary-id"
        self.original["NetworkSettings"]["Networks"] = {
            "primary": {"NetworkID": "primary-id", "Aliases": ["camera", self.original["Id"][:12]]},
            "secondary": {"NetworkID": "secondary-id", "Aliases": ["extra"], "GwPriority": 1}}
        config, extra = self.build()
        self.assertEqual(config["NetworkingConfig"]["EndpointsConfig"]["primary"]["Aliases"], ["camera"])
        self.assertEqual(extra, [("secondary-id", {"Aliases": ["extra"], "GwPriority": 1})])

    def test_reject_unsafe_host_settings(self):
        for key, value in (("AutoRemove", True), ("PublishAllPorts", True), ("Links", ["x"]),
                           ("VolumesFrom", ["a"]), ("NetworkMode", "container:x"),
                           ("PidMode", "container:x"), ("PortBindings", {"80/tcp": [{"HostPort": "0"}]})):
            with self.subTest(key=key):
                self.original["HostConfig"] = container()["HostConfig"] | {key: value}
                with self.assertRaises(r.RecreateError):
                    self.build()

    def test_reject_compose_swarm_and_static_ip(self):
        for label in ("com.docker.compose.project", "com.docker.swarm.service.id"):
            self.original["Config"]["Labels"] = {label: "managed"}
            with self.assertRaises(r.RecreateError):
                self.build()
        self.original["Config"]["Labels"] = {}
        self.original["NetworkSettings"]["Networks"]["bridge"]["IPAMConfig"] = {"IPv4Address": "10.1.1.2"}
        with self.assertRaises(r.RecreateError):
            self.build()

    def test_reject_paused_or_restarting(self):
        for state in ("paused", "restarting", "dead"):
            self.original["State"]["Status"] = state
            with self.assertRaises(r.RecreateError):
                self.build()

    def test_snapshot_ignores_docker_inspect_collection_order(self):
        self.original["Mounts"] = [
            {"Type": "volume", "Name": "first", "Destination": "/first", "RW": True},
            {"Type": "volume", "Name": "second", "Destination": "/second", "RW": False},
            {"Type": "bind", "Source": "/host", "Destination": "/bind", "RW": True},
        ]
        self.original["NetworkSettings"]["Networks"]["bridge"].update(
            Aliases=["camera", "alias"], DNSNames=["camera", "abc"], Links=["a:x", "b:y"])
        reordered = copy.deepcopy(self.original)
        reordered["Mounts"].reverse()
        endpoint = reordered["NetworkSettings"]["Networks"]["bridge"]
        for key in ("Aliases", "DNSNames", "Links"):
            endpoint[key].reverse()
        expected = copy.deepcopy(self.original)
        self.assertEqual(r.stable_fields(self.original), r.stable_fields(reordered))
        self.assertEqual(self.original, expected)  # Normalization must not mutate inspect data.

    def test_snapshot_detects_real_configuration_changes(self):
        self.original["Mounts"] = [
            {"Type": "volume", "Name": "first", "Destination": "/first", "RW": True}]
        self.original["NetworkSettings"]["Networks"]["bridge"]["Aliases"] = ["camera"]
        for field in ("mount_source", "mount_readonly", "network_alias", "network_id",
                      "static_ip", "environment", "restart_policy", "started_at"):
            changed = copy.deepcopy(self.original)
            endpoint = changed["NetworkSettings"]["Networks"]["bridge"]
            if field == "mount_source":
                changed["Mounts"][0]["Name"] = "different-volume"
            elif field == "mount_readonly":
                changed["Mounts"][0]["RW"] = False
            elif field == "network_alias":
                endpoint["Aliases"] = ["different"]
            elif field == "network_id":
                endpoint["NetworkID"] = "another-network"
            elif field == "static_ip":
                endpoint["IPAMConfig"] = {"IPv4Address": "10.1.1.2"}
            elif field == "environment":
                changed["Config"]["Env"] = ["SECRET=changed"]
            elif field == "restart_policy":
                changed["HostConfig"]["RestartPolicy"]["Name"] = "no"
            elif field == "started_at":
                changed["State"]["StartedAt"] = "changed"
            with self.subTest(field=field):
                self.assertNotEqual(r.stable_fields(self.original), r.stable_fields(changed))

    def test_layout_mismatch_is_rejected(self):
        after = copy.deepcopy(self.original)
        self.original["Mounts"] = [{"Type": "volume", "Name": "existing", "Destination": "/data"}]
        with self.assertRaises(r.RecreateError):
            r.verify_layout(self.original, after, self.api)


class TransactionTests(unittest.TestCase):
    def setUp(self):
        self.a, self.b = container("a"), container("b")
        self.publish = Mock()

    def assert_restored(self, api):
        for original in (self.a, self.b):
            actual = api.inspect(r.name_of(original))
            self.assertEqual(actual["Id"], original["Id"])
            self.assertEqual(actual["State"]["Running"], original["State"]["Running"])
            self.assertEqual(r.restart_policy(actual), r.restart_policy(original))
        self.assertEqual(set(api.objects), {self.a["Id"], self.b["Id"]})
        self.publish.assert_not_called()

    def test_second_start_failure_rolls_back_both(self):
        api = FakeDocker(self.a, self.b, fail="second-start")
        with self.assertRaises(r.RecreateError):
            r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.assert_restored(api)

    def test_lost_rename_response_rolls_back(self):
        api = FakeDocker(self.a, self.b, fail="rename-response")
        with self.assertRaises(r.RecreateError):
            r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.assert_restored(api)

    def test_lost_create_response_rolls_back(self):
        api = FakeDocker(self.a, self.b, fail="create-response")
        with self.assertRaises(r.RecreateError):
            r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.assert_restored(api)

    def test_unrelated_occupant_is_never_removed(self):
        api = FakeDocker(self.a, container("other"))
        # Simulate another administrator taking the original name.
        api.rename(self.a["Id"], "backup")
        api.rename(container("other")["Id"], "a")
        with self.assertRaises(r.RecreateError):
            r.rollback_one(api, self.a, "backup", "token")
        self.assertEqual(api.inspect("a")["Id"], container("other")["Id"])
        self.assertEqual(api.inspect("backup")["Id"], self.a["Id"])

    def test_running_stopped_and_backups(self):
        self.b["State"].update(Status="exited", Running=False)
        api = FakeDocker(self.a, self.b)
        r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.publish.assert_called_once()
        self.assertTrue(api.inspect("a")["State"]["Running"])
        self.assertFalse(api.inspect("b")["State"]["Running"])
        for original in (self.a, self.b):
            saved = api.inspect(original["Id"])
            self.assertFalse(saved["State"]["Running"])
            self.assertEqual(r.restart_policy(saved)["Name"], "no")
            self.assertTrue(r.BACKUP.match(r.name_of(saved)))

    def test_cleanup_is_explicit(self):
        api = FakeDocker(self.a, self.b)
        r.recreate(api, [self.a, self.b], NEW, 0, self.publish, remove_backups=True)
        self.assertEqual(set(api.objects), {"new-1", "new-2"})

    def test_preflight_rejects_changed_secret_without_logging_value(self):
        api = FakeDocker(self.a, self.b)
        api.objects[self.a["Id"]]["Config"]["Env"] = ["SECRET=new-private-value"]
        with self.assertRaises(r.RecreateError) as err:
            r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.assertIn("Config", str(err.exception))
        self.assertNotIn("new-private-value", str(err.exception))
        self.assertEqual(api.actions, [])
        self.publish.assert_not_called()

    def test_preflight_validates_all_before_mutation(self):
        self.b["HostConfig"]["AutoRemove"] = True
        api = FakeDocker(self.a, self.b)
        with self.assertRaises(r.RecreateError):
            r.recreate(api, [self.a, self.b], NEW, 0, self.publish)
        self.assertEqual(api.actions, [])

    def test_selection_is_exact_and_excludes_backups(self):
        unrelated = container("unrelated")
        unrelated["Image"] = NEW
        backup = container("v380backup-0123456789abcdef-a")
        api = FakeDocker(self.a, self.b, unrelated, backup)
        image, selected = r.snapshot(api, "a")
        self.assertEqual(image, (OLD,))
        self.assertEqual([r.name_of(x) for x in selected], ["a", "b"])
        with self.assertRaises(r.RecreateError):
            r.snapshot(api, r.name_of(backup))

    def test_health_and_restart_failures(self):
        for updated in ({"RestartCount": 1}, {"State": {"Running": True, "Health": {"Status": "starting"}}},
                        {"State": {"Running": True, "Health": {"Status": "unhealthy"}}},
                        {"State": {"Running": False}}):
            api = FakeDocker(dict(self.a, **updated))
            with self.assertRaises(r.RecreateError):
                r.wait_running(api, self.a["Id"], 0)

    def test_tag_publication_failure_rolls_back(self):
        api = FakeDocker(self.a, self.b)
        publish = Mock(side_effect=r.RecreateError("Cannot publish tag"))
        with self.assertRaises(r.RecreateError):
            r.recreate(api, [self.a, self.b], NEW, 0, publish)
        publish.assert_called_once()
        self.assert_restored(api)

    def test_default_dry_run_never_builds_or_mutates(self):
        api = FakeDocker(self.a, self.b)
        git = Mock()
        with patch.object(r, "docker_socket", return_value="/var/run/docker.sock"), \
             patch.object(r, "DockerAPI", return_value=api), \
             patch.dict(r.os.environ, {}, clear=True), \
             patch.object(sys, "argv", ["recreate_v380.py"]), \
             patch.object(r, "apply") as apply, \
             patch.object(r, "source_check", return_value=git) as check_source, \
             contextlib.redirect_stdout(io.StringIO()) as output:
            r.main()
        check_source.assert_called_once_with(Path(r.__file__).resolve().parents[1], None)
        apply.assert_not_called()
        git.assert_not_called()
        self.assertEqual(api.actions, [])
        self.assertIn("v380decoder:latest", output.getvalue())
        self.assertIn("a (running", output.getvalue())
        self.assertIn("b (running", output.getvalue())
        self.assertIn("Repeat with --apply", output.getvalue())

    def test_discover_multiple_images_ids_and_custom_names(self):
        self.b["Image"] = NEW
        self.b["Config"]["Image"] = NEW
        self.b["State"].update(Status="exited", Running=False)
        self.a["Config"]["Image"] = "custom-camera:old"
        unrelated = container("v380_looks_like_camera")
        unrelated["Image"] = "sha256:" + "c" * 64
        backup = container("v380backup-0123456789abcdef-a")
        api = FakeDocker(self.a, self.b, unrelated, backup)
        api.images[OLD]["RepoTags"] = []
        api.images[NEW]["RepoTags"] = ["custom:release"]
        api.images[unrelated["Image"]]["Config"]["Entrypoint"] = ["sleep"]
        with patch.object(api, "image", wraps=api.image) as inspect_image:
            images, selected = r.snapshot(api)
        self.assertEqual(images, (OLD, NEW))
        self.assertEqual([r.name_of(obj) for obj in selected], ["a", "b"])
        self.assertEqual(inspect_image.call_count, 3)

    def test_missing_image_metadata_uses_saved_launch_config(self):
        self.a["Config"]["Entrypoint"] = ["./V380Decoder"]
        self.b["Config"]["Entrypoint"] = ["sleep"]
        api = FakeDocker(self.a, self.b)
        with patch.object(api, "image", side_effect=r.DockerError("GET", 404)):
            images, selected = r.snapshot(api)
        self.assertEqual(images, (OLD,))
        self.assertEqual([r.name_of(obj) for obj in selected], ["a"])

    def test_explicit_dry_run_is_identical_to_no_arguments(self):
        api = FakeDocker(self.a, self.b)
        outputs = []
        for flags in ([], ["--dry-run"]):
            with patch.object(r, "docker_socket", return_value="/var/run/docker.sock"), \
                 patch.object(r, "DockerAPI", return_value=api), \
                 patch.object(r, "source_check", return_value=Mock()), \
                 patch.dict(r.os.environ, {}, clear=True), \
                 patch.object(sys, "argv", ["recreate_v380.py", *flags]), \
                 patch.object(r, "apply") as apply, \
                 contextlib.redirect_stdout(io.StringIO()) as output:
                r.main()
            apply.assert_not_called()
            outputs.append(output.getvalue())
        self.assertEqual(outputs[0], outputs[1])
        self.assertEqual(api.actions, [])

    def test_recognized_launch_commands(self):
        for command in (["./V380Decoder"], ["/app/V380Decoder"],
                        ["dotnet", "V380Decoder.dll"], ["dotnet", "/app/V380Decoder.dll"]):
            self.assertTrue(r.is_v380_image({"Config": {"Entrypoint": command}}))
        self.assertTrue(r.is_v380_image({"Config": {"Entrypoint": ["dotnet"],
                                                  "Cmd": ["V380Decoder.dll"]}}))
        self.assertTrue(r.is_v380_image({"Config": {"Cmd": ["./V380Decoder"]}}))
        for command in (["sh", "-c", "./V380Decoder"], ["dotnet", "Other.dll"],
                        ["V380Decoder-test"], [], None):
            self.assertFalse(r.is_v380_image({"Config": {"Entrypoint": command}}))

    def test_no_matching_containers_fails_without_mutation(self):
        api = FakeDocker(self.a)
        api.images[OLD]["Config"]["Entrypoint"] = ["sleep"]
        with self.assertRaisesRegex(r.RecreateError, "No V380Decoder containers found"):
            r.snapshot(api)
        self.assertEqual(api.actions, [])

    def test_auto_selection_rejects_managed_container_before_mutation(self):
        self.b["Config"]["Labels"] = {"com.docker.compose.project": "managed"}
        api = FakeDocker(self.a, self.b)
        with patch.object(r, "docker_socket", return_value="/var/run/docker.sock"), \
             patch.object(r, "DockerAPI", return_value=api), \
             patch.object(r, "source_check", return_value=Mock()), \
             patch.dict(r.os.environ, {}, clear=True), \
             patch.object(sys, "argv", ["recreate_v380.py", "--apply"]):
            with self.assertRaisesRegex(r.RecreateError, "Compose/Swarm"):
                r.main()
        self.assertEqual(api.actions, [])

    def test_mixed_image_update_skips_already_current(self):
        self.b["Image"] = NEW
        api = FakeDocker(self.a, self.b)
        old, selected = r.snapshot(api)
        def docker(*args):
            if args[0] == "build":
                Path(args[args.index("--iidfile") + 1]).write_text(NEW)
        with patch.object(r, "update_source"), patch.object(r, "recreate", wraps=r.recreate) as recreate:
            r.apply(api, Mock(), docker, old, selected, None, "v380decoder:latest", 0, False)
        self.assertEqual([r.name_of(obj) for obj in recreate.call_args.args[1]], ["a"])
        self.assertEqual(api.inspect("b")["Id"], self.b["Id"])
        self.assertEqual(api.inspect("a")["Image"], NEW)
        self.assertFalse(any(action[1] == self.b["Id"] for action in api.actions))

    def test_unchanged_build_rechecks_selection_and_does_not_recreate(self):
        api = FakeDocker(self.a)
        old, selected = r.snapshot(api)
        def docker(*args):
            if args[0] == "build":
                Path(args[args.index("--iidfile") + 1]).write_text(OLD)
        with patch.object(r, "update_source"), patch.object(r, "snapshot", wraps=r.snapshot) as snap:
            r.apply(api, Mock(), docker, old, selected, None, "v380decoder:latest", 0, False)
        self.assertEqual(snap.call_count, 2)
        self.assertEqual(api.actions, [])

    def test_mixed_image_transaction_rolls_back_both(self):
        self.b["Image"] = NEW
        api = FakeDocker(self.a, self.b, fail="second-start")
        _, selected = r.snapshot(api)
        with self.assertRaises(r.RecreateError):
            r.recreate(api, selected, "sha256:" + "d" * 64, 0, self.publish)
        self.assert_restored(api)
        for obj in (self.a, self.b):
            self.assertEqual(api.inspect(r.name_of(obj))["Image"], obj["Image"])

    def test_context_overrides_host_and_no_remote_fallback(self):
        with patch.object(r, "command", return_value="ssh://example.invalid") as cmd:
            with self.assertRaises(r.RecreateError):
                r.docker_socket({"DOCKER_CONTEXT": "explicit", "DOCKER_HOST": "unix:///var/run/docker.sock"})
            self.assertIn("explicit", cmd.call_args.args[0])


if __name__ == "__main__":
    unittest.main()
