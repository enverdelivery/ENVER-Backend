"""Project test identity, counts and timing without copying raw TRX fields."""
import datetime
import json
import os
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

trx, output, code = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2]), int(sys.argv[3])
summary = {"sourceSha": os.environ.get("GITHUB_SHA"), "runId": os.environ.get("GITHUB_RUN_ID"),
           "diagnosticOnly": True, "exitCode": code, "counts": None, "firstFailure": None}


def millis(value):
    try:
        return int(datetime.datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp() * 1000)
    except (ValueError, AttributeError):
        return None


if trx.is_file() and trx.stat().st_size <= 32 * 1024 * 1024:
    tree = ET.parse(trx)
    counters = tree.find(".//{*}Counters")
    if counters is not None:
        summary["counts"] = {k: int(counters.get(k, "0")) for k in ("total", "passed", "failed", "notExecuted")}
    identities = {}
    for test in tree.findall(".//{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            name = method.get("className", "") + "." + method.get("name", "")
            if re.fullmatch(r"Enver\.API\.IntegrationTests\.[A-Za-z0-9_.]{1,240}", name):
                identities[test.get("id")] = name
    failures = [(millis(r.get("endTime")), r) for r in tree.findall(".//{*}UnitTestResult") if r.get("outcome") == "Failed"]
    if failures:
        end, first = min(failures, key=lambda f: f[0] if f[0] is not None else float("inf"))
        start = millis(first.get("startTime"))
        summary["firstFailure"] = {"TEST": identities.get(first.get("testId"), "UNKNOWN"),
                                   "START_UTC_MS": start,
                                   "END_UTC_MS": end, "ELAPSED_MS": end - start if end is not None and start is not None else None,
                                   "ERROR_CATEGORY": "UNKNOWN"}
        samples = output / "mongo.ndjson"
        if start is not None and end is not None and samples.is_file() and samples.stat().st_size <= 8 * 1024 * 1024:
            allowed_phases = {"CREATE_ORDER", "HTTP_JSON", "HTTP_PROBLEM"}
            phases = []
            for line in samples.read_text(encoding="utf-8").splitlines():
                sample = json.loads(line)
                time, phase = sample.get("UTC_MS"), sample.get("PHASE")
                if isinstance(time, int) and start <= time <= end and phase in allowed_phases:
                    phases.append({"UTC_MS": time, "PHASE": phase, "SERVER_SAMPLE_PRESENT": isinstance(sample.get("SERVER"), dict)})
            # A time-window match is not proof the operation belonged to the failed test.
            summary["firstFailure"]["phaseSamplesInTestWindow"] = sorted(phases, key=lambda p: p["UTC_MS"])[:2]

(output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
print(json.dumps(summary))
if code == 0 and summary["counts"] != {"total": 425, "passed": 425, "failed": 0, "notExecuted": 0}:
    sys.exit(1)
