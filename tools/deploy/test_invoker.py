import re
from pathlib import Path
import unittest


class PrivateInvocationTests(unittest.TestCase):
    def test_cloud_identity_and_job_authorization_are_distinct(self):
        files = Path(__file__).resolve().parents[2] / ".github/workflows"
        for name in ("sync-investor-flow", "sync-official-market-data", "sync-portfolio-fundamentals", "evaluate-alerts"):
            with self.subTest(job=name):
                workflow = (files / f"{name}.yml").read_text(encoding="utf-8")
                self.assertIn("google-github-actions/auth@9f7340860df7cdfaba9f643d21e26ff0024a5e77", workflow)
                self.assertIn("github.ref == 'refs/heads/main'", workflow)
                self.assertIn("service_account: cnt-market-invoker@comprei-no-topo-api.iam.gserviceaccount.com", workflow)
                self.assertIn("create_credentials_file: false", workflow)
                self.assertIn("id_token_audience: https://comprei-no-topo-market-worker-i6znx5ibea-wl.a.run.app", workflow)
                self.assertIn('test -n "$CLOUD_RUN_TOKEN"', workflow)
                self.assertIn('X-Serverless-Authorization: Bearer $CLOUD_RUN_TOKEN', workflow)
                self.assertIn('"$'+'{edge[@]}"', workflow)
                self.assertIn('audience=urn%3Acomprei-no-topo%3Amarket-sync', workflow)
                self.assertIn('-H "Authorization: Bearer $token"', workflow)
                self.assertNotIn("GCP_SERVICE_ACCOUNT", workflow)
                self.assertNotIn("credentials_json", workflow)

    def test_alerts_have_their_schedule_ready_and_off(self):
        workflow = (Path(__file__).resolve().parents[2] / ".github/workflows/evaluate-alerts.yml").read_text(encoding="utf-8")
        triggers = workflow.split("\non:\n", 1)[1].split("\n\n", 1)[0]
        active = [line for line in triggers.splitlines() if not line.lstrip().startswith("#")]
        self.assertEqual(["  workflow_dispatch:"], active)
        self.assertEqual(["*/5 13-21 * * 1-5", "30 23 * * *"], re.findall(r"#\s+- cron: '([^']+)'", triggers))
        self.assertIn("/api/v1/admin/alerts/evaluate", workflow)
