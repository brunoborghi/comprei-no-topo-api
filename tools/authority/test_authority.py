import copy
import unittest

from authority import Blocked, plan, execute, destination, freeze, inspect_all, field

UID = "owner"
USER = "users/" + UID
PRODUCT = USER + "/customProducts/p1"
ITEM = USER + "/transactions/t1"
REV = USER + "/consolidated/revision"
ALERT = USER + "/priceAlerts/p1"
F = field


def row(**props):
    return {k: F(v) for k, v in dict(ownerId=UID, **props).items()}


def sample():
    return {"api": {ALERT: row(ticker="XYZ", ruleType="above_price", targetValue=1.0, active=True, note="")},
            "named": {USER: row(theme="dark", classTargets={"fii": 100.0}, targetRevision=4),
                      PRODUCT: row(code="AB", name="Banco", category="CDB", institution="Banco",
                                   curveType="pct_cdi", rateValue=100.0),
                      ITEM: row(customProductId="p1", date="2025-01-15", type="Compra", assetClass="CDB",
                                totalBrl=100.25, quantity=1, unitPrice=100.25)}}


class Memory:
    def __init__(self, data):
        self.data = copy.deepcopy(data)
        self.calls = 0

    def snapshot(self):
        return copy.deepcopy(self.data)

    def commit(self, op):
        self.calls += 1
        for path, item in op["after"].items():
            if item is None:
                self.data[op["side"]].pop(path)
            else:
                self.data[op["side"]][path] = copy.deepcopy(item)


