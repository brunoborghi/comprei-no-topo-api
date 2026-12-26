import json
import unittest

from authority import Blocked, field, plan
from density import measure, roots, size


def fixture():
    user = "users/hidden"
    owner = field("hidden")
    revision = {"ownerId": owner, "revision": field(2), "transactions": field(18)}
    api = {user: {"ownerId": owner}, user + "/consolidated/revision": revision,
           user + "/consolidated/summary": {"projectionRevision": field(2), "ownerId": owner}}
    for i in range(18):
        api[user + f"/transactions/key{i}"] = {
            "ownerId": owner, "date": field("2020-03-01" if i else "2020-04-01"),
            "totalBrl": field(23456.5), "notes": field("private"), "type": field("Compra")}
    named = {user: {"ownerId": owner, "classTargets": field({})},
             user + "/transactions/old": {"ownerId": owner}}
    return {"roots": roots(), "plan": plan({"api": api, "named": named}, ["hidden"],
            aligned=[user], policy="archive-legacy")}


class DensityTest(unittest.TestCase):
    def test_api_only_no_paths_dates_or_values(self):
        result = measure(fixture())
        self.assertEqual({1: 1, 17: 1}, result["daysByCount"])
        self.assertEqual(18, result["rows"])
        self.assertEqual(3, result["blocks"])
        for marker in ["hidden", "key0", "2020-", "23456", "private", "old"]:
            self.assertNotIn(marker, json.dumps(result))

    def test_rejects_modified_scope_and_manifest(self):
        for change in (lambda r: r["roots"].update(api="wrong"),
                       lambda r: r["plan"].update(verified=[]),
                       lambda r: r["plan"]["source"]["api"]["users/hidden/transactions/key0"].update(date=field("2020-04-02")),
                       lambda r: r["plan"].update(aligned=[])):
            record = fixture()
            change(record)
            with self.assertRaises(Blocked):
                measure(record)

    def test_fails_on_missing_row_bad_date_or_owner_even_with_new_manifest(self):
        for key, value in [("date", "2024-02-30"), ("ownerId", "other"), ("drop", "")]:
            record = fixture()
            proposal = record["plan"]
            api = proposal["source"]["api"]
            path = "users/hidden/transactions/key0"
            if key == "drop":
                del api[path]
            else:
                api[path][key] = field(value)
            record["plan"] = plan(proposal["source"], ["hidden"], aligned=["users/hidden"], policy="archive-legacy")
            with self.assertRaises(Blocked):
                measure(record)

    def test_size_uses_utf8_and_typed_fields(self):
        self.assertEqual(3, size(field("á")))
        self.assertEqual(8, size(field(23456.5)))
        self.assertEqual(32 + 2 + 1, size(field({"k": True})))
        with self.assertRaises(Blocked):
            size({"unknownValue": "x"})
