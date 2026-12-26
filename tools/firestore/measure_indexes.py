"""Replay synthetic SDK queries only against a dedicated E06 Firestore database."""
import argparse
import json
import os
import pathlib
import re
import time
from collections import defaultdict
from http.client import HTTPSConnection

PROJECT = "comprei-no-topo-api"
CASES = ["frozen", "distribution"]
VERSIONS = ["reference", "commands", "optimized"]


def require(test):
    if not test:
        raise ValueError("Unexpected environment, sample or billing result")


def target(name):
    require(re.fullmatch("cnt-e06-[0-9a-f]{12}", name))
    return f"projects/{PROJECT}/databases/{name}"


def check_write(root, write):
    name = write.get("delete") or write["update"]["name"]
    require(name.startswith(root + "/users/synthetic/"))
    suffix = name[len(root + "/users/synthetic/"):]
    require(re.fullmatch(r"transactions/t[0-9]{6}|assets/TEST3|consolidated/(revision|returns|summary)", suffix))
    if "delete" in write:
        require(suffix.startswith("transactions/"))
    else:
        require("update" in write and "transform" not in write)
    require(not set(write).difference({"update", "delete", "updateMask", "currentDocument", "updateTransforms"}))


def summarise(probes, hits, misses):
    sums = {key: sum(row[key] * row["calls"] for row in probes)
            for key in ("returned", "scanned", "indexBillable", "minimum", "reads")}
    return {**sums, "pointHits": hits, "pointMisses": misses,
            "readOps": sums["reads"] + hits + misses}


def plan(folder, case, version):
    trace = json.loads((folder / f"{case}-{version}.json").read_text(encoding="utf-8"))
    root = trace["Root"]
    require(re.fullmatch(r"projects/demo-e01-[a-f0-9]{10}/databases/\(default\)/documents", root))
    actions = trace["Actions"]
    require(len(actions) == 86 and sum(r["Writes"] for r in actions) == 36)
    require(sum(r["Pages"] for r in actions) == len(trace["Queries"]))
    commits = defaultdict(list)
    deletes = 0
    for c in trace["Commits"]:
        action = c["Action"]
        require(action == -1 or 0 <= action < 86 and actions[action]["Action"] in ("reconcile", "delete"))
        require(0 < len(c["Writes"]) <= 400)
        for w in c["Writes"]:
            check_write(root, w)
            deletes += int(action >= 0 and "delete" in w)
        commits[action].append(c["Writes"])
    require(sum(len(v) for k, v in commits.items() if k >= 0) == 8)
    changes = [i for i, row in enumerate(actions) if row["Action"] == "delete"]
    probes = {}
    for q in trace["Queries"]:
        spec, parent, n = q["Query"], q["Parent"], q["Action"]
        require(0 <= n < 86 and parent in (root, root + "/users/synthetic"))
        require(len(spec["from"]) == 1)
        collection = spec["from"][0]["collectionId"]
        require(collection in ("transactions", "assets", "customProducts", "priceAlerts",
                                "corporateEventOverrides", "portfolioBackups", "parts"))
        require((collection in ("parts", "portfolioBackups")) == (parent == root))
        # The single projected asset is known from the synthetic publication.
        if "limit" not in spec:
            require(n == 85 and collection == "assets" and q["Returned"] == 1)
        require(0 <= q["Returned"] <= spec.get("limit", 1) <= 250 and "offset" not in spec)
        # Only the transaction set changes cardinality and cursors after deletes.
        stage = sum(i < n for i in changes) if collection == "transactions" else 0
        key = (stage, parent, json.dumps(spec, sort_keys=True))
        if key not in probes:
            probes[key] = {**q, "collection": collection, "calls": 0}
        require(probes[key]["Returned"] == q["Returned"])
        probes[key]["calls"] += 1
    return dict(root=root, actions=actions, commits=commits, deletes=deletes, probes=list(probes.values()),
                hits=trace["PointHits"], misses=trace["PointMisses"])


