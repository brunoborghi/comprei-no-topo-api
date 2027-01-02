import json
import re
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import cloud_run as deploy


class DeploymentTests(unittest.TestCase):
    def setUp(self):
        self.env = {key: "" for key in deploy.KEYS}
        self.env.update({
            "CORS_ALLOWED_ORIGINS": "https://other.example.test," + deploy.WEB,
            "ALLOWED_EMAILS": "a@example.test,b@example.test",
            "ADMIN_EMAILS": "a@example.test",
            "Market__OfficialOwners": "A,B",
            "OAUTH_REDIRECT_URIS": "a=https://a.test/path,b=https://b.test/path",
        })
        self.old = [{"revisionName": "previous", "percent": 100},
                    {"revisionName": "candidate", "tag": "check", "url": "https://tag.test"}]
        self.new = [{"revisionName": "candidate", "percent": 100}]

    def test_sign_in_domain_is_a_host_or_the_default_of_the_service(self):
        for value in ("", "auth.example.test", "demo-project.firebaseapp.com"):
            result = deploy.settings({"env": []}, dict(self.env, FIREBASE_AUTH_DOMAIN=value))
            self.assertEqual(result["FIREBASE_AUTH_DOMAIN"], value)
        for value in ("https://auth.example.test", "auth.example.test/", "auth", "auth..test", "a b.test", "auth.example.test:443"):
            with self.subTest(value=value), self.assertRaisesRegex(RuntimeError, "Invalid FIREBASE_AUTH_DOMAIN"):
                deploy.settings({"env": []}, dict(self.env, FIREBASE_AUTH_DOMAIN=value))

    def test_candidate_tag_fits_real_cloud_run_service_and_is_unique_per_attempt(self):
        service = "comprei-no-topo-api-dotnet10"
        env = dict(self.env, CLOUD_RUN_SERVICE=service, RUNTIME="runtime",
                   GITHUB_RUN_ID="52138835237", RUNNER_TEMP=tempfile.gettempdir())
        for attempt in ("1", "2"):
            with self.subTest(attempt=attempt), patch.dict(deploy.os.environ, env, GITHUB_RUN_ATTEMPT=attempt), \
                    patch.object(deploy, "gcloud") as cli, patch.object(deploy, "release") as release, \
                    patch.object(deploy, "verify_revision"):
                cli.return_value = {"status": {"traffic": self.old},
                                    "spec": {"serviceAccountName": "runtime", "containers": [{}]}}
                deploy.deploy("source")
                command = next(c.args for c in cli.call_args_list if c.args[0] == "deploy")
                tag = command[command.index("--tag") + 1]
                self.assertLessEqual(len(service) + len(tag), 46)
                self.assertEqual(tag, f"gh-52138835237-{attempt}")
                self.assertIn("--no-traffic", command)
                release.assert_called_once_with(service, "", "previous", f"{service}-{tag}", tag)
                cli.assert_called_with("services", "update-traffic", service, f"--remove-tags={tag}")

    def test_oversized_tag_rejected_before_cloud_access(self):
        with patch.dict(deploy.os.environ, CLOUD_RUN_SERVICE="s" * 31, RUNTIME="runtime",
                        GITHUB_RUN_ID="52138835237", GITHUB_RUN_ATTEMPT="1"), \
                patch.object(deploy, "gcloud") as cli:
            with self.assertRaisesRegex(RuntimeError, "46"):
                deploy.deploy("source")
            cli.assert_not_called()

    def test_round_trip_preserves_commas_and_omits_secrets(self):
        existing = {"env": [{"name": "MANUAL", "value": "keep"},
                            {"name": "MARKET_SYNC_SECRET", "valueFrom": {}}]}
        result = json.loads(json.dumps(deploy.settings(existing, self.env)))
        self.assertEqual(result, dict(self.env, MANUAL="keep"))
        self.assertNotIn("MARKET_SYNC_SECRET", deploy.secrets(self.env))

    def test_product_events_need_the_stream_before_the_key(self):
        self.assertNotIn("GA_API_SECRET", deploy.secrets(self.env))
        on = dict(self.env, GA_MEASUREMENT_ID="G-SYNTHETIC1")
        self.assertEqual(deploy.secrets(on)["GA_API_SECRET"], "GA_API_SECRET")
        self.assertEqual(deploy.settings({"env": []}, on)["GA_MEASUREMENT_ID"], "G-SYNTHETIC1")
        self.assertNotIn("GA_API_SECRET", deploy.settings({"env": []}, on))
        for value in ("g-lower", "UA-1", "G-1 ", "G-1&api_secret=x"):
            with self.subTest(value=value), self.assertRaisesRegex(RuntimeError, "GA_MEASUREMENT_ID"):
                deploy.settings({"env": []}, dict(self.env, GA_MEASUREMENT_ID=value))

    def test_brapi_settings_reach_the_service_and_are_checked(self):
        chosen = {"BRAPI_DAILY_BUDGET": "12000", "BRAPI_QUOTE_DAILY_BUDGET": "6000", "BRAPI_RECONCILE_BUDGET": "200",
                  "BRAPI_BATCH_SIZE": "20", "BRAPI_MAX_CONCURRENCY": "8", "BRAPI_MONTHLY_QUOTA": "500000",
                  "MARKET_B3_PRIMARY": "yahoo"}
        result = deploy.settings({"env": []}, dict(self.env, **chosen))
        self.assertEqual({key: result[key] for key in chosen}, chosen)
        for key, value in [("BRAPI_DAILY_BUDGET", "12.000"), ("BRAPI_BATCH_SIZE", "-1"), ("MARKET_B3_PRIMARY", "Yahoo")]:
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, key):
                deploy.settings({"env": []}, dict(self.env, **{key: value}))

    def test_config_source_reaches_the_service_and_is_checked(self):
        for value in ("", "platform", "env"):
            self.assertEqual(deploy.settings({"env": []}, dict(self.env, CONFIG_SOURCE=value))["CONFIG_SOURCE"], value)
        for value in ("ENV", "firestore"):
            with self.subTest(value=value), self.assertRaisesRegex(RuntimeError, "CONFIG_SOURCE"):
                deploy.settings({"env": []}, dict(self.env, CONFIG_SOURCE=value))

    def test_disabled_adapters_reach_the_service_as_written(self):
        existing = {"env": [{"name": "DISABLED_MARKET_ADAPTERS", "value": "flow"}]}
        for value in ("investidor10", "fundamentus,investidor10", " Flow , Investidor10,", "", "  "):
            with self.subTest(value=value):
                result = deploy.settings(existing, dict(self.env, DISABLED_MARKET_ADAPTERS=value))
                self.assertEqual(result["DISABLED_MARKET_ADAPTERS"], value)

    def test_unknown_adapter_blocks_the_deploy_by_name(self):
        for value in ("investidor", "flow,investidor", "flow;treasury", "none"):
            with self.subTest(value=value), self.assertRaisesRegex(
                    RuntimeError, "DISABLED_MARKET_ADAPTERS.*" + value.split(",")[-1] + ".*investidor10"):
                deploy.settings({"env": []}, dict(self.env, DISABLED_MARKET_ADAPTERS=value))

    def test_adapters_are_the_ones_of_the_settings_catalog(self):
        root = Path(__file__).resolve().parents[2]
        catalog = (root / "src/CompreiNoTopo.Application/Settings/SettingsCatalog.cs").read_text(encoding="utf-8")
        choices = re.search(r'Choices = \[([^\]]*)\], Env = "DISABLED_MARKET_ADAPTERS"', catalog).group(1)
        self.assertEqual(set(re.findall('"([^"]+)"', choices)), set(deploy.ADAPTERS))

    def test_every_setting_comes_from_the_workflow(self):
        root = Path(__file__).resolve().parents[2]
        workflow = (root / ".github/workflows/deploy-cloudrun.yml").read_text(encoding="utf-8")
        self.assertEqual([key for key in deploy.KEYS if not re.search(rf"^ +{key}: ", workflow, re.M)], [])
        self.assertIn("DISABLED_MARKET_ADAPTERS: ${{ vars.DISABLED_MARKET_ADAPTERS }}", workflow)

    def test_quoted_list_and_absent_origin_block_deploy(self):
        for key, value in [("ADMIN_EMAILS", '"a@example.test"'),
                           ("CORS_ALLOWED_ORIGINS", "https://other.example.test")]:
            with self.assertRaises(RuntimeError):
                deploy.settings({}, dict(self.env, **{key: value}))

    def test_deployed_configuration_must_match(self):
        spec = {"serviceAccountName": "runtime", "containers": [{"env": [
            {"name": "ADMIN_EMAILS", "value": '"a@example.test"'}]}]}
        with self.assertRaises(RuntimeError):
            deploy.verify_revision(spec, {"ADMIN_EMAILS": "a@example.test"}, {}, "runtime")

    def test_only_reviewed_exact_addresses_survive(self):
        existing = {"env": [{"name": "Proxy__KnownProxies", "value": "192.0.2.3"},
                            {"name": "ASPNETCORE_FORWARDEDHEADERS_ENABLED", "value": "true"}]}
        self.assertEqual(deploy.settings(existing, self.env), self.env)
        env = dict(self.env, CLOUD_RUN_API_KNOWN_PROXIES="::ffff:192.0.2.2,192.0.2.2, ::1")
        self.assertEqual(deploy.settings(existing, env)["Proxy__KnownProxies"], "192.0.2.2,::1")
        for invalid in ("0.0.0.0/0", "0.0.0.0", "::", "10.0.0.0/8", "ff02::1", "host", "192.0.2.2,"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                deploy.settings(existing, dict(self.env, CLOUD_RUN_API_KNOWN_PROXIES=invalid))

    def test_health_success_without_proof_blocks_release(self):
        with patch.object(deploy, "urlopen") as fetch:
            response = fetch.return_value.__enter__.return_value
            response.status = 200
            response.geturl.return_value = "https://tag.test/api/v1/health"
            response.headers = {}
            with self.assertRaisesRegex(RuntimeError, "peer unverified"):
                deploy.smoke("https://tag.test")
            self.assertEqual(fetch.call_args.args[0].get_header("X-cnt-proxy-probe"), "1")
            response.headers = {"X-Cnt-Proxy-Verified": "1"}
            response.geturl.return_value = "https://other.test/api/v1/health"
            with self.assertRaisesRegex(RuntimeError, "Health check"):
                deploy.smoke("https://tag.test")

    def simulate(self, routes, failed_url=None):
        self.switches = []
        self.probes = []
        states = iter(routes)

        def gcloud(*args):
            if args[1] == "describe":
                return {"status": {"traffic": next(states)}}
            self.switches.append(args[-1])

        def smoke(url, *, verify_peer=True):
            self.assertEqual(verify_peer, len(self.switches) < 2)
            self.probes.append(url)
            if url == failed_url and self.probes.count(url) == 1:
                raise RuntimeError("preflight")

        with patch.object(deploy, "gcloud", gcloud), patch.object(deploy, "smoke", smoke):
            deploy.release("service", "https://api.test", "previous", "candidate", "check")

    def test_failed_tag_never_receives_traffic(self):
        with self.assertRaisesRegex(RuntimeError, "preflight"):
            self.simulate([self.old], "https://tag.test")
        self.assertEqual(self.switches, [])

    def test_concurrent_change_prevents_promotion(self):
        with self.assertRaisesRegex(RuntimeError, "Concurrent"):
            self.simulate([self.old, self.new])
        self.assertEqual(self.switches, [])

    def test_failed_public_probe_restores_previous(self):
        with self.assertRaisesRegex(RuntimeError, "preflight"):
            self.simulate([self.old, self.old, self.new, self.new, self.old], "https://api.test")
        self.assertEqual(self.switches, ["--to-revisions=candidate=100", "--to-revisions=previous=100"])
        self.assertEqual(self.probes[-1], "https://api.test")

    def test_promote_only_after_tag_check(self):
        self.simulate([self.old, self.old, self.new])
        self.assertEqual(self.switches, ["--to-revisions=candidate=100"])
        self.assertEqual(self.probes, ["https://tag.test", "https://api.test"])
