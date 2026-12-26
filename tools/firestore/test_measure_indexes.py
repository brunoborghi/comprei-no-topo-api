import unittest

from measure_indexes import target, require, check_write, summarise, check_billing, Remote, estimate


class IndexTest(unittest.TestCase):
    def test_only_named_sandbox(self):
        for name in ("(default)", "prod", "cnt-e06-any", "cnt-e06-000000000000/other"):
            with self.assertRaises(ValueError):
                target(name)
        self.assertTrue(target("cnt-e06-123456789abc").endswith("/cnt-e06-123456789abc"))

    def test_only_synthetic_user(self):
        root = "projects/demo-e01-123456789a/databases/(default)/documents"
        for name in ("users/other/assets/TEST3", "users/synthetic/private/test",
                     "users/synthetic/transactions/../prod", "users/synthetic/transactions/other"):
            with self.assertRaises(ValueError):
                check_write(root, {"delete": root + "/" + name})
        check_write(root, {"delete": root + "/users/synthetic/transactions/t000001"})

    def test_charge_minimum_and_repeat(self):
        result = summarise([{"calls": 5, "reads": 1, "returned": 0,
                             "scanned": 0, "indexBillable": 0, "minimum": 1},
                            {"calls": 2, "reads": 21, "returned": 20,
                             "scanned": 25, "indexBillable": 25, "minimum": 0}], 3, 4)
        self.assertEqual(54, result["readOps"])
        self.assertEqual(5, result["minimum"])
        self.assertEqual(50, result["scanned"])
        self.assertEqual(50, result["indexBillable"])

    def test_refuse_if_failed(self):
        with self.assertRaises(ValueError):
            require(False)

    def test_empty_response_omits_results_returned(self):
        remote = Remote.__new__(Remote)
        remote.ops = 0
        remote.send = lambda *_: [{"explainMetrics": {
            "planSummary": {"indexesUsed": [{"properties": "(__name__ ASC)"}]},
            "executionStats": {"executionDuration": "0.002s", "readOperations": "1", "debugStats": {
                "index_entries_scanned": "0", "documents_scanned": "0",
                "billing_details": {"documents_billable": "0", "index_entries_billable": "0",
                                    "min_query_cost": "1"}}}}}]
        probe = remote.explain("test", {}, 0)
        check_billing(dict(probe, calls=1))
        self.assertEqual(1, remote.ops)
        with self.assertRaises(ValueError):
            remote.explain("test", {}, 1)

    def test_only_billable_entries_generate_batches(self):
        p = dict(calls=1, returned=2, docsBillable=2, documentsScanned=2, scanned=1500,
                 indexBillable=0, minimum=0, reads=2, indexes=[{"properties": "(date ASC, __name__ ASC)"}])
        check_billing(p)
        check_billing(dict(p, indexBillable=1001, reads=4))
        for change in (dict(indexBillable=1), dict(minimum=1), dict(docsBillable=1),
                       dict(reads=3), dict(indexes=[]), dict(scanned=-1)):
            with self.assertRaises(ValueError):
                check_billing({**p, **change})

    def test_limits_before_remote(self):
        for probes, writes in ((301, 0), (161, 0), (1, 8001)):
            with self.assertRaises(ValueError):
                estimate({"sample": {"probes": [{"Returned": 250}] * probes, "commits": {-1: [[{}] * writes]}}})
