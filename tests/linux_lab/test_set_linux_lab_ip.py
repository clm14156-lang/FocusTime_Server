import copy
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "set-linux-lab-ip.py"
spec = importlib.util.spec_from_file_location("linux_lab", SCRIPT)
lab = importlib.util.module_from_spec(spec)
spec.loader.exec_module(lab)


class LabIpTests(unittest.TestCase):
    def test_only_assigned_non_loopback_ipv4_is_accepted(self):
        addresses = [{"addr_info": [{"local": "192.168.1.13"}, {"local": "127.0.0.1"}]}]
        with patch.object(lab, "run", return_value=json.dumps(addresses)):
            self.assertEqual("192.168.1.13", lab.local_ip("192.168.1.13"))
            for value in ("192.168.1.8", "127.0.0.1", "0.0.0.0", "224.0.0.1", "::1"):
                with self.assertRaises(ValueError):
                    lab.local_ip(value)

    def test_auto_ip_uses_route_source_without_sending_a_request(self):
        answers = [json.dumps([{"addr_info": [{"local": "192.168.1.13"}]}]),
                   json.dumps([{"prefsrc": "192.168.1.13"}])]
        with patch.object(lab, "run", side_effect=answers) as runner:
            self.assertEqual("192.168.1.13", lab.local_ip(None))
            self.assertEqual(["ip", "-j", "-4", "route", "get", "1.1.1.1"], runner.call_args.args[0])

    def test_nginx_rewrites_ip_bound_listen_and_keeps_internal_website_proxy(self):
        original = ("listen 192.168.1.8:8443 ssl;\nserver_name 192.168.1.8 localhost;\n"
                    "proxy_pass http://192.168.1.8:5080;\nproxy_pass http://127.0.0.1:5176;\n"
                    "ssl_certificate /etc/nginx/tls/admin.crt;\n")
        updated = lab.rewrite_nginx(original, "192.168.1.13")
        self.assertIn("listen 192.168.1.13:8443 ssl", updated)
        self.assertIn("server_name 192.168.1.13 localhost", updated)
        self.assertIn("proxy_pass http://127.0.0.1:5080", updated)
        self.assertIn("proxy_pass http://127.0.0.1:5176", updated)
        self.assertNotIn("192.168.1.8", updated)
        self.assertEqual(updated, lab.rewrite_nginx(updated, "192.168.1.13"))

    def test_models_keep_database_volume_and_remove_old_api_ip_binding(self):
        model = {"services": {
            "api": {"ports": [{"host_ip": "192.168.1.8", "published": "5080", "target": 8080}],
                    "environment": {"ConnectionStrings__Database": "Password=example$only"}},
            "db": {"volumes": [{"type": "volume", "source": "postgres_data", "target": "/var/lib/postgresql"}]}},
            "volumes": {"postgres_data": {"name": "existing_postgres_data"}}}
        original = copy.deepcopy(model)
        result = lab.configure_model({"model": model, "roles": {"api": "api"}}, "192.168.1.13", Path("/tls/admin.crt"))
        ports = result["services"]["api"]["ports"]
        self.assertEqual(["127.0.0.1", "192.168.1.13"], [port["host_ip"] for port in ports])
        self.assertEqual(original["services"]["db"], result["services"]["db"])
        self.assertEqual(original["volumes"], result["volumes"])
        self.assertEqual(original, model)
        self.assertEqual("Password=example$$only", lab.escaped_model(result)["services"]["api"]["environment"]["ConnectionStrings__Database"])

    def test_website_origin_and_trust_are_updated_together_without_duplicate_mounts(self):
        project = {"roles": {"website": "website"}, "model": {"services": {"website": {
            "network_mode": "host", "environment": {"PORT": "5176"}, "volumes": []}}}}
        certificate = Path("/tls/admin.crt")
        first = lab.configure_model(project, "192.168.1.13", certificate)
        second = lab.configure_model({**project, "model": first}, "192.168.1.14", certificate)
        site = second["services"]["website"]
        self.assertEqual("5176", site["environment"]["PORT"])
        self.assertEqual("https://192.168.1.14:8443", site["environment"]["FOCUSTIME_API_BASE_URL"])
        self.assertEqual(site["environment"]["FOCUSTIME_API_BASE_URL"], site["environment"]["FOCUSTIME_WEBSITE_ORIGIN"])
        self.assertEqual(1, len(site["volumes"]))
        self.assertTrue(site["volumes"][0]["read_only"])

    def test_bridge_network_admin_uses_host_ip_and_updates_its_published_port(self):
        project = {"roles": {"admin": "admin"}, "host_network": {"admin": False}, "model": {
            "services": {"admin": {"environment": {"FOCUSTIME_API_TARGET": "http://192.168.1.8:5080"},
                                    "ports": [{"target": 443, "published": "8444", "host_ip": "192.168.1.8"}]}}}}
        result = lab.configure_model(project, "192.168.1.13", Path("/tls/admin.crt"))
        self.assertEqual("192.168.1.13", result["services"]["admin"]["ports"][0]["host_ip"])
        self.assertEqual("http://192.168.1.13:5080", result["services"]["admin"]["environment"]["FOCUSTIME_API_TARGET"])
        self.assertIn("proxy_pass http://192.168.1.13:5080;",
                      lab.rewrite_nginx("proxy_pass http://192.168.1.8:5080;", "192.168.1.13", "192.168.1.13"))

    def test_certificate_host_path_uses_the_specific_bind_mount(self):
        container = {"Mounts": [
            {"Type": "bind", "Source": "/config", "Destination": "/etc/nginx"},
            {"Type": "bind", "Source": "/certificates", "Destination": "/etc/nginx/tls"}]}
        self.assertEqual(Path("/certificates/admin.crt"), lab.host_path(container, "/etc/nginx/tls/admin.crt"))
        with self.assertRaises(RuntimeError):
            lab.host_path(container, "/etc/nginx-extra/admin.crt")

    @unittest.skipUnless(shutil.which("openssl"), "OpenSSL is required")
    def test_certificate_is_reused_for_same_ip_and_regenerated_after_ip_change(self):
        with tempfile.TemporaryDirectory() as directory:
            crt, key = Path(directory) / "admin.crt", Path(directory) / "admin.key"
            lab.ensure_certificate(crt, key, "192.168.1.13")
            original = crt.read_bytes()
            lab.ensure_certificate(crt, key, "192.168.1.13")
            self.assertEqual(original, crt.read_bytes())
            lab.ensure_certificate(crt, key, "192.168.1.14")
            self.assertNotEqual(original, crt.read_bytes())
            verified = subprocess.run(["openssl", "verify", "-CAfile", str(crt), "-verify_ip",
                                       "192.168.1.14", str(crt)], capture_output=True)
            self.assertEqual(0, verified.returncode)


if __name__ == "__main__":
    unittest.main()
