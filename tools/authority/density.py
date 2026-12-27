"""E06. Read a verified E05 image from a private pipe. Emit aggregate counts only."""

import json
import sys
from collections import Counter, defaultdict
from datetime import date

from authority import Blocked, destination, field, validate
from firestore_cutover import ROOTS


def roots():
    return {k: f"projects/{project}/databases/{db}/documents" for k, (project, db) in ROOTS.items()}


def require(condition):
    if not condition:
        raise Blocked("Invalid measurement")


def text_bytes(value):
    return len(value.encode("utf-8")) + 1


def size(value):
    # Storage model, not billed bytes or gRPC wire size. Reject unknown types.
    require(len(value) == 1)
    kind, data = next(iter(value.items()))
    if kind in ("doubleValue", "integerValue", "timestampValue"):
        return 8
    if kind in ("booleanValue", "nullValue"):
        return 1
    if kind == "stringValue":
        return text_bytes(data)
    if kind == "mapValue":
        return 32 + fields_size(data.get("fields", {}))
    if kind == "arrayValue":
        return sum(map(size, data.get("values", [])))
    raise Blocked("Unsupported type")


def fields_size(row):
    return sum(text_bytes(key) + size(value) for key, value in row.items())


def document_size(path, row):
    return 16 + sum(map(text_bytes, path.split("/"))) + fields_size(row) + 32


def measure(record):
    require(record["roots"] == roots())
    proposal = record["plan"]
    require(proposal["version"] == 2 and proposal["policy"] == "archive-legacy")
    require(len(proposal["verified"]) == 1)
    validate(proposal)
    uid = proposal["verified"][0]
    user = "users/" + uid
    require(proposal["aligned"] == [user])
    require(len(proposal["ops"]) == 1)
    op = proposal["ops"][0]
    require(op["side"] == "named" and op["mask"] == ["classTargets"] and list(op["after"]) == [user])
    api = proposal["source"]["api"]
    require(destination(proposal)["api"] == api)
    state = api[user + "/consolidated/revision"]
    summary = api[user + "/consolidated/summary"]
    require(state["revision"] == summary["projectionRevision"] and "transfer" not in state)
    prefix = user + "/transactions/"
    days = defaultdict(list)
    sizes = []
    for path, row in api.items():
        if not path.startswith(prefix):
            continue
        key = path[len(prefix):]
        require(key and "/" not in key and row["ownerId"] == field(uid))
        day = row["date"]["stringValue"]
        try:
            require(date.fromisoformat(day).isoformat() == day)
        except ValueError:
            raise Blocked("Invalid date") from None
        days[day].append((key, row))
        sizes.append(document_size(path, row))
    require(sizes and state["transactions"] == field(len(sizes)))
    blocks = []
    for day, entries in days.items():
        entries.sort()
        for start in range(0, len(entries), 16):
            group = entries[start:start + 16]
            members = {k: {"mapValue": {"fields": row}} for k, row in group}
            header = {"ownerId": field(uid), "date": field(day), "rows": {"mapValue": {"fields": members}}}
            blocks.append(document_size(prefix + group[-1][0], header))
    return {"rows": len(sizes), "days": len(days), "blocks": len(blocks),
            "daysByCount": dict(sorted(Counter(map(len, days.values())).items())),
            "rowBytes": sum(sizes), "maxRowBytes": max(sizes),
            "blockBytes": sum(blocks), "maxBlockBytes": max(blocks)}


if __name__ == "__main__":
    try:
        image = json.load(sys.stdin.buffer)
        require(len(image["plan"]["source"]["api"]) == 1142 and len(image["plan"]["source"]["named"]) == 25)
        print(json.dumps(measure(image), separators=(",", ":")))
    except Exception:
        sys.exit("E06: imagem, cobertura ou formato incompatível. Nenhum resultado publicado.")
