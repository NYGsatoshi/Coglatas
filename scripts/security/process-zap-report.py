#!/usr/bin/env python3
"""Reduce SEC-06 ZAP output to reproducible, secret-free blocking evidence."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
from collections import Counter
from pathlib import Path
from typing import Any, NoReturn
from urllib.parse import parse_qsl, unquote, unquote_plus, urlsplit, urlunsplit

FORBIDDEN_VALUES_ENV = "COGLATAS_SECURITY_ZAP_FORBIDDEN_VALUES"
ALLOW_UNSANITIZED_ENV = "COGLATAS_SECURITY_ZAP_ALLOW_UNSANITIZED"
RISK_FROM_CODE = {
    "0": "Informational",
    "1": "Low",
    "2": "Medium",
    "3": "High",
}
RISK_ORDER = ("High", "Medium", "Low", "Informational")


def fail(message: str) -> NoReturn:
    raise SystemExit(f"SEC-06 ZAP report rejected: {message}")


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def safe_text(value: Any, limit: int = 180) -> str:
    text = str(value or "")
    text = re.sub(r"[\x00-\x1f\x7f]+", " ", text).strip()
    return text[:limit]


def normalize_origin(raw: str) -> str:
    try:
        parsed = urlsplit(raw)
        port = parsed.port
    except ValueError as exc:
        fail(f"invalid origin {raw!r}: {exc}")
    if parsed.scheme not in {"http", "https"} or not parsed.hostname:
        fail(f"invalid HTTP(S) origin {raw!r}")
    if parsed.username is not None or parsed.password is not None:
        fail("origin userinfo is forbidden")
    host = parsed.hostname.rstrip(".").lower()
    display_host = f"[{host}]" if ":" in host else host
    default_port = (parsed.scheme == "http" and port in {None, 80}) or (
        parsed.scheme == "https" and port in {None, 443}
    )
    netloc = display_host if default_port else f"{display_host}:{port}"
    return urlunsplit((parsed.scheme.lower(), netloc, "", "", ""))


def safe_location(raw: Any, target_origin: str) -> dict[str, Any] | None:
    if not raw:
        return None
    value = str(raw)
    parsed = urlsplit(value)
    if not parsed.scheme or not parsed.netloc:
        fail("alert instance URI must be absolute")
    location_origin = normalize_origin(value)
    if location_origin != target_origin:
        fail(f"cross-origin alert evidence observed: {location_origin!r}")
    query_names = sorted(
        {key[:80] for key, _ in parse_qsl(parsed.query, keep_blank_values=True) if key}
    )
    return {
        "path": parsed.path or "/",
        "queryParameterNames": query_names,
    }


def normalize_risk(alert: dict[str, Any]) -> str | None:
    """Reject conflicting native risk fields rather than laundering High to Low."""
    riskdesc = safe_text(alert.get("riskdesc"), 64)
    described = None
    if riskdesc:
        head = riskdesc.split(" ", 1)[0].strip().lower()
        if head == "informational":
            described = "Informational"
        elif head in {"high", "medium", "low"}:
            described = head.title()
    coded = RISK_FROM_CODE.get(str(alert.get("riskcode", "")))
    if described is not None and coded is not None and described != coded:
        fail("ZAP risk description and numeric risk code disagree")
    return described or coded


def load_forbidden_values() -> tuple[list[str], bool]:
    raw = os.environ.get(FORBIDDEN_VALUES_ENV, "")
    allow_unsanitized = os.environ.get(ALLOW_UNSANITIZED_ENV) == "1"
    if not raw:
        if allow_unsanitized:
            return [], True
        fail(
            f"{FORBIDDEN_VALUES_ENV} is not set; SEC-06 cannot prove the evidence "
            "is free of ephemeral authentication material"
        )
    try:
        values = json.loads(raw)
    except json.JSONDecodeError as exc:
        fail(f"{FORBIDDEN_VALUES_ENV} is invalid JSON: {exc}")
    if not isinstance(values, list) or not all(isinstance(value, str) for value in values):
        fail(f"{FORBIDDEN_VALUES_ENV} must be a JSON array of strings")
    filtered = sorted({value for value in values if value})
    if not filtered and not allow_unsanitized:
        fail(
            f"{FORBIDDEN_VALUES_ENV} contains no non-empty values; SEC-06 cannot "
            "prove the evidence is free of ephemeral authentication material"
        )
    return filtered, allow_unsanitized


def site_alerts(site: Any, target_origin: str) -> list[Any]:
    if not isinstance(site, dict):
        fail("site entry must be an object")
    site_name = site.get("@name")
    if site_name and normalize_origin(str(site_name)) != target_origin:
        fail(f"report contains non-target site {site_name!r}")
    alerts = site.get("alerts", []) or []
    if not isinstance(alerts, list):
        fail("site alerts must be an array")
    return alerts


def normalize_instances(instances: Any, target_origin: str) -> list[dict[str, Any]]:
    if not isinstance(instances, list):
        fail("alert instances must be an array")

    safe_instances: list[dict[str, Any]] = []
    for instance in instances:
        if not isinstance(instance, dict):
            fail("alert instance must be an object")
        location = safe_location(instance.get("uri"), target_origin)
        entry: dict[str, Any] = {
            "method": safe_text(instance.get("method"), 16).upper() or "UNKNOWN",
            "parameter": safe_text(instance.get("param"), 120),
        }
        if location is not None:
            entry.update(location)
        safe_instances.append(entry)
    return safe_instances


def normalized_instance_count(alert: dict[str, Any], instance_count: int, plugin_id: str) -> int:
    declared_count = alert.get("count")
    try:
        count = int(declared_count) if declared_count is not None else instance_count
    except (TypeError, ValueError):
        fail(f"invalid instance count for rule {plugin_id!r}")
    return max(count, instance_count, 0)


def normalize_alert(
    alert: Any, target_origin: str
) -> tuple[str, str, int, dict[str, Any]]:
    if not isinstance(alert, dict):
        fail("alert entry must be an object")
    plugin_id = safe_text(alert.get("pluginid") or alert.get("alertRef"), 40) or "unknown"
    risk = normalize_risk(alert)
    if risk is None:
        fail(f"alert {plugin_id!r} has an unrecognized risk classification")
    name = safe_text(alert.get("name") or alert.get("alert"), 160) or "Unnamed ZAP alert"
    instances = alert.get("instances", []) or []
    safe_instances = normalize_instances(instances, target_origin)
    count = normalized_instance_count(alert, len(instances), plugin_id)
    safe_alert = {
        "ruleId": plugin_id,
        "name": name,
        "risk": risk,
        "confidence": safe_text(alert.get("confidence"), 40),
        "cweId": safe_text(alert.get("cweid"), 20),
        "wascId": safe_text(alert.get("wascid"), 20),
        "instanceCount": count,
        "instances": safe_instances[:25],
    }
    return risk, plugin_id, count, safe_alert


def reduce_alerts(
    sites: list[Any], target_origin: str
) -> tuple[Counter[str], Counter[str], Counter[str], list[dict[str, Any]]]:
    """Normalize ZAP alerts into deterministic, metadata-only evidence."""
    risk_counts: Counter[str] = Counter()
    rule_counts: Counter[str] = Counter()
    instance_counts: Counter[str] = Counter()
    safe_alerts: list[dict[str, Any]] = []

    for site in sites:
        for alert in site_alerts(site, target_origin):
            risk, plugin_id, count, safe_alert = normalize_alert(alert, target_origin)
            risk_counts[risk] += 1
            rule_counts[plugin_id] += 1
            instance_counts[plugin_id] += count
            safe_alerts.append(safe_alert)

    safe_alerts.sort(
        key=lambda item: (
            RISK_ORDER.index(item["risk"]) if item["risk"] in RISK_ORDER else 99,
            item["ruleId"],
            item["name"],
        )
    )
    return risk_counts, rule_counts, instance_counts, safe_alerts


def enforce_blocking_policy(scanner_exit: int, risk_counts: Counter[str]) -> None:
    """Apply the SEC-06 fail-closed scanner/high-risk blocking policy."""
    high_alerts = risk_counts.get("High", 0)
    if scanner_exit != 0 and high_alerts:
        fail(
            f"scanner exited {scanner_exit} with "
            f"{high_alerts} High-risk alert type(s); High findings are blocking"
        )
    if scanner_exit != 0:
        fail(
            f"scanner exited non-zero ({scanner_exit}); "
            "ZAP failure/timeout cannot be green"
        )
    if high_alerts:
        fail(f"{high_alerts} High-risk alert type(s) are blocking")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--raw-report", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--metadata", required=True, type=Path)
    parser.add_argument("--attribution-report", type=Path)
    parser.add_argument("--role", required=True)
    parser.add_argument("--target", required=True)
    parser.add_argument("--scanner-version", required=True)
    parser.add_argument("--scanner-image", required=True)
    parser.add_argument("--scanner-exit", required=True, type=int)
    parser.add_argument("--contract", required=True, type=Path)
    parser.add_argument("--automation-plan", required=True, type=Path)
    parser.add_argument("--policy", required=True, type=Path)
    parser.add_argument("--addon-list-sha256", required=True)
    return parser.parse_args()


def load_report(args: argparse.Namespace) -> tuple[str, list[Any]]:
    for path in (args.contract, args.automation_plan, args.policy):
        if not path.is_file():
            fail(f"required input is missing: {path}")
    for path in (args.automation_plan, args.policy):
        if path.stat().st_size == 0:
            fail(f"required input is empty: {path}")
    if not args.raw_report.is_file() or args.raw_report.stat().st_size == 0:
        fail("scanner reported without a non-empty JSON report")

    try:
        raw = json.loads(args.raw_report.read_text(encoding="utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        fail(f"raw ZAP report is invalid JSON: {exc}")
    if not isinstance(raw, dict):
        fail("raw ZAP report root must be an object")

    target_origin = normalize_origin(args.target)
    sites = raw.get("site", [])
    if sites is None:
        sites = []
    if not isinstance(sites, list):
        fail("raw ZAP report site field must be an array")
    if args.scanner_exit == 0 and not sites:
        fail("scanner exited successfully without scanned-site coverage")
    return target_origin, sites


def scan_status(scanner_exit: int, high_alerts: int) -> str:
    if high_alerts:
        return "blocked-high"
    if scanner_exit != 0:
        return "scanner-failed"
    return "passed"


def unique_attribution_fields(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for key, child in pairs:
        if key in value:
            fail("duplicate attribution field")
        value[key] = child
    return value


def load_attribution(args: argparse.Namespace, alerts: list[dict[str, Any]]) -> dict[str, Any]:
    """Accept only closed, value-free metadata from the alert's own JVM message."""
    path = getattr(args, "attribution_report", None)
    if path is None:
        return {"status": "not-captured", "instances": [], "sqlResponses": {"status": "not-captured", "instances": []}}
    try:
        if path.stat().st_size > 2 * 1024 * 1024:
            fail("attribution evidence exceeds size limit")
        value = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_attribution_fields)
        contract = json.loads(args.contract.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        fail("privacy-safe attribution evidence missing or invalid")
    names: set[str] = set()

    def walk(schema: Any) -> None:
        if isinstance(schema, dict):
            if isinstance(schema.get("properties"), dict):
                names.update(schema["properties"])
            for child in schema.values():
                walk(child)
        elif isinstance(schema, list):
            for child in schema:
                walk(child)

    walk(contract)
    if not isinstance(value, dict) or set(value) != {"schemaVersion", "role", "scopeRuleId", "instances", "sqlResponses"}:
        fail("unsafe attribution fields")
    if (type(value["schemaVersion"]) is not int or value["schemaVersion"] != 2
            or value["role"] not in ("alpha-owner", "alpha-restricted", "beta-owner")
            or value["role"] != args.role or value["scopeRuleId"] != "10062"):
        fail("attribution role/schema mismatch")
    instances = value["instances"]
    expected = sum(a["instanceCount"] for a in alerts if a["ruleId"] == "10062" and a["risk"] == "High")
    if not isinstance(instances, list) or len(instances) != expected or len(instances) > 500:
        fail("attribution instance inventory mismatch")
    ids: set[int] = set()
    statuses = {"empty-evidence", "body-limit", "non-json-body", "location-limit", "matched-json-property", "no-scalar-match", "message-unavailable"}
    for instance in instances:
        if not isinstance(instance, dict) or set(instance) != {"alertId", "ruleId", "risk", "status", "locations"}:
            fail("unsafe attribution instance fields")
        if (type(instance["alertId"]) is not int or instance["alertId"] < 0 or instance["alertId"] in ids
                or instance["ruleId"] != "10062" or instance["risk"] != "High" or instance["status"] not in statuses):
            fail("invalid attribution identity/status")
        ids.add(instance["alertId"])
        locations = instance["locations"]
        if not isinstance(locations, list) or len(locations) > 16:
            fail("invalid attribution location inventory")
        for location in locations:
            if not isinstance(location, dict) or set(location) != {"schemaPath", "valueCategory", "matchKind"}:
                fail("unsafe attribution location fields")
            if (not isinstance(location["schemaPath"], list) or len(location["schemaPath"]) > 33
                    or not all(isinstance(p, str) and p in names | {"*", "__unmodeled__"} for p in location["schemaPath"])
                    or location["valueCategory"] not in {"text", "number", "boolean", "uuid", "uuid-substring"}
                    or location["matchKind"] not in {"exact", "substring"}):
                fail("unsafe attribution location metadata")
        if (instance["status"] == "matched-json-property" and not locations
                or instance["status"] not in {"matched-json-property", "location-limit"} and locations):
            fail("inconsistent attribution status")
    sql_responses = validate_sql_responses(value["sqlResponses"], alerts)
    if ids & {instance["alertId"] for instance in sql_responses}:
        fail("duplicate attribution alert identity")
    return {"status": "captured", "scopeRuleId": "10062", "instances": instances,
            "sqlResponses": {"status": "captured", "scopeRuleId": "40018", "instances": sql_responses}}


def validate_sql_responses(instances: Any, alerts: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Retain only finite diagnostics from every High 40018 alert's own message."""
    expected = sum(a["instanceCount"] for a in alerts if a["ruleId"] == "40018" and a["risk"] == "High")
    if not isinstance(instances, list) or len(instances) != expected or len(instances) > 500:
        fail("response diagnostic instance inventory mismatch")
    ids: set[int] = set()
    for instance in instances:
        validate_sql_response_identity(instance, ids)
        validate_sql_response_classification(instance)
        validate_sql_response_state(instance)
    return instances


def validate_sql_response_identity(instance: Any, ids: set[int]) -> None:
    fields = {"alertId", "ruleId", "risk", "status", "responseStatusCode", "mediaType", "bodyClassification"}
    if not isinstance(instance, dict) or set(instance) != fields:
        fail("unsafe response diagnostic fields")
    if (type(instance["alertId"]) is not int or not 0 <= instance["alertId"] <= 2147483647
            or instance["alertId"] in ids or instance["ruleId"] != "40018" or instance["risk"] != "High"):
        fail("invalid response diagnostic identity")
    ids.add(instance["alertId"])


def validate_sql_response_classification(instance: dict[str, Any]) -> None:
    if (instance["status"] not in ("captured", "message-unavailable", "response-header-unavailable")
            or instance["mediaType"] not in ("json", "html", "other", "unavailable")
            or instance["bodyClassification"] not in ("endpoint-not-found-envelope", "other-json", "non-json", "body-limit", "body-unavailable")):
        fail("unsafe response diagnostic classification")


def validate_sql_response_state(instance: dict[str, Any]) -> None:
    code = instance["responseStatusCode"]
    if instance["status"] == "captured":
        if type(code) is not int or not 100 <= code <= 599:
            fail("invalid response diagnostic HTTP status")
    elif code is not None or instance["mediaType"] != "unavailable" or instance["bodyClassification"] != "body-unavailable":
        fail("inconsistent unavailable response diagnostic")
    if (instance["bodyClassification"] == "endpoint-not-found-envelope"
            and (code != 404 or instance["mediaType"] != "json")):
        fail("inconsistent endpoint-not-found response diagnostic")


def build_evidence(
    args: argparse.Namespace,
    target_origin: str,
    risk_counts: Counter[str],
    rule_counts: Counter[str],
    instance_counts: Counter[str],
    safe_alerts: list[dict[str, Any]],
    forbidden_values: list[str],
    allow_unsanitized: bool,
) -> dict[str, Any]:
    return {
        "schemaVersion": 1,
        "control": "SEC-06",
        "scanner": {
            "name": "OWASP ZAP",
            "version": args.scanner_version,
            "image": args.scanner_image,
            "exitCode": args.scanner_exit,
        },
        "role": args.role,
        "target": {
            "origin": target_origin,
            "isolated": True,
            "externalNetworkAccess": False,
        },
        "inputs": {
            "openApiSha256": sha256_file(args.contract),
            "automationPlanSha256": sha256_file(args.automation_plan),
            "policySha256": sha256_file(args.policy),
            "addonListSha256": args.addon_list_sha256,
        },
        "sanitization": {
            "forbiddenValueCount": len(forbidden_values),
            "unsanitizedAllowed": allow_unsanitized,
        },
        "summary": {
            "uniqueAlertsByRisk": {
                risk: risk_counts.get(risk, 0) for risk in RISK_ORDER
            },
            "uniqueAlertsByRule": dict(sorted(rule_counts.items())),
            "instancesByRule": dict(sorted(instance_counts.items())),
            "blockingHighAlerts": risk_counts.get("High", 0),
        },
        "alerts": safe_alerts,
        "attribution": load_attribution(args, safe_alerts),
    }


MAX_PERCENT_DECODE_LAYERS = 16


def percent_decoded_layers(rendered: str) -> list[str]:
    """Return the text and every successive percent-decoded form until stable.

    Multiply encoded values (for example ``%252F``) are recovered layer by
    layer so that forbidden material cannot hide behind repeated encoding.
    Both ``unquote`` and ``unquote_plus`` chains are evaluated. Content that is
    still changing after the layer limit is rejected (fail closed).
    """
    layers: list[str] = [rendered]
    for decoder in (unquote, unquote_plus):
        current = rendered
        for _ in range(MAX_PERCENT_DECODE_LAYERS):
            decoded = decoder(current)
            if decoded == current:
                break
            layers.append(decoded)
            current = decoded
        else:
            if decoder(current) != current:
                fail("sanitized evidence uses excessive percent-encoding layers")
    return layers


def assert_sanitized(rendered: str, forbidden_values: list[str]) -> None:
    layers = percent_decoded_layers(rendered)
    for value in forbidden_values:
        escaped_value = json.dumps(value)[1:-1]
        if any(value in layer or escaped_value in layer for layer in layers):
            fail("sanitized evidence still contains ephemeral authentication material")


def write_evidence(
    args: argparse.Namespace,
    evidence: dict[str, Any],
    risk_counts: Counter[str],
    forbidden_values: list[str],
) -> None:
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.metadata.parent.mkdir(parents=True, exist_ok=True)
    rendered = json.dumps(evidence, indent=2, sort_keys=True) + "\n"
    assert_sanitized(rendered, forbidden_values)
    args.output.write_text(rendered, encoding="utf-8")

    metadata = {
        "control": "SEC-06",
        "role": args.role,
        "status": scan_status(args.scanner_exit, risk_counts.get("High", 0)),
        "scannerVersion": args.scanner_version,
        "scannerImage": args.scanner_image,
        "openApiSha256": evidence["inputs"]["openApiSha256"],
        "automationPlanSha256": evidence["inputs"]["automationPlanSha256"],
        "policySha256": evidence["inputs"]["policySha256"],
        "addonListSha256": args.addon_list_sha256,
        "forbiddenValueCount": len(forbidden_values),
        "unsanitizedAllowed": evidence["sanitization"]["unsanitizedAllowed"],
        "highAlerts": risk_counts.get("High", 0),
        "mediumAlerts": risk_counts.get("Medium", 0),
        "lowAlerts": risk_counts.get("Low", 0),
        "informationalAlerts": risk_counts.get("Informational", 0),
    }
    if ".." in str(args.metadata):
        fail("Invalid file path")
    args.metadata.write_text(
        json.dumps(metadata, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
    )


def main() -> None:
    args = parse_args()
    forbidden_values, allow_unsanitized = load_forbidden_values()
    target_origin, sites = load_report(args)
    risk_counts, rule_counts, instance_counts, safe_alerts = reduce_alerts(
        sites, target_origin
    )
    evidence = build_evidence(
        args,
        target_origin,
        risk_counts,
        rule_counts,
        instance_counts,
        safe_alerts,
        forbidden_values,
        allow_unsanitized,
    )
    write_evidence(args, evidence, risk_counts, forbidden_values)
    enforce_blocking_policy(args.scanner_exit, risk_counts)
    print(
        "SEC-06 ZAP report accepted: "
        f"role={args.role} high={risk_counts.get('High', 0)} "
        f"medium={risk_counts.get('Medium', 0)} low={risk_counts.get('Low', 0)} "
        f"info={risk_counts.get('Informational', 0)}"
    )


if __name__ == "__main__":
    main()
