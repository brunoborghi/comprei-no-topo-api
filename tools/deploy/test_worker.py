import unittest

from render_worker import manifest


class WorkerManifestTests(unittest.TestCase):
    def setUp(self):
        self.api = {
            "serviceAccountName": "api@test.invalid",
            "containers": [{
                "image": "example.invalid/application@sha256:" + "1" * 64,
                "env": [
                    {"name": "FIRESTORE_PROJECT_ID", "value": "test"},
                    {"name": "FIRESTORE_DATABASE_ID", "value": "(default)"},
                    {"name": "ALLOWED_EMAILS", "value": "private"},
                    {"name": "Market__OfficialOwners", "value": "private"},
                    {"name": "OAUTH_JWT_SECRET", "valueFrom": {"secretKeyRef": {"name": "private"}}},
                    {"name": "BRAPI_TOKEN", "valueFrom": {"secretKeyRef": {"name": "BRAPI_TOKEN"}}},
                    {"name": "RETURN_PRICE_SHA256", "value": "price-release"},
                    {"name": "Jobs__Role", "value": "compatibility"},
                ],
            }]
        }

    def test_dedicated_service_starts_in_rehearsal_without_investor_credentials(self):
        data = manifest(self.api, "worker@test.invalid")
        spec = data["spec"]["template"]["spec"]
        self.assertEqual(spec["serviceAccountName"], "worker@test.invalid")
        self.assertNotIn("private", str(data))
        self.assertEqual(spec["containerConcurrency"], 1)
        env = {v["name"]: v for v in spec["containers"][0]["env"]}
        self.assertEqual(env["Jobs__Role"]["value"], "rehearsal")
        self.assertEqual(env["RETURN_PRICE_SHA256"]["value"], "price-release")
        self.assertIn("valueFrom", env["Market__OfficialOwners"])
        self.assertIn("valueFrom", env["BRAPI_TOKEN"])
        self.assertEqual(env["FIRESTORE_DATABASE_ID"]["value"], "(default)")

    def test_worker_keeps_the_brapi_settings_of_the_api(self):
        chosen = {"BRAPI_DAILY_BUDGET": "12000", "BRAPI_QUOTE_DAILY_BUDGET": "6000", "BRAPI_RECONCILE_BUDGET": "200",
                  "BRAPI_BATCH_SIZE": "20", "BRAPI_MAX_CONCURRENCY": "8", "BRAPI_MONTHLY_QUOTA": "500000",
                  "MARKET_B3_PRIMARY": "yahoo"}
        self.api["containers"][0]["env"].extend({"name": k, "value": v} for k, v in chosen.items())
        env = manifest(self.api, "worker@test.invalid")["spec"]["template"]["spec"]["containers"][0]["env"]
        self.assertEqual({v["name"]: v["value"] for v in env if v["name"] in chosen}, chosen)

    def test_worker_sends_product_events_only_when_the_api_does(self):
        def env():
            return manifest(self.api, "worker@test.invalid")["spec"]["template"]["spec"]["containers"][0]["env"]
        self.assertEqual([v for v in env() if v["name"].startswith("GA_")], [])
        stream = {"name": "GA_MEASUREMENT_ID", "value": "G-SYNTHETIC1"}
        key = {"name": "GA_API_SECRET", "valueFrom": {"secretKeyRef": {"name": "GA_API_SECRET", "key": "latest"}}}
        self.api["containers"][0]["env"].extend([stream, key, {"name": "GA_API_SECRET_COPY", "value": "private"}])
        self.assertEqual([v for v in env() if v["name"].startswith("GA_")], [stream, key])

    def test_worker_knows_the_project_that_sends_the_push(self):
        self.api["containers"][0]["env"].append({"name": "FIREBASE_PROJECT_ID", "value": "demo-push"})
        env = manifest(self.api, "worker@test.invalid")["spec"]["template"]["spec"]["containers"][0]["env"]
        self.assertIn({"name": "FIREBASE_PROJECT_ID", "value": "demo-push"}, env)

    def test_worker_keeps_the_disabled_adapters_of_the_api(self):
        source = self.api["containers"][0]["env"]
        for value in ("investidor10", "", " Flow , Investidor10,"):
            with self.subTest(value=value):
                chosen = {"name": "DISABLED_MARKET_ADAPTERS", "value": value}
                self.api["containers"][0]["env"] = [*source, chosen]
                env = manifest(self.api, "worker@test.invalid")["spec"]["template"]["spec"]["containers"][0]["env"]
                self.assertEqual([v for v in env if v["name"] == chosen["name"]], [chosen])

    def test_worker_turns_nothing_off_when_the_api_does_not(self):
        self.assertNotIn("DISABLED_MARKET_ADAPTERS", str(manifest(self.api, "worker@test.invalid")))

    def test_unknown_adapter_set_by_hand_in_the_api_blocks_the_manifest(self):
        self.api["containers"][0]["env"].append({"name": "DISABLED_MARKET_ADAPTERS", "value": "flow,investidor"})
        with self.assertRaisesRegex(RuntimeError, "DISABLED_MARKET_ADAPTERS.*investidor.*investidor10"):
            manifest(self.api, "worker@test.invalid")

    def test_worker_ignores_the_platform_when_the_api_does(self):
        self.api["containers"][0]["env"].append({"name": "CONFIG_SOURCE", "value": "env"})
        env = manifest(self.api, "worker@test.invalid")["spec"]["template"]["spec"]["containers"][0]["env"]
        self.assertIn({"name": "CONFIG_SOURCE", "value": "env"}, env)

    def test_rejects_api_identity_unknown_role_or_mutable_image(self):
        with self.assertRaises(ValueError):
            manifest(self.api, "api@test.invalid")
        with self.assertRaises(ValueError):
            manifest(self.api, "worker@test.invalid", "compatibility")
        self.api["containers"][0]["image"] = "example.invalid/app:latest"
        with self.assertRaises(ValueError):
            manifest(self.api, "worker@test.invalid")

    def test_worker_does_not_inherit_api_proxies(self):
        self.api["containers"][0]["env"].append({"name": "Proxy__KnownProxies", "value": "192.0.2.1"})
        data = manifest(self.api, "worker@test.invalid", known_proxies="192.0.2.2")
        self.assertNotIn("192.0.2.1", str(data))
        self.assertIn("192.0.2.2", str(data))
        self.assertNotIn("Proxy__KnownProxies", str(manifest(self.api, "worker@test.invalid")))

    def test_mounts_must_be_read_only(self):
        self.api["volumes"] = [{"name": "release", "csi": {"driver": "gcsfuse.run.googleapis.com"}}]
        with self.assertRaises(ValueError):
            manifest(self.api, "worker@test.invalid", "worker")
        self.api["volumes"][0]["csi"]["readOnly"] = True
        spec = manifest(self.api, "worker@test.invalid", "worker")["spec"]["template"]["spec"]
        self.assertEqual(spec["volumes"], self.api["volumes"])
