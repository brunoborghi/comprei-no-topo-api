import copy
import io
import json
import unittest
from unittest.mock import patch

import firestore_cutover
from authority import Blocked, destination, execute, field, freeze, plan
from test_authority import ALERT, ITEM, PRODUCT, REV, UID, USER, Memory, row, sample


def archive_data():
    data = sample()
    data["api"][USER] = row(classTargets={"ABC": 85}, targetRevision=12)
    data["api"][ITEM] = row(totalBrl=100, ticker="XYZ")
    data["api"][REV] = row(revision=9)
    data["named"][USER].update(fireTarget=field({"amount": 1}), custom=field({"classTargets": 10}),
                                updatedAt={"timestampValue": "2025-01-01T00:00:00Z"})
    data["named"][USER + "/operations/pre"] = row(action="legacy")
    return data


class ArchiveStore(Memory):
    def verified(self, data):
        return [UID]


class ArchiveTests(unittest.TestCase):
    def test_archive_never_writes_api_alerts_or_subcollections(self):
        before = archive_data()
        proposal = plan(before, [UID], policy="archive-legacy")
        self.assertFalse(proposal["blocked"])
        self.assertEqual("archive-legacy", proposal["policy"])
        self.assertEqual(1, len(proposal["ops"]))
        op = proposal["ops"][0]
        self.assertEqual("named", op["side"])
        self.assertEqual([USER], list(op["after"]))
        self.assertEqual(["classTargets", "fireTarget", "targetRevision"], op["mask"])
        expected = copy.deepcopy(before)
        for name in op["mask"]:
            del expected["named"][USER][name]
        self.assertEqual(expected, destination(proposal))
        self.assertNotIn(ALERT, expected["named"])
        self.assertNotIn(PRODUCT, expected["api"])
        db = ArchiveStore(before)
        execute(db, proposal)
        self.assertEqual(expected, db.data)
        self.assertEqual(1, execute(db, proposal))
        self.assertEqual(1, db.calls)
        execute(db, json.loads(json.dumps(proposal)), reverse=True)
        self.assertEqual(before, db.data)
        self.assertEqual(2, db.calls)
        self.assertEqual(before, proposal["source"])
        self.assertFalse(plan(expected, [UID], policy="archive-legacy")["ops"])

    def test_archive_refuses_foreign_owners_unknown_identity_or_in_progress_transfer(self):
        for reason in ("unverified", "missing", "typed", "foreign", "named", "api", "transfer"):
            with self.subTest(reason=reason):
                data = archive_data()
                if reason == "missing": del data["named"][USER]["ownerId"]
                if reason == "typed": data["named"][USER]["ownerId"] = field(5)
                if reason == "foreign": data["named"][USER]["ownerId"] = field("other")
                if reason == "named": data["named"][ITEM]["ownerId"] = field("other")
                if reason == "api": data["api"][ITEM]["ownerId"] = field("other")
                if reason == "transfer": data["api"][REV]["transfer"] = field("active")
                proposal = plan(data, [] if reason == "unverified" else [UID], policy="archive-legacy")
                self.assertTrue(proposal["blocked"])
                db = ArchiveStore(data)
                with self.assertRaises(Blocked):
                    execute(db, proposal)
                self.assertEqual(0, db.calls)

    def test_archive_rechecks_identity_manifest_and_concurrent_changes(self):
        before = archive_data()
        for reason in ("edited", "revoked", "api", "policy", "mask", "new"):
            with self.subTest(reason=reason):
                db = ArchiveStore(before)
                proposal = plan(before, [UID], policy="archive-legacy")
                if reason == "edited": db.data["named"][USER]["theme"] = field("light")
                if reason == "revoked": db.verified = lambda _: []
                if reason == "api": proposal["ops"][0]["side"] = "api"
                if reason == "policy": proposal["policy"] = "merge"
                if reason == "mask": proposal["ops"][0]["mask"].append("theme")
                if reason == "new": db.data["api"][REV]["revision"] = field(10)
                with self.assertRaises(Blocked):
                    execute(db, proposal)
                self.assertEqual(0, db.calls)
        with self.assertRaises(Blocked):
            plan(before, [UID], policy="typo")

    def test_production_inventory_requires_policy_before_access(self):
        with patch("sys.argv", ["script", "inventory", "private", "--production"]), \
                patch("sys.stderr", new_callable=io.StringIO), patch.object(firestore_cutover, "Firestore") as db:
            with self.assertRaises((SystemExit, Blocked)):
                firestore_cutover.main()
            db.assert_not_called()

    def test_archive_uses_only_masked_conditional_writes(self):
        db = firestore_cutover.Firestore()
        before = archive_data()
        op = plan(before, [UID], policy="archive-legacy")["ops"][0]
        with patch.object(db, "send", return_value={"writeResults": [{}]}) as send:
            with self.assertRaises(Blocked): db.commit(op)
            send.assert_not_called()
            db.times[("named", USER)] = "stamp"
            db.commit(op)
            url, payload = send.call_args.args
            self.assertEqual(db.url + "/" + db.roots["named"] + ":commit", url)
            change, = payload["writes"]
            self.assertEqual({"updateTime": "stamp"}, change["currentDocument"])
            self.assertEqual({"fieldPaths": op["mask"]}, change["updateMask"])
            self.assertEqual({}, change["update"]["fields"])
            db.commit({**op, "after": {USER: before["named"][USER]}})
            restore, = send.call_args.args[1]["writes"]
            self.assertEqual({k: before["named"][USER][k] for k in op["mask"]}, restore["update"]["fields"])
            self.assertEqual(freeze(before), freeze(archive_data()))