class TestAuthority(unittest.TestCase):
    def test_disjoint_ids_do_not_prove_distinct_investments(self):
        for collection in ("assets","transactions"):
            with self.subTest(collection=collection):
                data=sample()
                props=dict(ticker="ABC", assetClass="Equity", date="2026-12-09", type="Compra",
                           quantity=2, totalBrl=25.0, unitPrice=12.5)
                root=USER+"/"+collection+"/"
                data["api"][root+"a"]=row(**props)
                data["named"][root+"b"]=row(**dict(props,ticker="abc",totalBrl=25))
                proposal=plan(data,[UID])
                self.assertIn((root+"b","possible_duplicate"),proposal["blocked"])
                with self.assertRaises(Blocked):
                    execute(Memory(data),proposal)
                # Similar trades on the same day inside the same ledger are legitimate.
                data["api"][root+"b"]=data["named"].pop(root+"b")
                if collection=="transactions":
                    self.assertFalse(plan(data,[UID])["blocked"])

    def test_identity_lookup_uses_project_quota_only_in_production(self):
        from unittest.mock import patch
        from firestore_cutover import Firestore, PROJECT
        import json
        import io
        with patch.dict("os.environ", {"E05_MIGRATION_TOKEN":"test-only"}):
            db=Firestore(True)
            with patch.object(db.http,"open",return_value=io.BytesIO(json.dumps({"users":[]}).encode())) as opened:
                self.assertEqual([],db.verified(sample()))
                request=opened.call_args.args[0]
                self.assertEqual(PROJECT, request.get_header("X-goog-user-project"))
        self.assertEqual([],Firestore().verified(sample()))

    def test_resume_after_lost_reply_and_exact_rollback(self):
        original = sample()
        proposal = plan(original, [UID], batch=1)
        self.assertEqual([], proposal["blocked"])
        self.assertNotIn("theme", destination(proposal)["api"][USER])
        db = Memory(original)
        db.commit(proposal["ops"][0])
        execute(db, proposal)
        self.assertEqual(db.data, destination(proposal))
        self.assertEqual(original["named"][ITEM], db.data["api"][ITEM])
        self.assertEqual(F(1), db.data["api"][REV]["revision"])
        self.assertEqual(F(1), db.data["api"][REV]["transactions"])
        self.assertEqual(F(4), db.data["api"][USER]["targetRevision"])
        self.assertEqual(F("dark"), db.data["named"][USER]["theme"])
        self.assertNotIn("classTargets", db.data["named"][USER])
        self.assertIn(ALERT, db.data["named"])
        self.assertEqual(len(proposal["ops"]), db.calls)
        execute(db, proposal)
        self.assertEqual(len(proposal["ops"]), db.calls)
        execute(db, proposal, reverse=True)
        self.assertEqual(original, db.data)

    def test_conflicts_identity_orphans_and_sanitization_block_writes(self):
        for failure in ["identity", "orphan", "owner", "collision", "field", "empty", "type", "lock", "partial", "missingOwner"]:
            with self.subTest(failure):
                data = sample()
                if failure == "orphan": del data["named"][PRODUCT]
                if failure == "owner": data["named"][PRODUCT]["ownerId"] = F("other")
                if failure == "missingOwner": del data["named"][PRODUCT]["ownerId"]
                if failure == "collision":
                    for suffix in ["p 2","p_2"]:
                        data["named"][PRODUCT[:-2] + suffix] = data["named"][PRODUCT]
                if failure == "field": data["api"][USER] = row(classTargets={"fii": 42.0}, targetRevision=5)
                if failure == "type": data["api"][ITEM] = dict(data["named"][ITEM],quantity=F(1.0))
                if failure == "empty": data["named"][PRODUCT]["code"] = F("")
                if failure == "lock": data["api"][REV] = row(revision=1, transfer="locked")
                if failure == "partial": data["named"][USER].pop("classTargets")
                proposal = plan(data, [] if failure=="identity" else [UID])
                self.assertTrue(proposal["blocked"])
                with self.assertRaises(Blocked): execute(Memory(data), proposal)

    def test_change_after_confirmation_blocks_stale_rollback(self):
        data = sample()
        proposal = plan(data, [UID])
        db = Memory(data)
        execute(db, proposal)
        db.data["api"][ITEM]["quantity"] = F(2)
        with self.assertRaises(Blocked): execute(db, proposal, reverse=True)
        self.assertEqual(F(2), db.data["api"][ITEM]["quantity"])

    def test_equality_includes_firestore_type_and_nested_fields(self):
        data = sample()
        data["api"][PRODUCT] = copy.deepcopy(data["named"][PRODUCT])
        data["api"][USER] = row(classTargets={"fii":100.0},targetRevision=4)
        proposal = plan(data, [UID])
        self.assertEqual([], proposal["blocked"])
        self.assertTrue(any(e["kind"]=="identical" and e["path"]==PRODUCT for e in proposal["manifest"]))
        self.assertEqual(freeze(data), freeze(copy.deepcopy(data)))

    def test_missing_parents_and_nested_backup_parts_in_inventory(self):
        calls=[]
        def children(path):
            calls.append(path)
            return {USER:["portfolioBackups"],USER+"/portfolioBackups/b":["parts"]}.get(path,[])
        def listing(path):
            return {"users":[(USER,None)], USER+"/portfolioBackups":[(USER+"/portfolioBackups/b",row())],
                    USER+"/portfolioBackups/b/parts":[(USER+"/portfolioBackups/b/parts/1",row())]}[path]
        found = inspect_all(listing, children)
        self.assertNotIn(USER,found)
        self.assertIn(USER+"/portfolioBackups/b/parts/1",found)
        self.assertIn(USER,calls)

    def test_rollback_republishes_only_a_previously_current_projection_in_same_commit(self):
        data = sample()
        summary = USER+"/consolidated/summary"
        returns = USER+"/consolidated/returns"
        data["api"][REV]=row(revision=4,assets=0,transactions=0)
        data["api"][summary]=row(projectionRevision=4,separateReturns=True)
        data["api"][returns]=row(projectionRevision=4,returnsV1="sample")
        # Revision equality alone cannot attest to a synchronized projection.
        self.assertTrue(plan(data,[UID])["blocked"])
        proposed = plan(data,[UID],aligned=[USER])
        self.assertFalse(proposed["blocked"])
        db=Memory(data)
        history=[]
        commit=db.commit
        def record(op):
            history.append(op)
            commit(op)
        db.commit=record
        execute(db,proposed)
        self.assertEqual(F(5),db.data["api"][REV]["revision"])
        execute(db,proposed,reverse=True)
        last=next(op for op in reversed(history) if REV in op["after"])
        for path in [summary,returns]:
            self.assertEqual(data["api"][path],last["after"][path])
        self.assertEqual(data,db.data)

    def test_duplicate_changes_or_malformed_plan_never_commit(self):
        data = sample()
        proposal = plan(data, [UID])
        db=Memory(data)
        proposal["ops"][0]["after"]["users/other"] = row()
        with self.assertRaises(Blocked): execute(db, proposal)
        self.assertEqual(0,db.calls)
