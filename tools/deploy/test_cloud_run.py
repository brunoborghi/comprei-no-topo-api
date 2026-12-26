import json
import unittest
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

    def test_round_trip_preserves_commas_and_omits_secrets(self):
        existing = {"env": [{"name": "MANUAL", "value": "keep"},
                            {"name": "MARKET_SYNC_SECRET", "valueFrom": {}}]}
        result = json.loads(json.dumps(deploy.settings(existing, self.env)))
        self.assertEqual(result, dict(self.env, MANUAL="keep"))
        self.assertNotIn("MARKET_SYNC_SECRET", deploy.secrets(self.env))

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

    def simulate(self, routes, failed_url=None):
        self.switches = []
        self.probes = []
        states = iter(routes)

        def gcloud(*args):
            if args[1] == "describe":
                return {"status": {"traffic": next(states)}}
            self.switches.append(args[-1])

        def smoke(url):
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
