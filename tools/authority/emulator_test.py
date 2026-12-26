"""Exercise both data stores using the isolated emulator. No production flag."""
import unittest
import uuid

from authority import Blocked, destination, execute, field, freeze, plan
from firestore_cutover import Firestore
from test_authority import sample


class CutoverTests(unittest.TestCase):
    def test_both_stores_and_optimistic_recovery(self):
        db = Firestore()
        self.assertEqual({}, db.snapshot()["named"])
        user = "demo-"+uuid.uuid4().hex[:12]
        data = sample()
        for side,rows in data.items():
            entries = {}
            for path,row in rows.items():
                row["ownerId"]=field(user)
                row["updatedAt"]={"timestampValue":"2026-01-01T00:00:00Z"}
                entries[path.replace("users/owner/","users/"+user+"/").replace("users/owner","users/"+user)]=row
            db.commit({"side":side,"after":entries})
        before = db.snapshot()
        self.assertNotIn("users/"+user,before["api"])
        self.assertEqual(1,len(before["api"]))
        self.assertEqual(3,len(before["named"]))
        verified=db.verified(before)
        self.assertEqual([user],verified)
        proposal=plan(before,verified,batch=1)
        self.assertFalse(proposal["blocked"])
        # Lost reply at the first batch. Start a fresh process with no local progress token.
        db.commit(proposal["ops"][0])
        restarted=Firestore()
        self.assertEqual(1,execute(restarted,proposal))
        self.assertEqual(freeze(destination(proposal)),freeze(restarted.snapshot()))
        self.assertEqual(len(proposal["ops"]),execute(restarted,proposal))
        try:
            execute(restarted,proposal,reverse=True)
        except Blocked:
            self.maxDiff=None
            self.assertEqual(before,restarted.snapshot())
            raise
        self.assertEqual(freeze(before),freeze(restarted.snapshot()))
        # A subsequent edit must not be overwritten by an old manifest.
        fresh=Firestore()
        fresh.snapshot()
        key="users/"+user
        fresh.commit({"side":"named","after":{key:dict(before["named"][key],theme=field("light"))}})
        with self.assertRaises(Blocked):
            execute(restarted,proposal)


if __name__=="__main__":
    unittest.main()
