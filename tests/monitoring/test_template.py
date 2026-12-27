import re
import unittest
import uuid
import yaml

from contract import fields, TEMPLATE, TEMPLATE_NAME, MASTER, DELTA, SIGNED


class TemplateTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.export = yaml.safe_load(TEMPLATE.read_text(encoding="utf-8"))["zabbix_export"]
        cls.template, = cls.export["templates"]
        cls.items = cls.template["items"]
        cls.keys = {item["key"]: item for item in cls.items}

    def test_exact_metrics_contract(self):
        self.assertEqual(self.export["version"], "7.4")
        self.assertEqual(self.template["template"], TEMPLATE_NAME)
        self.assertEqual(len(self.items), len(self.keys))
        self.assertEqual(set(self.keys), {f"v380.{name}" for name in fields()} | {MASTER, DELTA})
        for name, kind in fields().items():
            with self.subTest(field=name):
                item = self.keys[f"v380.{name}"]
                self.assertEqual(item["type"], "DEPENDENT")
                self.assertEqual(item["master_item"], {"key": MASTER})
                self.assertEqual(item["preprocessing"], [{"type": "JSONPATH", "parameters": [f"$.{name}"]}])
                expected = "CHAR" if kind == "string" else (
                    "FLOAT" if kind == "double" or name in SIGNED else "UNSIGNED")
                self.assertEqual(item["value_type"], expected)

    def test_master_security(self):
        item = self.keys[MASTER]
        self.assertEqual(item["type"], "HTTP_AGENT")
        self.assertEqual(item["authtype"], "BASIC")
        self.assertEqual(item["url"], '{$V380.SCHEME}://{$V380.HOST}:{$V380.HTTP.PORT}/api/metrics')
        self.assertEqual(item["status_codes"], "200")
        self.assertEqual(item["follow_redirects"], "NO")
        self.assertEqual(item["verify_peer"], "YES")
        self.assertEqual(item["verify_host"], "YES")
        self.assertEqual(item["preprocessing"][0]["type"], "JAVASCRIPT")
        macros = {macro["macro"]: macro for macro in self.template["macros"]}
        self.assertEqual(macros['{$V380.PASSWORD}']['type'], "SECRET_TEXT")
        self.assertFalse(macros['{$V380.PASSWORD}'].get("value"))
        self.assertEqual(macros['{$V380.UPDATE.INTERVAL}']['value'], "30s")

    def test_uuid_and_trigger_references(self):
        triggers = self.export["triggers"] + [trigger for item in self.items for trigger in item.get("triggers", [])]
        self.assertEqual(len(triggers), 6)
        ids = [node["uuid"] for node in self.export["template_groups"] + [self.template] + self.items + triggers]
        self.assertEqual(len(ids), len(set(ids)))
        for value in ids:
            self.assertEqual(uuid.UUID(value).hex, value)
            self.assertEqual(uuid.UUID(value).version, 4)
        for trigger in triggers:
            keys = re.findall(r"/V380 Decoder by HTTP/([\w.]+)", trigger["expression"])
            self.assertTrue(keys)
            self.assertTrue(set(keys) <= self.keys.keys())
        for key in ("v380.stream_connected", "v380.video_healthy"):
            trigger, = [t for t in triggers if f"max(/{TEMPLATE_NAME}/{key},2m)" in t["expression"]]
            self.assertIn("#1:now-2m", trigger["expression"])
            self.assertIn("nodata(", trigger["expression"])

    def test_reconnect_delta(self):
        delta = self.keys[DELTA]
        self.assertEqual(delta["master_item"], {"key": MASTER})
        self.assertEqual(delta["preprocessing"], [
            {"type": "JSONPATH", "parameters": ["$.reconnect_attempts_total"]},
            {"type": "SIMPLE_CHANGE", "parameters": [""]}])
        self.assertTrue(any(f"sum(/{TEMPLATE_NAME}/{DELTA},5m)>=3" in t["expression"]
                            for t in self.export["triggers"]))


if __name__ == "__main__":
    unittest.main()
