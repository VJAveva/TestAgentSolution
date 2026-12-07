"""Golden test runner: every request in requests.yaml must produce the reference pipelines exactly.
Run:  python -I golden/run_golden.py      (exit code 0 = all pass)"""
import copy
import json
import os
import re
import shutil
import sys
import tempfile
import xml.etree.ElementTree as ET

import yaml

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "engine"))
import pipeline_assistant as pa  # noqa: E402

GOLD = os.path.join(ROOT, "golden")
PARAMS = os.path.join(GOLD, "fixtures", "Parameters")


def reference_items():
    items = {}
    for f in ("Fleet10-WatchList.xml", "SPTest-WatchList.xml"):
        for wi in ET.parse(os.path.join(GOLD, "reference", f)).getroot().iter("WatchItem"):
            items[wi.get("Tag")] = wi
    return items


def canon(e):
    """Structural form: tag, sorted attributes, children in order."""
    return (e.tag, tuple(sorted(e.attrib.items())), tuple(canon(c) for c in e))


def first_diff(a, b, path="WatchItem"):
    if a.tag != b.tag:
        return f"{path}: element {a.tag} != {b.tag}"
    for k in sorted(set(a.attrib) | set(b.attrib)):
        if a.get(k) != b.get(k):
            return f"{path}@{k}: got {a.get(k)!r} want {b.get(k)!r}"
    if len(a) != len(b):
        return f"{path}: {len(a)} children, want {len(b)}"
    for i, (x, y) in enumerate(zip(a, b)):
        d = first_diff(x, y, f"{path}/{x.tag}[{i}]")
        if d:
            return d
    return None


def main():
    kb = pa.KB()
    ref = reference_items()
    cases = yaml.safe_load(open(os.path.join(GOLD, "requests.yaml"), encoding="utf-8"))["cases"]
    tmp = tempfile.mkdtemp()
    passed = failed = 0

    def check(cid, ok, why=""):
        nonlocal passed, failed
        passed += ok
        failed += not ok
        print(f"{'PASS' if ok else 'FAIL'}  {cid}" + ("" if ok else f"  -> {why}"))

    for c in cases:
        store = pa.LearnStore(os.path.join(tmp, f"{c['id']}.db"))
        res, plans = pa.run(c["request"], kb, params_dir=PARAMS, answers=c.get("answers", {}), store=store)
        if "expect_questions" in c:
            got = [q["id"] for q in res["questions"]]
            check(c["id"], got == c["expect_questions"], f"questions {got}")
            continue
        if res["questions"]:
            check(c["id"], False, f"unexpected questions {[q['id'] for q in res['questions']]}")
            continue
        tags = [p.tag for p in plans]
        if sorted(tags) != sorted(c["expect"]):
            check(c["id"], False, f"pipelines {tags}")
            continue
        why = ""
        for p in plans:
            if p.tag in ref:
                d = first_diff(ET.fromstring(p.xml), ref[p.tag])
                if d:
                    why = f"{p.tag}: {d}"
                    break
        fails = sorted({x["rule"] for x in res["problems"] if x["level"] == "FAIL"})
        if not why and fails != sorted(c.get("problems", [])):
            why = f"problems {fails}, want {sorted(c.get('problems', []))}"
        if not why and "expect_confirmations" in c and len(res["confirmations"]) != c["expect_confirmations"]:
            why = f"confirmations {res['confirmations']}"
        check(c["id"], not why, why)

    # ---- Fix verification: after adding _WarmRDIFolder (Fix-WarmRDIFolder.ps1) the WARM pipelines are clean
    fixed = os.path.join(tmp, "Params-fixed")
    shutil.copytree(PARAMS, fixed)
    for rel in ("SP2023R2SP2", "SP2026", "SP2026R2"):
        f = os.path.join(fixed, rel, f"{rel}-pipeline-config.json")
        d = json.load(open(f, encoding="utf-8-sig"))
        d["Global"]["_WarmRDIFolder"] = f"C:\\TestSetup\\WarmRDI\\{rel}"
        json.dump(d, open(f, "w", encoding="utf-8"), indent=2)
    res, _ = pa.run("warm setup for all releases", kb, params_dir=fixed)
    check("FIX1 warm clean after _WarmRDIFolder added", not res["problems"], str(res["problems"]))

    # ---- Placeholder password is caught (the 'Unauthorized' revert)
    ph = os.path.join(tmp, "Params-ph")
    shutil.copytree(fixed, ph)
    f = os.path.join(ph, "SP2026", "SP2026-pipeline-config.json")
    d = json.load(open(f, encoding="utf-8"))
    d["Global"]["_RcloudPassword"] = "<copy from current file on JVGR22>"
    json.dump(d, open(f, "w", encoding="utf-8"), indent=2)
    res, _ = pa.run("SP2026 five nodes", kb, params_dir=ph)
    check("RULE placeholder password -> FAIL", any(x["rule"] == "NO_PLACEHOLDER" for x in res["problems"]))

    # ---- Apply: writes WatchList + parameter entry, keeps passwords, second run adds nothing
    wl = os.path.join(tmp, "WatchList.xml")
    open(wl, "w", encoding="utf-8").write('<?xml version="1.0" encoding="utf-8"?>\n<WatchList>\n</WatchList>\n')
    res, _ = pa.run("SP2023R2SP2 three nodes with patch", kb, params_dir=fixed, watchlist=wl, do_apply=True,
                    answers={})
    pf = os.path.join(fixed, "SP2023R2SP2", "SP2023R2SP2-pipeline-config.json")
    d = json.load(open(pf, encoding="utf-8"))
    ok = (res["applied"] or "").startswith("Applied") and "SP2023R2SP2P01-Three Nodes" in open(wl).read() \
        and d["Global"]["_RcloudPassword"] == "(fixture - not a real password)"
    # P01 entry already existed in fixture? then only WatchList changes - both fine
    check("APPLY writes WatchList, keeps passwords", ok, str(res["applied"]))
    ET.parse(wl)
    res2, _ = pa.run("SP2023R2SP2 three nodes with patch", kb, params_dir=fixed, watchlist=wl, do_apply=True)
    check("APPLY twice adds nothing (WARN already exists)",
          any(x["level"] == "WARN" for x in res2["problems"]) and "Nothing new" in (res2["applied"] or ""),
          str(res2["applied"]))

    # ---- Learning: 'jv boxes' asked 3 times -> learned; 4th time no question
    store = pa.LearnStore(os.path.join(tmp, "learn.db"))
    for _ in range(3):
        r, _ = pa.run("install on the jv boxes for sp2026", kb, params_dir=fixed, store=store,
                      answers={"pool": "Sanity"})
    r, plans = pa.run("smoke on the jv boxes for sp2026r2", kb, params_dir=fixed, store=store)
    check("LEARN 'jv boxes' -> Sanity after 3 answers", not r["questions"] and plans
          and plans[0].tag == "SP2026R2-Five Nodes", str(r["questions"]))
    store2 = pa.LearnStore(os.path.join(tmp, "learn2.db"))
    for v in ("Sanity", "Sanity", "Warm", "Sanity"):
        pa.run("install on the jv boxes for sp2026", kb, params_dir=fixed, store=store2, answers={"pool": v})
    r, _ = pa.run("install on the jv boxes for sp2026", kb, params_dir=fixed, store=store2)
    check("LEARN contradiction blocks promotion", bool(r["questions"]))

    print(f"\n{passed} passed, {failed} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
