"""Import and poll the template with the real Zabbix server and API."""
import json
import os
import time
import urllib.request

from contract import DELTA, MASTER, TEMPLATE, TEMPLATE_NAME, fixture_values

URL = "http://127.0.0.1:18080/api_jsonrpc.php"
token = None


def api(method, params=None):
    data = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method,
                       "params": {} if params is None else params}).encode()
    request = urllib.request.Request(URL, data=data, headers={"Content-Type": "application/json-rpc"})
    if token and method not in ("apiinfo.version", "user.login"):
        request.add_header("Authorization", f"Bearer {token}")
    with urllib.request.urlopen(request, timeout=15) as response:
        result = json.load(response)
    if "error" in result:
        raise RuntimeError(f"{method}: {result['error']}")
    return result["result"]


def wait_for(description, check, timeout=180):
    deadline = time.monotonic() + timeout
    detail = None
    while time.monotonic() < deadline:
        try:
            result = check()
            if result:
                return result
        except (OSError, ValueError, RuntimeError) as error:
            detail = str(error)
        time.sleep(2)
    raise RuntimeError(f"Timed out: {description}; last error: {detail}")


def host(group_id, template_id, name, username, password):
    macros = {"SCHEME": "http", "HOST": "metrics", "HTTP.PORT": "8080",
              "UPDATE.INTERVAL": "2s", "USER": username, "PASSWORD": password}
    return api("host.create", {
        "host": name,
        "groups": [{"groupid": group_id}],
        "templates": [{"templateid": template_id}],
        "macros": [{"macro": "{$V380." + key + "}", "value": value,
                    "type": 1 if key == "PASSWORD" else 0}
                   for key, value in macros.items()],
    })["hostids"][0]


def items(host_id):
    return {item["key_"]: item for item in api("item.get", {
        "hostids": [host_id],
        "output": ["key_", "state", "error", "lastclock", "lastvalue"]
    })}


def main():
    global token
    version = wait_for("Zabbix API", lambda: api("apiinfo.version", []))
    expected_version = os.environ.get("ZABBIX_VERSION", "7.4")
    assert version.startswith(expected_version + "."), version
    token = wait_for("authenticated Zabbix API", lambda: api("user.login", {
        "username": "Admin", "password": "zabbix"}))
    print(f"Testing Zabbix {version}", flush=True)

    rules = {name: {"createMissing": True, "updateExisting": True}
             for name in ("template_groups", "templates", "items", "triggers")}
    data = {"format": "yaml", "source": TEMPLATE.read_text(encoding="utf-8"), "rules": rules}
    assert api("configuration.import", data) is True
    assert api("configuration.import", data) is True
    template, = api("template.get", {"filter": {"host": [TEMPLATE_NAME]},
                                     "output": ["templateid"]})
    template_id = template["templateid"]
    expected = {f"v380.{key}": value for key, value in fixture_values().items()}
    expected[DELTA] = 0

    template_items = api("item.get", {"templateids": [template_id], "output": [
        "key_", "type", "authtype", "follow_redirects", "verify_peer", "verify_host"]})
    assert {item["key_"] for item in template_items} == set(expected) | {MASTER}
    master, = (item for item in template_items if item["key_"] == MASTER)
    for key, value in (("type", 19), ("authtype", 1), ("follow_redirects", 0),
                       ("verify_peer", 1), ("verify_host", 1)):
        assert int(master[key]) == value, (key, master[key])
    triggers = api("trigger.get", {"templateids": [template_id], "output": ["triggerid"]})
    assert len(triggers) == 6, triggers
    print(f"Template imported twice; {len(expected) + 1} items and six triggers present.", flush=True)

    group_id = api("hostgroup.create", {"name": "V380 CI hosts"})["groupids"][0]
    good = host(group_id, template_id, "v380-ci-valid", "zabbix-ci", "fixture-password")
    wrong_password = host(group_id, template_id, "v380-ci-denied", "zabbix-ci", "wrong")
    wrong_schema = host(group_id, template_id, "v380-ci-schema", "schema-ci", "fixture-password")

    def poll():
        actual = items(good)
        if set(actual) != set(expected) | {MASTER}:
            return False
        missing = {key: item["error"] for key, item in actual.items()
                   if not int(item["lastclock"]) or int(item["state"])}
        if missing:
            raise RuntimeError(f"Items not yet supported or populated: {missing}")
        for key, value in expected.items():
            received = actual[key]["lastvalue"]
            if isinstance(value, (float, int)):
                assert float(received) == value, (key, received, value)
            else:
                assert received == value, (key, received, value)
        assert json.loads(actual[MASTER]["lastvalue"]) == fixture_values()
        return True

    wait_for(f"all {len(expected) + 1} items to receive valid samples", poll, timeout=240)

    def rejected(host_id, message):
        raw = items(host_id).get(MASTER)
        if not raw or not int(raw["state"]):
            return False
        assert int(raw["lastclock"]) == 0, raw
        assert message.lower() in raw["error"].lower(), raw["error"]
        return True

    wait_for("wrong credentials rejected", lambda: rejected(wrong_password, "401"))
    wait_for("unsupported schema rejected", lambda: rejected(wrong_schema, "Unsupported V380 metrics schema"))
    print("Authenticated polling verified every API field, including signed values and empty strings; bad credentials and schemas rejected.")


if __name__ == "__main__":
    main()
