"""Reconcile frozen Firestore exports. Documents always use the Firestore REST value types."""

import copy
import hashlib
import json
import math
import re
from collections import Counter, defaultdict
from itertools import islice
from decimal import Decimal


class Blocked(Exception):
    pass


def field(value):
    if isinstance(value, bool):
        return {"booleanValue": value}
    if isinstance(value, int):
        return {"integerValue": str(value)}
    if isinstance(value, float):
        return {"doubleValue": value}
    if isinstance(value, str):
        return {"stringValue": value}
    if isinstance(value, dict):
        return {"mapValue": {"fields": {k: field(v) for k, v in value.items()}}}
    raise Blocked("Tipo inválido")


def canonical(obj):
    return json.dumps(obj, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()


def freeze(obj):
    return hashlib.sha256(canonical(obj)).hexdigest()


def inspect_all(listing, children, map_children=map):
    """A missing parent is a traversal node, never an empty financial document."""
    entries = {}
    pending = ["users"]
    while pending:
        collection = pending.pop()
        rows = iter(listing(collection))
        while page := list(islice(rows, 200)):
            paths = []
            for path, fields in page:
                if path.rpartition("/")[0] != collection or path in entries or path in paths:
                    raise Blocked("Listagem inconsistente")
                paths.append(path)
                if fields is not None:
                    entries[path] = fields
            for path, names in zip(paths, map_children(lambda p: list(children(p)), paths), strict=True):
                for child in names:
                    if "/" in child or child in ("", ".", ".."):
                        raise Blocked("Nome inválido")
                    pending.append(path + "/" + child)
    return entries


CORE = {"assets", "transactions", "customProducts", "corporateEventOverrides"}
PRIVATE = {"consolidated", "portfolioBackups", "imports", "operations", "taxInputs", "wealthHistory"}
TARGETS = {"classTargets", "targetRevision", "fireTarget"}
POLICIES = ("archive-legacy", "merge")
MAX_BYTES = 7_500_000


def string(row, key):
    return row.get(key, {}).get("stringValue", "")


def number(v):
    try:
        n = float(v.get("doubleValue", v.get("integerValue", "nan")))
        return n if math.isfinite(n) else float("nan")
    except (AttributeError, TypeError, ValueError):
        return float("nan")


def movement_keys(collection, item):
    # A possible match requires a decision. Never merge merely because the economics coincide.
    ticker = string(item,"ticker").strip().upper()
    if collection == "assets" and ticker:
        yield ("position",ticker)
    if collection == "transactions":
        external = string(item,"externalId").strip()
        if external:
            yield ("external",external)
        if ticker and string(item,"date") and string(item,"type"):
            numeric = []
            for field_name in ("totalBrl","quantity","unitPrice"):
                amount = item.get(field_name,{})
                value = amount.get("integerValue",amount.get("doubleValue"))
                numeric.append(None if value is None else Decimal(str(value)))
            yield ("trade",ticker,string(item,"date"),string(item,"type").strip().upper(),*numeric)


def valid_copy(collection, data):
    if collection == "customProducts":
        limits = {"code": (2,24), "category": (2,48), "name": (2,120), "institution": (1,80)}
        return (all(low <= len(string(data,k).strip()) <= high for k,(low,high) in limits.items())
                and string(data,"curveType") in ("pct_cdi","ipca_plus","prefixado","cdi_plus")
                and 0 <= number(data.get("rateValue")) <= 500
                and len(string(data,"notes")) <= 280 and len(string(data,"taxRegime")) <= 32)
    if collection == "transactions":
        return bool(string(data,"type") and string(data,"assetClass")
                    and re.fullmatch(r"\d{4}-\d{2}-\d{2}",string(data,"date"))
                    and math.isfinite(number(data.get("totalBrl"))))
    if collection == "assets":
        return bool(string(data,"ticker") and string(data,"assetClass"))
    if collection == "corporateEventOverrides":
        return bool(string(data,"ticker") and string(data,"eventKey")
                    and string(data,"action") in ("override", "ignore", "manual"))
    if collection == "priceAlerts":
        return bool(string(data,"ticker") and string(data,"ruleType") in
                    ("below_price","above_price","below_bazin","below_graham","pvp_below")
                    and number(data.get("targetValue")) >= 0 and "booleanValue" in data.get("active",{}))
    return False


def _archive(data, people, trusted):
    """Keep both trees intact except for explicitly owned, legacy profile targets."""
    manifest, issues, ops = [], [], []
    for uid, paths in people.items():
        user = "users/" + uid
        if uid not in trusted or not re.fullmatch(r"[a-zA-Z0-9_-]{1,128}", uid):
            issues.append((user, "unverified"))
        for path in paths:
            keys = path.split("/")
            for side in ("api", "named"):
                if path not in data[side]:
                    continue
                row = data[side][path]
                owner = row.get("ownerId")
                if (side == "named" or "ownerId" in row or
                        len(keys) > 2 and keys[2] in CORE | {"priceAlerts"}) and owner != field(uid):
                    issues.append((path, "owner"))
                if path == user + "/consolidated/revision" and "transfer" in row:
                    issues.append((path, "transfer"))
                remove = sorted(TARGETS.intersection(row)) if side == "named" and path == user else []
                manifest.append(dict(side=side, path=path, kind="remove_targets" if remove else "keep",
                                     before=freeze(row), fields=remove))
                if remove:
                    after = {key: value for key, value in row.items() if key not in TARGETS}
                    ops.append(dict(side="named", after={path: after}, mask=remove))
    return manifest, issues, [] if issues else ops


def plan(data, verified_ids, batch=100, aligned=(), *, policy=None):
    if set(data) != {"api","named"} or not 1 <= batch <= 400:
        raise Blocked("Escopo de migração inválido")
    if policy is not None and policy not in POLICIES:
        raise Blocked("Política de migração inválida")
    people = defaultdict(list)
    for path in sorted(set(data["api"]) | set(data["named"])):
        keys = path.split("/")
        if keys[0] != "users" or len(keys)%2 or any(k in ("",".","..") for k in keys):
            raise Blocked("Documento fora do inventário")
        people[keys[1]].append(path)

    manifest, issues, ops = [], [], []
    trusted = sorted(set(verified_ids))
    if policy == "archive-legacy":
        manifest, issues, ops = _archive(data, people, trusted)
        return dict(version=2, policy=policy, source=copy.deepcopy(data), verified=trusted, batch=batch,
                    aligned=sorted(set(aligned)), manifest=manifest, blocked=issues, ops=ops)
    for uid, paths in people.items():
        user = "users/" + uid
        changes = {"api": {}, "named": {}}
        errors = []
        ids, products = {}, {}
        recorded = {key for path in paths if path in data["api"] and len(path.split("/"))==4
                    for key in movement_keys(path.split("/")[2],data["api"][path])}
        position_codes = set()
        references = set()
        counts = Counter()
        changed = False
        if uid not in trusted:
            errors.append((user,"unverified"))
        revision = user + "/consolidated/revision"
        state = data["api"].get(revision,{})
        if "transfer" in state:
            errors.append((revision,"transfer"))
        for path in paths:
            keys = path.split("/")
            name = keys[2] if len(keys)>2 else ""
            doc_id = keys[-1]
            a, b = (data[side].get(path) for side in ("api","named"))
            for item in (a,b):
                if item is not None and ((name in CORE | {"priceAlerts"} or "ownerId" in item)
                                         and string(item,"ownerId") != uid):
                    errors.append((path,"owner"))
            left, right = a, b
            if not name:
                left, right = ({k:v for k,v in (row or {}).items() if k in TARGETS} for row in (a,b))
                left, right = left or None, right or None
            if left is not None and right is not None:
                kind = "identical" if freeze(left)==freeze(right) else "conflict"
            else:
                kind = "api" if left is not None else ("named" if right is not None else "profile")
            fields = sorted(set(left or {}) | set(right or {}))
            delta = [k for k in fields if (left or {}).get(k)!=(right or {}).get(k)]
            manifest.append(dict(path=path,kind=kind,fields=fields,delta=delta,
                                 revision=(left or right or {}).get("revision"),
                                 types={k:sorted({t for doc in (left,right) for t in (doc or {}).get(k,{})}) for k in fields}))
            if not name:
                for obj in (left,right):
                    if not obj: continue
                    if "targetRevision" in obj and ("classTargets" not in obj or
                       not re.fullmatch("[0-9]+",obj["targetRevision"].get("integerValue",""))):
                        errors.append((path,"targetRevision"))
                    if "classTargets" in obj:
                        targets=obj["classTargets"].get("mapValue",{}).get("fields")
                        if targets is None or not all(0<=number(v)<=100 for v in targets.values()):
                            errors.append((path,"classTargets"))
                    if "fireTarget" in obj and "mapValue" not in obj["fireTarget"]:
                        errors.append((path,"fireTarget"))
                if right:
                    # Class targets and their revision are a single aggregate.
                    for group in ({"targetRevision","classTargets"},{"fireTarget"}):
                        old={k:v for k,v in (left or {}).items() if k in group}
                        new={k:v for k,v in right.items() if k in group}
                        if old and new and freeze(old)!=freeze(new):
                            errors.append((path,"target_conflict"))
                    if a is None or not all(k in a for k in right):
                        changes["api"][path]={**(a or {}),**right,"ownerId":field(uid)}
                    changes["named"][path]={k:v for k,v in b.items() if k not in TARGETS}
                continue
            if name=="marketSnapshots":
                continue
            if name in PRIVATE:
                # Receipts, transfers and projections cannot be reconstructed by timestamp.
                if b is not None and kind!="identical":
                    errors.append((path,"review_operational_state"))
                if len(keys)>4 and path.rsplit("/",2)[0] not in paths:
                    errors.append((path,"missing_parent"))
                continue
            if name not in CORE | {"priceAlerts"} or len(keys)!=4:
                errors.append((path,"unclassified"))
                continue
            safe = re.sub("[^a-zA-Z0-9_-]","_",doc_id.strip())[:64]
            normalized = (name,safe)
            if normalized in ids or not safe:
                errors.append((path,"id_collision"))
            ids[normalized]=path
            counts[name]+=1
            if kind=="conflict":
                errors.append((path,"conflict"))
                continue
            entry = a if a is not None else b
            if a is None and any(k in recorded for k in movement_keys(name,entry)):
                errors.append((path,"possible_duplicate"))
            if name=="assets":
                code = string(entry,"ticker").strip().upper()
                if not code or code in position_codes:
                    errors.append((path,"duplicate_position"))
                position_codes.add(code)
            if name=="customProducts":
                code=string(entry,"code").strip().upper()
                if not code or code in products:
                    errors.append((path,"product_code"))
                products[code]=doc_id
            if name in ("transactions","assets") and string(entry,"customProductId"):
                references.add(string(entry,"customProductId"))
            target = "named" if name=="priceAlerts" else "api"
            if path not in data[target]:
                if not valid_copy(name,entry) or doc_id != safe:
                    errors.append((path,"invalid_copy"))
                changes[target][path]=entry
                changed |= target=="api"
        if counts["priceAlerts"]>100:
            errors.append((user,"alerts_overflow"))
        for missing in sorted(references-set(products.values())):
            errors.append((user+"/customProducts/"+missing,"orphan"))
        if changed:
            summary = user+"/consolidated/summary"
            if summary in data["api"] and user not in aligned:
                errors.append((revision,"projection_out_of_sync"))
            if user not in data["api"] and user not in changes["api"]:
                changes["api"][user]={"ownerId":field(uid)}
            previous = state.get("revision",field(0)).get("integerValue","")
            if not re.fullmatch("[0-9]+",previous) or int(previous)>=2**63-1:
                errors.append((revision,"invalid_revision"))
            else:
                # Do not bless a projection that predates the copied financial data.
                changes["api"][revision]={**state,"ownerId":field(uid),"revision":field(int(previous)+1),
                    "assets":field(counts["assets"]),"transactions":field(counts["transactions"]),
                    "reset":field(False),"migrationPending":field(True)}
        if errors:
            issues.extend(errors)
            continue
        for side in ("api","named"):
            modified = changes[side]
            # Financial revision and removal of profile fields are the last writes on their side.
            ordered = sorted(modified,key=lambda p:(p in (revision,user),p))
            pending = {}
            for path in ordered:
                if len(pending)>=min(batch,398) or len(canonical({**pending,path:modified[path]}))>MAX_BYTES:
                    if not pending: raise Blocked("Documento excede o limite")
                    ops.append(dict(side=side,after=pending))
                    pending={}
                pending[path]=modified[path]
            if pending: ops.append(dict(side=side,after=pending))
    proposal = dict(version=1,source=data,verified=trusted,batch=batch,aligned=sorted(set(aligned)),manifest=manifest,blocked=issues,ops=ops)
    if policy is not None:
        proposal.update(version=2, policy=policy)
    return proposal


def destination(proposal):
    result=copy.deepcopy(proposal["source"])
    for op in proposal["ops"]:
        result[op["side"]].update(op["after"])
    return result


def validate(proposal):
    if proposal["blocked"] or freeze(plan(proposal["source"], proposal["verified"], proposal["batch"],
                                          proposal["aligned"], policy=proposal.get("policy"))) != freeze(proposal):
        raise Blocked("Conflito ou manifesto alterado")


def execute(db, proposal, reverse=False):
    validate(proposal)
    if proposal.get("policy") == "archive-legacy" and db.verified(proposal["source"]) != proposal["verified"]:
        raise Blocked("Identidade alterada")
    current, ops = copy.deepcopy(proposal["source"]),proposal["ops"]
    live = freeze(db.snapshot())
    completed = None
    for i in range(len(ops)+1):
        if freeze(current)==live:
            completed=i
            break
        if i<len(ops): current[ops[i]["side"]].update(ops[i]["after"])
    if completed is None:
        raise Blocked("Mudança concorrente ou estado fora do plano. Preservar as duas origens.")
    order=range(completed-1,-1,-1) if reverse else range(completed,len(ops))
    for i in order:
        op=ops[i]
        side=op["side"]
        changes=op["after"] if not reverse else {k:proposal["source"][side].get(k) for k in op["after"]}
        if side=="api" and reverse:
            # The Firestore reader also compares update times. Restore an aligned group
            # in a single commit so the old projection is neither lost nor forged.
            for path in list(changes):
                if not path.endswith("/consolidated/revision"): continue
                user=path.removesuffix("/consolidated/revision")
                if user not in proposal["aligned"]: continue
                for part in ["summary","returns"]:
                    original=user+"/consolidated/"+part
                    if original in proposal["source"][side]:
                        changes[original]=proposal["source"][side][original]
        db.commit({**op, "after": changes})
        for k,v in changes.items():
            if v is None: del current[side][k]
            else: current[side][k]=v
    if freeze(db.snapshot())!=freeze(current):
        raise Blocked("Verificação final divergente. Manter o bloqueio.")
    return completed