def estimate(plans):
    queries = [q for p in plans.values() for q in p["probes"]]
    writes = sum(len(batch) for p in plans.values() for sets in p["commits"].values() for batch in sets)
    reads = sum(max(q["Returned"], 1) for q in queries)
    # Hard operation/size bounds; refuse any expansion of the authorised test.
    require(writes <= 8000 and reads <= 40000 and len(queries) <= 300)
    return {"probes": len(queries), "expectedDocsOrMinimum": reads, "writesIncludingSetupAndDeletes": writes}


class Remote:
    def __init__(self, name, uid):
        self.db = target(name)
        self.uid = uid
        self.http = HTTPSConnection("firestore.googleapis.com", timeout=55)
        self.headers = {"Authorization": "Bearer " + os.environ.pop("E06_ACCESS_TOKEN"),
                        "Content-Type": "application/json"}
        self.size = self.ops = 0
        self.check()

    def send(self, path, payload=None):
        require(path.startswith(self.db + "/documents") or path == self.db)
        body = None if payload is None else json.dumps(payload, separators=(",", ":")).encode()
        require(body is None or len(body) < 5_000_000)
        self.http.request("GET" if body is None else "POST", "/v1/" + path, body, self.headers)
        response = self.http.getresponse()
        data = response.read(6_000_000)
        self.size += len(data)
        require(self.size < 100_000_000 and len(data) < 6_000_000)
        if response.status != 200:
            raise RuntimeError(f"HTTP {response.status} at {path.rsplit(':', 1)[-1][:25]}")
        return json.loads(data)

    def check(self):
        meta = self.send(self.db)
        require(meta["name"] == self.db and meta["uid"] == self.uid and
                meta["locationId"] == "us-west2" and meta["type"] == "FIRESTORE_NATIVE" and
                meta.get("databaseEdition", "STANDARD") == "STANDARD" and not meta.get("freeTier", False))

    def explain(self, parent, spec, expected):
        start = time.monotonic()
        data = self.send(parent + ":runQuery", {"structuredQuery": spec, "explainOptions": {"analyze": True}})
        ms = round(1000 * (time.monotonic() - start), 2)
        metrics = next(row["explainMetrics"] for row in data if "explainMetrics" in row)
        stats = metrics["executionStats"]
        debug = stats["debugStats"]
        bill = debug["billing_details"]
        require(int(stats.get("resultsReturned", 0)) == expected == sum("document" in r for r in data))
        ops = int(stats["readOperations"])
        self.ops += ops
        require(self.ops < 60000)
        return dict(returned=expected, reads=ops, scanned=int(debug["index_entries_scanned"]),
                    documentsScanned=int(debug["documents_scanned"]), minimum=int(bill["min_query_cost"]),
                    docsBillable=int(bill["documents_billable"]), indexBillable=int(bill["index_entries_billable"]),
                    indexes=metrics["planSummary"]["indexesUsed"], duration=stats["executionDuration"], wallMs=ms)

    def execute(self, name, run):
        root = self.db + "/documents"
        original = run["root"]
        def rebase(value):
            raw = json.dumps(value).replace(original + "/users/synthetic", root + "/users/" + name)
            return json.loads(raw.replace('"stringValue": "synthetic"', '"stringValue": "' + name + '"'))
        results = []
        for n in range(-1, 86):
            for q in run["probes"]:
                if q["Action"] != n:
                    continue
                spec = rebase(q["Query"])
                parent = root if q["Parent"] == original else root + "/users/" + name
                result = self.explain(parent, spec, q["Returned"])
                results.append(dict(firstAction=n, calls=q["calls"], collection=q["collection"],
                                    limit=spec.get("limit"), resumed="startAt" in spec,
                                    fields=[o["field"]["fieldPath"] for o in spec.get("orderBy", [])], **result))
            for batch in run["commits"].get(n, []):
                self.check()
                writes = rebase(batch)
                for w in writes:
                    path = w.get("delete") or w["update"]["name"]
                    require(path.startswith(root + "/users/" + name + "/"))
                result = self.send(root + ":commit", {"writes": writes})
                require(len(result["writeResults"]) == len(writes))
        counts = summarise(results, run["hits"], run["misses"])
        require(counts["returned"] + run["hits"] == sum(s["Reads"] for s in run["actions"]))
        require(run["misses"] == sum(s["Misses"] for s in run["actions"]))
        require(sum(r["calls"] for r in results) == sum(s["Pages"] for s in run["actions"]))
        return {**counts, "writes": 36 - run["deletes"], "deletes": run["deletes"],
                "queries": sum(r["calls"] for r in results), "probes": results}


