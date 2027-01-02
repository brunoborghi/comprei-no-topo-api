"""Deploy this existing service without changing traffic before validation."""
import ipaddress
import json
import os
import re
import subprocess
import sys
import tempfile
from urllib.error import HTTPError
from urllib.request import Request, urlopen

WEB = "https://comprei-no-topo-web.onrender.com"
KEYS = (
    "Market__BdiEnabled", "PUBLIC_API_ORIGIN", "OAUTH_REDIRECT_URIS",
    "FIREBASE_PROJECT_ID", "FIRESTORE_PROJECT_ID", "FIRESTORE_DATABASE_ID",
    "ALLOWED_EMAILS", "ADMIN_EMAILS", "Market__OfficialOwners",
    "FIREBASE_WEB_API_KEY", "FIREBASE_APP_ID", "CORS_ALLOWED_ORIGINS",
    # Empty means the domain in the code.
    "FIREBASE_AUTH_DOMAIN",
    # Empty means the default in the code. The worker takes them from the serving revision.
    "BRAPI_DAILY_BUDGET", "BRAPI_QUOTE_DAILY_BUDGET", "BRAPI_RECONCILE_BUDGET", "BRAPI_BATCH_SIZE",
    "BRAPI_MAX_CONCURRENCY", "BRAPI_MONTHLY_QUOTA", "MARKET_B3_PRIMARY",
    # "env" ignores what the administrator saved in the platform.
    "CONFIG_SOURCE",
    # Empty turns no source off.
    "DISABLED_MARKET_ADAPTERS",
    # The stream of product events. Empty sends nothing, and the key is not referenced.
    "GA_MEASUREMENT_ID",
)
# The choices of market.disabledAdapters in SettingsCatalog.cs. The service ignores any other name, with a warning.
ADAPTERS = ("rates", "focus", "curve", "treasury", "flow", "fundamentus", "investidor10")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def gcloud(*args):
    # Never include configuration or credentials in the workflow log.
    result = subprocess.run([
        "gcloud", "run", *args, "--project", os.environ["GCP_PROJECT_ID"],
        "--region", os.environ["GCP_REGION"], "--format=json", "--quiet",
    ], capture_output=True, text=True)
    require(result.returncode == 0, f"gcloud run {args[0]} failed ({result.returncode})")
    return json.loads(result.stdout or "{}")


def plain_env(container):
    return {v["name"]: v.get("value", "") for v in container.get("env", [])
            if "valueFrom" not in v}


def check_adapters(value):
    # Read as the service reads it: any case, spaces around the names and empty items are accepted.
    names = [item.strip().lower() for item in value.split(",")]
    unknown = [name for name in names if name and name not in ADAPTERS]
    require(not unknown, f"Invalid DISABLED_MARKET_ADAPTERS: unknown {', '.join(unknown)}. Accepted: {', '.join(ADAPTERS)}")


def trusted_peers(value):
    # Addresses, not forwarding headers or subnet ranges, from the reviewed environment.
    if not value:
        return ""
    peers = []
    for item in value.split(","):
        ip = ipaddress.ip_address(item.strip())
        if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped:
            ip = ip.ipv4_mapped
        if ip.is_unspecified or ip.is_multicast or getattr(ip, "scope_id", None) or str(ip) == "255.255.255.255":
            raise ValueError("Invalid proxy address")
        peers.append(str(ip))
    return ",".join(dict.fromkeys(peers))


def settings(container, env):
    # Keep settings managed outside Actions from the serving revision only.
    values = plain_env(container)
    values.pop("MARKET_SYNC_SECRET", None)
    for key in list(values):
        if key.casefold() in {"proxy__knownproxies", "aspnetcore_forwardedheaders_enabled",
                              "dotnet_forwardedheaders_enabled", "forwardedheaders_enabled"}:
            del values[key]
    peers = trusted_peers(env.get("CLOUD_RUN_API_KNOWN_PROXIES", ""))
    if peers:
        values["Proxy__KnownProxies"] = peers
    for key in KEYS:
        value = env[key]
        if key == "Market__OfficialOwners" and not value:
            continue
        require(not any(ch in value for ch in ('"', "'", "\n", "\r")), f"Invalid {key}")
        if key.startswith("BRAPI_"):
            require(re.fullmatch("[0-9]*", value), f"Invalid {key}")
        if key == "FIREBASE_AUTH_DOMAIN":
            # A host alone: the page puts the scheme and the path of the sign in.
            require(re.fullmatch(r"([a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+)?", value), f"Invalid {key}")
        if key == "MARKET_B3_PRIMARY":
            require(value in ("", "brapi", "yahoo"), f"Invalid {key}")
        if key == "CONFIG_SOURCE":
            require(value in ("", "platform", "env"), f"Invalid {key}")
        if key == "DISABLED_MARKET_ADAPTERS":
            check_adapters(value)
        if key == "GA_MEASUREMENT_ID":
            require(re.fullmatch("(G-[A-Z0-9]+)?", value), f"Invalid {key}")
        values[key] = value
    require(values["ALLOWED_EMAILS"].strip(), "Empty investor list")
    origins = [item.strip() for item in values["CORS_ALLOWED_ORIGINS"].split(",")]
    require(WEB in origins and "*" not in origins, "Check the Flutter Web origin")
    return values


