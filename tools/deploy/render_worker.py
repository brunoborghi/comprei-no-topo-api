"""Render a Cloud Run service from a reviewed, digest-pinned API revision. No network or deployment."""
import argparse
import json
import re
from pathlib import Path

from cloud_run import check_adapters, trusted_peers


PUBLIC_SETTINGS = {
    "FIRESTORE_PROJECT_ID", "FIRESTORE_DATABASE_ID", "FIREBASE_PROJECT_ID", "Market__BdiEnabled", "Market__PauseOfficialPublication",
    "Portfolio__Maintenance", "Portfolio__ResetEnabled", "Portfolio__ApprovedRetentionDays",
    "Fundamentals__Enabled", "DISABLED_FUNDAMENTALS",
    "DIVIDEND_ARCHIVE_SHA256", "DIVIDEND_ARCHIVE_DIR", "INSTRUMENT_ARCHIVE_SHA256", "TWR_PRIVATE_SHA256",
    "TWR_PRIVATE_DIR", "RETURN_EQUITY_SHA256", "RETURN_PRICE_SHA256", "RETURN_MONTH_SHA256", "DAILY_BRL_SHA256",
    "BRAPI_DAILY_BUDGET", "BRAPI_QUOTE_DAILY_BUDGET", "BRAPI_RECONCILE_BUDGET", "BRAPI_BATCH_SIZE",
    "BRAPI_MAX_CONCURRENCY", "BRAPI_MONTHLY_QUOTA", "MARKET_B3_PRIMARY",
    "CONFIG_SOURCE", "DISABLED_MARKET_ADAPTERS", "GA_MEASUREMENT_ID",
}
# Keys the worker reads by reference, when the API has them.
SECRETS = {"BRAPI_TOKEN", "GA_API_SECRET"}


def manifest(spec, runtime, role="rehearsal", *, known_proxies=""):
    if not runtime or runtime == spec["serviceAccountName"] or role not in ("rehearsal", "worker"):
        raise ValueError("A dedicated worker identity and a valid role are required")
    source, = spec["containers"]
    if not re.fullmatch(r"[^@]+@sha256:[0-9a-f]{64}", source["image"]):
        raise ValueError("Pin the reviewed image by digest")
    config = [v for v in source["env"] if v["name"] in PUBLIC_SETTINGS or
              v["name"].startswith(("Fundamentals__ManagerReports__", "Fundamentals__Cnpj__")) or
              (v["name"] in SECRETS and "valueFrom" in v)]
    if any(not any(v["name"] == key and v.get("value") for v in config)
           for key in ("FIRESTORE_PROJECT_ID", "FIRESTORE_DATABASE_ID")):
        raise ValueError("The API database must be explicit")
    for item in config:
        if item["name"] == "DISABLED_MARKET_ADAPTERS":
            check_adapters(item.get("value", ""))
    peers = trusted_peers(known_proxies)
    if peers:
        config.append({"name": "Proxy__KnownProxies", "value": peers})
    config.extend([
        {"name": "Jobs__Role", "value": role},
        {"name": "Market__OfficialOwners",
         "valueFrom": {"secretKeyRef": {"name": "MARKET_OFFICIAL_OWNERS", "key": "latest"}}},
    ])
    volumes = spec.get("volumes", [])
    if any(volume.get("csi", {}).get("driver") != "gcsfuse.run.googleapis.com" or
           volume["csi"].get("readOnly") is not True for volume in volumes):
        raise ValueError("Review all mounts. Only read-only release buckets are supported")
    container = {"image": source["image"], "env": config, "volumeMounts": source.get("volumeMounts", []),
                 "resources": {"limits": {"cpu": "1", "memory": "2Gi"}}}
    return {
        "apiVersion": "serving.knative.dev/v1", "kind": "Service",
        "metadata": {"name": "comprei-no-topo-market-worker"},
        "spec": {"template": {
            "metadata": {"annotations": {"autoscaling.knative.dev/maxScale": "1",
                                         "run.googleapis.com/execution-environment": "gen2"}},
            "spec": {"serviceAccountName": runtime, "timeoutSeconds": 480, "containerConcurrency": 1,
                     "containers": [container], "volumes": volumes},
        }},
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("revision", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--runtime", required=True)
    parser.add_argument("--role", choices=("worker", "rehearsal"), default="rehearsal")
    parser.add_argument("--known-proxies", default="", help="Exact verified worker proxy addresses, comma-separated")
    args = parser.parse_args()
    revision = json.loads(args.revision.read_text(encoding="utf-8-sig"))
    data = manifest(revision["spec"], args.runtime, args.role, known_proxies=args.known_proxies)
    with args.output.open("x", encoding="utf-8") as stream:
        json.dump(data, stream, indent=2)