def verify(reports, plans, bounds):
    """Reconcile a saved Explain report against the local traces, without credentials."""
    require(reports["region"] == "us-west2" and reports["bounds"] == bounds)
    require(set(reports["reports"]) == set(plans))
    measured = 0
    for name, scenario in plans.items():
        result = reports["reports"][name]
        probes = result["probes"]
        require(len(probes) == len(scenario["probes"]))
        for probe, query in zip(probes, scenario["probes"], strict=True):
            spec = query["Query"]
            require(probe["firstAction"] == query["Action"] and probe["collection"] == query["collection"])
            require(probe["calls"] == query["calls"] and probe["limit"] == spec.get("limit"))
            require(probe["fields"] == [o["field"]["fieldPath"] for o in spec.get("orderBy", [])])
            require(probe["resumed"] == ("startAt" in spec) and probe["returned"] == query["Returned"])
            check_billing(probe)
            measured += probe["reads"]
        counts = summarise(probes, scenario["hits"], scenario["misses"])
        require(all(result[k] == v for k, v in counts.items()))
        require(result["queries"] == sum(r["Pages"] for r in scenario["actions"]))
        require(result["writes"] == 36 - scenario["deletes"] and result["deletes"] == scenario["deletes"])
        require(counts["returned"] + scenario["hits"] == sum(r["Reads"] for r in scenario["actions"]))
        require(counts["pointMisses"] == sum(r["Misses"] for r in scenario["actions"]))
    require(measured == reports["actualExplainReads"] and 0 < reports["responseBytes"] < 100_000_000)


def check_billing(probe):
    # This acceptance concerns Standard edition, with no vector searches.
    require(probe["calls"] > 0 and probe["scanned"] >= probe["indexBillable"] >= 0)
    require(probe["documentsScanned"] >= probe["returned"] >= 0)
    require(probe["docsBillable"] == probe["returned"])
    batches = (probe["indexBillable"] + 999) // 1000
    require(probe["minimum"] == int(not (probe["docsBillable"] or batches)))
    require(probe["reads"] == probe["docsBillable"] + batches + probe["minimum"])
    require(probe["indexes"] and all(index["properties"] for index in probe["indexes"]))


def main():
    cli = argparse.ArgumentParser()
    cli.add_argument("folder", type=pathlib.Path)
    mode = cli.add_mutually_exclusive_group()
    mode.add_argument("--database")
    mode.add_argument("--verify", type=pathlib.Path)
    cli.add_argument("--uid")
    cli.add_argument("--attempt", choices=["r1", "r2", "r3", "r4"], default="r1")
    cli.add_argument("--output", type=pathlib.Path)
    args = cli.parse_args()
    plans = {f"{case}-{version}": plan(args.folder, case, version) for case in CASES for version in VERSIONS}
    bounds = estimate(plans)
    print(bounds, flush=True)
    if args.verify:
        verify(json.loads(args.verify.read_text(encoding="utf-8")), plans, bounds)
        print("Verified six scenarios")
        return
    if not args.database:
        return
    require(args.uid and args.output and not args.output.exists())
    remote = Remote(args.database, args.uid)
    reports = {}
    for key, scenario in plans.items():
        result = remote.execute(args.attempt + "-" + key, scenario)
        reports[key] = result
        print(key, {k: v for k, v in result.items() if k != "probes"}, flush=True)
        args.output.write_text(json.dumps({"region": "us-west2", "bounds": bounds, "actualExplainReads": remote.ops,
                                          "responseBytes": remote.size, "reports": reports}, indent=2), encoding="utf-8")
    verify(json.loads(args.output.read_text(encoding="utf-8")), plans, bounds)


if __name__ == "__main__":
    main()