def secrets(env):
    names = ["OAUTH_JWT_SECRET", "GEMINI_API_KEY", "BRAPI_TOKEN"]
    # Without a stream the key is useless, and its permission is not required.
    if env.get("GA_MEASUREMENT_ID"):
        names.append("GA_API_SECRET")
    return {key: key for key in names}


def verify_revision(spec, expected, refs, runtime):
    require(spec["serviceAccountName"] == runtime, "Unexpected runtime identity")
    container = spec["containers"][0]
    require(plain_env(container) == expected, "Deployed environment differs from input")
    actual = {v["name"]: v["valueFrom"]["secretKeyRef"]["name"]
              for v in container["env"] if "valueFrom" in v}
    require(actual == refs, "Unexpected secret references")


def smoke(url, *, verify_peer=True):
    require(url.startswith("https://"), "HTTPS required")
    health = Request(url + "/api/v1/health", headers={"X-Cnt-Proxy-Probe": "1"} if verify_peer else {})
    with urlopen(health, timeout=60) as response:
        require(response.status == 200 and response.geturl() == health.full_url, "Health check failed")
        if verify_peer:
            require(response.headers.get("X-Cnt-Proxy-Verified") == "1",
                    "Cloud Run peer unverified. Review the immediate proxy before promotion.")
    path = url + "/api/auth/me"
    request = Request(path, method="OPTIONS", headers={
        "Origin": WEB, "Access-Control-Request-Method": "GET",
        "Access-Control-Request-Headers": "authorization",
    })
    with urlopen(request, timeout=30) as response:
        require(response.status == 204 and response.headers.get("Access-Control-Allow-Origin") == WEB,
                "Flutter Web origin rejected")
    try:
        with urlopen(path, timeout=30):
            raise RuntimeError("Anonymous profile access was allowed")
    except HTTPError as error:
        require(error.code == 401, "Unexpected anonymous profile response")


def serving(routes):
    active = [t["revisionName"] for t in routes if t.get("percent", 0) > 0]
    require(len(active) == 1, "Expected a single serving revision")
    return active[0]


def release(service, url, previous, candidate, tag):
    def routes():
        return gcloud("services", "describe", service)["status"]["traffic"]

    def switch(revision):
        gcloud("services", "update-traffic", service, f"--to-revisions={revision}=100")

    traffic = routes()
    target = next(t for t in traffic if t.get("tag") == tag and t["revisionName"] == candidate)
    require(serving(traffic) == previous, "Concurrent change to traffic")
    smoke(target["url"])
    require(serving(routes()) == previous, "Concurrent change during verification")
    print("Tagged revision validated", candidate, flush=True)
    try:
        switch(candidate)
        require(serving(routes()) == candidate, "Promotion not confirmed")
        smoke(url)
    except Exception:
        if serving(routes()) == candidate:
            switch(previous)
            require(serving(routes()) == previous, "Rollback not confirmed")
            smoke(url, verify_peer=False)  # The rollback target may predate this probe.
            print("Restored", previous, flush=True)
        raise
    print("Serving", candidate, flush=True)


def deploy(source):
    env = os.environ
    service = env["CLOUD_RUN_SERVICE"]
    runtime = env["RUNTIME"]
    suffix = f'gh-{env["GITHUB_RUN_ID"]}-{env["GITHUB_RUN_ATTEMPT"]}'
    candidate = f"{service}-{suffix}"
    # The traffic tag shares the Cloud Run hostname budget with the service.
    tag = suffix
    require(len(service) + len(tag) <= 46, "Cloud Run service and traffic tag exceed 46 characters")
    previous = serving(gcloud("services", "describe", service)["status"]["traffic"])
    active = gcloud("revisions", "describe", previous)["spec"]
    require(active["serviceAccountName"] == runtime, "Review runtime before deployment")
    values = settings(active["containers"][0], env)
    refs = secrets(env)
    # JSON is valid YAML. Keep the file outside the source archive, private and ephemeral.
    with tempfile.NamedTemporaryFile(mode="w", dir=env["RUNNER_TEMP"], suffix=".yaml") as config:
        json.dump(values, config)
        config.flush()
        print("Building without traffic", candidate, flush=True)
        gcloud("deploy", service, "--source", source, "--service-account", runtime,
               "--no-traffic", "--tag", tag, "--revision-suffix", suffix,
               "--env-vars-file", config.name, "--set-secrets",
               ",".join(f"{key}={ref}:latest" for key, ref in refs.items()))
    try:
        spec = gcloud("revisions", "describe", candidate)["spec"]
        verify_revision(spec, values, refs, runtime)
        release(service, values["PUBLIC_API_ORIGIN"], previous, candidate, tag)
    finally:
        gcloud("services", "update-traffic", service, f"--remove-tags={tag}")


if __name__ == "__main__":
    deploy(sys.argv[1])
