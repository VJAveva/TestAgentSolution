"""
Pipeline Assistant - reference engine (executable spec for the C# port).

  request text -> 1 Understand -> 2 Ask only gaps -> 3 Assemble -> 4 Validate -> 5 Propose / Apply -> 6 Record + Learn

Deterministic: the knowledge base (kb/*.yaml) decides, the assembler builds, the rules check.
No AI model is needed. Nothing is saved unless --apply is given, and FAIL problems block --apply.

Usage:
  python -I pipeline_assistant.py "SP2026 five nodes with patch" --params <ParametersDir> --watchlist <WatchList.xml>
  python -I pipeline_assistant.py "..." --answer patch_release=SP2023R2SP2 --apply
"""
from __future__ import annotations

import argparse
import datetime as dt
import difflib
import json
import os
import re
import shutil
import sqlite3
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field, asdict

import yaml

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_KB = os.path.join(os.path.dirname(HERE), "kb")


# ----------------------------------------------------------------------------------------------------------------
# Knowledge base
# ----------------------------------------------------------------------------------------------------------------
class KB:
    def __init__(self, folder: str = DEFAULT_KB):
        def load(name):
            with open(os.path.join(folder, name), encoding="utf-8") as f:
                return yaml.safe_load(f)
        self.pools = load("pools.yaml")
        self.rel = load("releases.yaml")
        self.blocks = load("blocks.yaml")
        self.vocab = load("vocabulary.yaml")
        self.defaults = load("defaults.yaml")
        self.rules = {r["id"]: r for r in load("rules.yaml")["rules"]}
        self._check()

    def _check(self):
        """KbLoader rule: unknown pool / template reference = error naming it."""
        lib = set(self.blocks["library"])
        for pool in self.pools["pools"]:
            for b in self.blocks["blocks"].values():
                t = b["template"].format(pool=pool)
                if t not in lib:
                    raise ValueError(f"KB error: template {t} (pool {pool}) is not in the Library list")
        for name, t in self.blocks["tests"].items():
            for p in t["pools"]:
                if p not in self.pools["pools"]:
                    raise ValueError(f"KB error: tests.{name} names unknown pool {p}")

    @property
    def releases(self) -> dict:
        return self.rel["releases"]

    def all_agents(self) -> dict:
        return {a: pool for pool, p in self.pools["pools"].items() for a in p["agents"]}

    def param_file(self, release: str, params_dir: str | None) -> str:
        root = params_dir or self.rel["param_root"]
        return os.path.join(root, release, f"{release}-pipeline-config.json")


# ----------------------------------------------------------------------------------------------------------------
# Learning store (SQLite). Only words and structure are learned - never values, paths or secrets.
# ----------------------------------------------------------------------------------------------------------------
class LearnStore:
    def __init__(self, path: str):
        self.db = sqlite3.connect(path)
        self.db.executescript("""
            CREATE TABLE IF NOT EXISTS synonym(phrase TEXT, slot TEXT, value TEXT, ts TEXT);
            CREATE TABLE IF NOT EXISTS proposal(id INTEGER PRIMARY KEY, request TEXT, slots TEXT,
                                                tags TEXT, accepted INTEGER, problems INTEGER, ts TEXT);
        """)

    def observe_synonym(self, phrase: str, slot: str, value: str):
        self.db.execute("INSERT INTO synonym VALUES(?,?,?,?)", (phrase, slot, value, _now()))
        self.db.commit()

    def learned(self, slot: str, promote_after: int) -> dict[str, str]:
        """phrase -> value, only when seen >= promote_after times and never contradicted."""
        rows = self.db.execute("SELECT phrase, value, COUNT(*) FROM synonym WHERE slot=? GROUP BY phrase, value",
                               (slot,)).fetchall()
        by_phrase: dict[str, list] = {}
        for phrase, value, n in rows:
            by_phrase.setdefault(phrase, []).append((value, n))
        return {p: v[0][0] for p, v in by_phrase.items() if len(v) == 1 and v[0][1] >= promote_after}

    def record(self, request, slots, tags, accepted, problems):
        self.db.execute("INSERT INTO proposal(request,slots,tags,accepted,problems,ts) VALUES(?,?,?,?,?,?)",
                        (request, json.dumps(slots), json.dumps(tags), int(accepted), problems, _now()))
        self.db.commit()

    def last_accepted(self):
        row = self.db.execute("SELECT slots FROM proposal WHERE accepted=1 ORDER BY id DESC LIMIT 1").fetchone()
        return json.loads(row[0]) if row else None

    def metrics(self):
        n, acc, clean = self.db.execute(
            "SELECT COUNT(*), SUM(accepted), SUM(CASE WHEN problems=0 THEN 1 ELSE 0 END) FROM proposal").fetchone()
        return {"proposals": n, "accepted": acc or 0, "zero_problem": clean or 0}


def _now():
    return dt.datetime.now().isoformat(timespec="seconds")


# ----------------------------------------------------------------------------------------------------------------
# 1 Understand
# ----------------------------------------------------------------------------------------------------------------
@dataclass
class Question:
    id: str
    text: str
    chips: list[str]


@dataclass
class Understanding:
    variants: list[tuple[str, bool]] = field(default_factory=list)   # (release, patch)
    pool: str | None = None
    tests: str | None = None
    confirmations: list[str] = field(default_factory=list)            # "did you mean" notes
    questions: list[Question] = field(default_factory=list)
    unknown_words: list[str] = field(default_factory=list)            # candidates for learning
    notes: list[str] = field(default_factory=list)


def _phrase_regex(phrases):
    phrases = sorted(set(phrases), key=len, reverse=True)
    return re.compile(r"(?<![a-z0-9])(" + "|".join(re.escape(p) for p in phrases) + r")(?![a-z0-9])")


STOP = set("a an and the for on of with to in at by build builds create make set up setup pipeline pipelines "
           "please run nodes node also me my our new four three two one all them it is are do".split())


def understand(text: str, kb: KB, store: LearnStore | None, answers: dict) -> Understanding:
    u = Understanding()
    t = " " + re.sub(r"[_,;:/()]+", " ", text.lower()) + " "
    t = re.sub(r"\s+", " ", t)
    consumed = [False] * len(t)

    def take(m):
        for i in range(m.start(), m.end()):
            consumed[i] = True

    # --- releases (longest alias first), with an attached Pnn = patch variant of that release
    alias = {a: r for r, d in kb.releases.items() for a in d["aliases"]}
    rel_re = re.compile(r"(?<![a-z0-9])(" + "|".join(re.escape(a) for a in sorted(alias, key=len, reverse=True))
                        + r")(\s?p0?\d{1,2})?(?![a-z0-9])")
    mentioned, attached = [], set()
    for m in rel_re.finditer(t):
        r = alias[m.group(1)]
        take(m)
        if m.group(2):
            attached.add(r)
        if r not in mentioned:
            mentioned.append(r)
    bare = {r for r in mentioned}
    # a release counts as "bare" if it appears at least once without Pnn
    bare = {alias[m.group(1)] for m in rel_re.finditer(t) if not m.group(2)}

    if _phrase_regex(kb.vocab["all_releases"]).search(t):
        for r in kb.releases:
            if r not in mentioned:
                mentioned.append(r)
                bare.add(r)

    # --- patch words
    def find(words):
        m = _phrase_regex(words).search(t)
        if m:
            take(m)
        return m
    both = find(kb.vocab["patch"]["both"])
    no = find(kb.vocab["patch"]["without"])
    with_patch = re.search(r"with (patch|p0?\d{1,2})|on top", t)
    if with_patch:
        take(with_patch)
    loose = [m for m in re.finditer(r"(?<![a-z0-9])(p0?\d{1,2}|patch|hotfix)(?![a-z0-9])", t)
             if not consumed[m.start()]]
    for m in loose:
        take(m)

    patch_capable = [r for r in mentioned if kb.releases[r]["patch"]]
    variants: list[tuple[str, bool]] = []
    for r in mentioned:
        if both:
            variants.append((r, False))
            if kb.releases[r]["patch"]:
                variants.append((r, True))
        elif with_patch and not no:
            variants.append((r, True))
        else:
            if r in bare or r not in attached:
                variants.append((r, False))
            if r in attached:
                variants.append((r, True))
    if loose and not both and not with_patch:
        extra = [r for r in patch_capable if (r, True) not in variants]
        if len(mentioned) == 1 and extra:
            variants.append((extra[0], True))
        elif len(extra) > 1 or (extra and len(mentioned) > 1):
            ans = answers.get("patch_release")
            if ans:
                for r in ans.split("+"):
                    if r in kb.releases and (r, True) not in variants:
                        variants.append((r, True))
            else:
                u.questions.append(Question("patch_release", "P01 for which release?",
                                            _chips_patch(kb, extra) + ["None"]))
    u.variants = variants

    # --- pool: vocabulary, then learned synonyms, then node names (exact or fuzzy)
    pool_words = {w: p for p, ws in kb.vocab["pool"].items() for w in ws}
    if store:
        pool_words.update(store.learned("pool", kb.defaults["learning"]["promote_after"]))
    m = _phrase_regex(pool_words).search(t)
    if m:
        take(m)
        u.pool = pool_words[m.group(1)]

    agents = kb.all_agents()
    node_pools = []
    for m in re.finditer(r"[a-z][a-z0-9]{3,}", t):
        if consumed[m.start()]:
            continue
        w = m.group(0)
        if w in agents:
            node_pools.append(agents[w]); take(m)
            continue
        best = difflib.get_close_matches(w, agents, n=1, cutoff=kb.defaults["learning"]["fuzzy_threshold"])
        if best:
            node_pools.append(agents[best[0]]); take(m)
            u.confirmations.append(f'"{w}" -> {best[0]} (did you mean?)')
    if node_pools and not u.pool:
        u.pool = max(set(node_pools), key=node_pools.count)
    elif node_pools and u.pool and set(node_pools) != {u.pool}:
        u.notes.append(f"Nodes belong to {sorted(set(node_pools))}, pool words say {u.pool}; using {u.pool}.")

    # --- tests
    test_words = {w: k for k, ws in kb.vocab["tests"].items() for w in ws}
    m = _phrase_regex(test_words).search(t)
    if m:
        take(m)
        u.tests = test_words[m.group(1)]

    # --- what is left = words the KB does not know (learning candidates)
    left = "".join(c if not consumed[i] else " " for i, c in enumerate(t))
    u.unknown_words = [w for w in re.findall(r"[a-z][a-z0-9]+", left) if w not in STOP and not re.fullmatch(r"\d+", w)]

    # --- answers for gaps, then questions for what is still missing (asked together, once)
    if not u.pool and answers.get("pool"):
        u.pool = answers["pool"]
        if store:
            for w in _phrases(u.unknown_words):
                store.observe_synonym(w, "pool", u.pool)
    if not u.variants and answers.get("release"):
        u.variants = [(r, False) for r in answers["release"].split("+")]
    if not u.variants:
        u.questions.insert(0, Question("release", "Which release?", list(kb.releases) + ["All releases"]))
    if not u.pool:
        u.questions.append(Question("pool", "Which nodes?",
                                    [f"{p} ({len(d['agents'])} nodes)" for p, d in kb.pools["pools"].items()]))
    if u.pool and not u.tests:
        u.tests = kb.pools["pools"][u.pool]["default_tests"]
    return u


def _phrases(words):
    """Unknown words as learnable phrases: the whole run plus each 2-word pair."""
    out = []
    if words:
        out.append(" ".join(words))
    out += [" ".join(words[i:i + 2]) for i in range(len(words) - 1)]
    return list(dict.fromkeys(out))


def _chips_patch(kb, releases):
    return [r for r in releases]


# ----------------------------------------------------------------------------------------------------------------
# 3 Assemble
# ----------------------------------------------------------------------------------------------------------------
@dataclass
class PipelinePlan:
    tag: str
    release: str
    pool: str
    patch: bool
    tests: str
    trigger_path: str
    trigger_filter: str
    param_file: str
    refs: list[tuple[str, str | None]]           # (template, run_when)
    xml: str = ""
    summary: str = ""


def assemble(u: Understanding, kb: KB, params_dir: str | None) -> list[PipelinePlan]:
    plans = []
    pool = kb.pools["pools"][u.pool]
    for release, patch in u.variants:
        tag = f"{release}{'P01' if patch else ''}-{pool['pipeline_suffix']}"
        refs = []
        for stage in kb.blocks["stage_order"]:
            if stage == "tests":
                tmpl = kb.blocks["tests"][u.tests]["template"]
                if tmpl:
                    refs.append((tmpl, None))
                continue
            if stage == "patch" and not patch:
                continue
            b = kb.blocks["blocks"][stage]
            refs.append((b["template"].format(pool=u.pool), b.get("run_when")))
        p = PipelinePlan(
            tag=tag, release=release, pool=u.pool, patch=patch, tests=u.tests,
            trigger_path=f"{kb.rel['trigger_root']}\\{release}\\",
            trigger_filter=f"{pool['trigger_file']}{'P01' if patch else ''}.txt",
            param_file=f"{kb.rel['param_root']}\\{release}\\{release}-pipeline-config.json",   # path on JVGR22
            refs=refs)
        p.xml = _watchitem_xml(p, kb)
        p.summary = _summary(p, kb)
        plans.append(p)
    return plans


def _attr(v: str) -> str:
    return v.replace("&", "&amp;").replace('"', "&quot;").replace("<", "&lt;").replace(">", "&gt;") \
            .replace("&amp;#xA;", "&#xA;")


def _mail_body(p: PipelinePlan, kb: KB) -> str:
    pool = kb.pools["pools"][p.pool]
    prefix = kb.releases[p.release]["display"] if pool["mail_prefix"] == "release_display" else "[_ReleaseName]"
    parts = [f"{prefix}: {pool['mail_pool_text']} reverted, build [_BuildNumber] installed"]
    if p.patch:
        parts.append("patch [_PatchBuilds] installed")
    tt = kb.blocks["tests"][p.tests].get("mail_text")
    if tt:
        parts.append(tt)
    return ", ".join(parts) + "." + kb.defaults["mail"]["tail"]


def _watchitem_xml(p: PipelinePlan, kb: KB) -> str:
    d, w = kb.defaults["mail"], kb.defaults["watchitem"]
    patch_attr = ' PatchEnabled="true"' if p.patch else ""
    refs = "\n".join(
        f'          <Ref TemplateID="{t}"' + (f' RunWhen="{rw}"' if rw else "") + " />" for t, rw in p.refs)
    title = d["title"].format(tag=p.tag)
    return (
        f'  <WatchItem Path="{p.trigger_path}" Filter="{p.trigger_filter}" Tag="{p.tag}" '
        f'BuildNumberField="{w["build_number_field"]}" DropLocationField="{w["drop_location_field"]}" '
        f'BuildBasePath="{kb.releases[p.release]["build_share"]}"{patch_attr}>\n'
        f'    <Event Type="{w["event"]}" ExecutionType="Sequential">\n'
        f'      <Initialize Tag="Initialize {p.tag}" ParameterFile="{p.param_file}" '
        f'Profile="{kb.pools["pools"][p.pool]["profile"]}" />\n'
        f'      <ActionGroup Tag="{p.tag}" ExecutionType="Sequential" FailAndContinue="true">\n'
        f'        <ActionGroup Tag="Run stages (stop on first failure)" ExecutionType="Sequential">\n'
        f'{refs}\n'
        f'        </ActionGroup>\n'
        f'        <Action Type="SendMail" Order="z" Tag="Sending Email" From="{d["from"]}" To="{d["to"]}" '
        f'Title="{_attr(title)}" Body="{_attr(_mail_body(p, kb))}" />\n'
        f'      </ActionGroup>\n'
        f'    </Event>\n'
        f'  </WatchItem>')


def _summary(p: PipelinePlan, kb: KB) -> str:
    names = {"Revert": "Revert", "Prep": "Prepare", "Install": "Install", "InstallPatch": "Patch (each patch)",
             "SmokeSanity": "Smoke Set1-Set3", "WarmTests": "RDI + WARM tests"}
    steps = []
    for t, _ in p.refs:
        key = next((k for k in ("InstallPatch", "Install", "Revert", "Prep") if t.startswith(k)), t)
        steps.append(names.get(key, t))
    agents = ", ".join(kb.pools["pools"][p.pool]["agents"])
    return (f"{p.tag}: {' -> '.join(steps)} on {p.pool} ({agents}); mail [_EmailCheck]. "
            f"Trigger: drop {p.trigger_filter} in {p.trigger_path}")


# ----------------------------------------------------------------------------------------------------------------
# 4 Validate (same rules as Validate All; the C# port calls the real validator)
# ----------------------------------------------------------------------------------------------------------------
@dataclass
class Problem:
    level: str      # FAIL | WARN
    rule: str
    pipeline: str
    text: str


def _load_param(path):
    if not os.path.exists(path):
        return None
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def validate(plans: list[PipelinePlan], kb: KB, params_dir: str | None, watchlist: str | None) -> list[Problem]:
    probs: list[Problem] = []
    lib = set(kb.blocks["library"])
    existing_tags, existing_triggers = set(), set()
    if watchlist and os.path.exists(watchlist):
        root = ET.parse(watchlist).getroot()
        for wi in root.iter("WatchItem"):
            existing_tags.add(wi.get("Tag"))
            existing_triggers.add((wi.get("Path", "").lower(), wi.get("Filter", "").lower()))
    seen = set()
    for p in plans:
        if p.patch and not kb.releases[p.release]["patch"]:
            probs.append(Problem("FAIL", "RELEASE_PATCH_SUPPORTED", p.tag,
                                 f"{p.release} has no patch support - drop 'patch' or pick another release"))
            continue                                   # one clear reason, not a cascade
        if len(p.tag) > 36 or p.tag in seen:
            probs.append(Problem("FAIL", "TAG_UNIQUE", p.tag, "Tag too long or duplicated in this proposal"))
        seen.add(p.tag)
        if p.tag in existing_tags:
            probs.append(Problem("WARN", "TAG_UNIQUE", p.tag, "Already in the WatchList - will be skipped"))
        elif (p.trigger_path.lower(), p.trigger_filter.lower()) in existing_triggers:
            probs.append(Problem("FAIL", "TAG_UNIQUE", p.tag, f"Trigger {p.trigger_filter} already used"))
        for t, _ in p.refs:
            if t not in lib:
                probs.append(Problem("FAIL", "TEMPLATE_EXISTS", p.tag, f"Template {t} not in Library"))

        if params_dir is None:
            continue
        cfg = _load_param(kb.param_file(p.release, params_dir))
        if cfg is None:
            probs.append(Problem("FAIL", "PARAM_FILE_EXISTS", p.tag, f"{p.release}-pipeline-config.json not found"))
            continue
        profile = cfg.get("Profiles", {}).get(kb.pools["pools"][p.pool]["profile"])
        if profile is None:
            probs.append(Problem("FAIL", "PARAM_FILE_EXISTS", p.tag, f"Profile {p.pool} missing in {p.release} file"))
            continue
        entry = cfg.get("Pipelines", {}).get(p.tag, {})
        scope = {**cfg.get("Global", {}), **profile, **entry}

        needs = []
        for stage, b in kb.blocks["blocks"].items():
            if stage == "patch" and not p.patch:
                continue
            needs += b["needs"]
        needs += kb.blocks["tests"][p.tests].get("needs", [])
        for tok in dict.fromkeys(needs):
            val = scope.get(tok, "")
            if tok == "_PatchBuilds":
                if not val:
                    probs.append(Problem("FAIL", "PATCH_BUILD_SET", p.tag,
                                         "No patch build set - use Browse Patch, or disable until a patch exists"))
                continue
            if not val:
                probs.append(Problem("FAIL", "TOKEN_RESOLVES", p.tag,
                                     f"[{tok}] unresolved - add it to Global in {p.release}-pipeline-config.json"))
            elif re.fullmatch(r"\s*<.*>\s*", str(val)):
                probs.append(Problem("FAIL", "NO_PLACEHOLDER", p.tag, f"[{tok}] is a placeholder: {val}"))
    return probs


# ----------------------------------------------------------------------------------------------------------------
# 5 Apply (one change set: WatchList + parameter-file entries, with backups). FAIL blocks apply.
# ----------------------------------------------------------------------------------------------------------------
def apply(plans, kb, params_dir, watchlist, problems, force=False):
    fails = [x for x in problems if x.level == "FAIL"]
    if fails and not force:
        return f"Not applied: {len(fails)} FAIL problem(s). Fix them or use --force to save as disabled drafts."
    stamp = dt.datetime.now().strftime("%Y%m%d_%H%M%S")
    done = []
    # WatchList
    with open(watchlist, encoding="utf-8-sig") as f:
        xml = f.read()
    existing = set(re.findall(r'<WatchItem\b[^>]*\bTag="([^"]*)"', xml))
    new_items = [p.xml for p in plans if p.tag not in existing]
    if new_items:
        shutil.copy(watchlist, f"{watchlist}.bak-{stamp}")
        anchor = xml.find("  <Templates") if "<Templates" in xml else xml.rfind("</WatchList>")
        xml = xml[:anchor] + "\n".join(new_items) + "\n" + xml[anchor:]
        with open(watchlist, "w", encoding="utf-8") as f:
            f.write(xml)
        done.append(f"WatchList: +{len(new_items)} pipeline(s)")
    # Parameter files: add the pipeline entry only (text insert keeps every other line, incl. passwords, as is)
    for p in plans:
        path = kb.param_file(p.release, params_dir)
        cfg = _load_param(path)
        if cfg is None or p.tag in cfg.get("Pipelines", {}):
            continue
        with open(path, encoding="utf-8-sig") as f:
            text = f.read()
        body = '{\n      "_PatchBuilds": "",\n      "_PatchDropLocation": ""\n    }' if p.patch else "{}"
        m = re.search(r'"Pipelines"\s*:\s*\{', text)
        if not m:
            continue
        empty = re.match(r"\s*\}", text[m.end():]) is not None
        insert = f'\n    "{p.tag}": {body}' + ("" if empty else ",")
        new = text[:m.end()] + insert + text[m.end():]
        json.loads(new)                                   # must still parse, else nothing is written
        shutil.copy(path, f"{path}.bak-{stamp}")
        with open(path, "w", encoding="utf-8") as f:
            f.write(new)
        done.append(f"{os.path.basename(path)}: + entry {p.tag}")
    return "Applied: " + "; ".join(done) if done else "Nothing new to apply (all pipelines already exist)."


# ----------------------------------------------------------------------------------------------------------------
# Orchestration
# ----------------------------------------------------------------------------------------------------------------
def run(request, kb, *, params_dir=None, watchlist=None, answers=None, store=None, do_apply=False, force=False):
    answers = answers or {}
    if store and re.search(r"\b(same as last time|again|like last time)\b", request.lower()):
        last = store.last_accepted()
        if last:
            request = last["request"] + " " + request
    u = understand(request, kb, store, answers)
    result = {"request": request, "questions": [asdict(q) for q in u.questions],
              "confirmations": u.confirmations, "notes": u.notes, "pipelines": [], "problems": [], "applied": None}
    if u.questions:
        return result, []
    plans = assemble(u, kb, params_dir)
    probs = validate(plans, kb, params_dir, watchlist)
    result["pipelines"] = [{"tag": p.tag, "summary": p.summary, "xml": p.xml} for p in plans]
    result["problems"] = [asdict(x) for x in probs]
    if do_apply and watchlist:
        result["applied"] = apply(plans, kb, params_dir, watchlist, probs, force)
    if store:
        store.record(request, {"request": request, "pool": u.pool, "tests": u.tests, "variants": u.variants},
                     [p.tag for p in plans], accepted=bool(result["applied"] and result["applied"].startswith("Applied")),
                     problems=sum(1 for x in probs if x.level == "FAIL"))
    return result, plans


def _print(result, words_typed):
    if result["questions"]:
        print("I need one answer:")
        for q in result["questions"]:
            print(f"  [{q['id']}] {q['text']}  ->  " + " | ".join(q["chips"]))
        print('Re-run with --answer id=value (e.g. --answer patch_release=SP2023R2SP2)')
        return
    for c in result["confirmations"]:
        print("Check:", c)
    for n in result["notes"]:
        print("Note:", n)
    print(f"\nProposal - {len(result['pipelines'])} pipeline(s):")
    for p in result["pipelines"]:
        print("  -", p["summary"])
    if result["problems"]:
        print("\nProblems (found before saving):")
        for x in result["problems"]:
            print(f"  {x['level']:4} {x['pipeline']}: {x['text']}  [{x['rule']}]")
    else:
        print("\nProblems: none")
    lines = sum(p["xml"].count("\n") + 1 for p in result["pipelines"])
    print(f"\nEffort: you typed {words_typed} words; the assistant wrote {lines} XML lines, "
          f"{len(result['pipelines'])} parameter entries and ran 7 checks.")
    if result["applied"]:
        print(result["applied"])


def main(argv=None):
    ap = argparse.ArgumentParser(description="Pipeline Assistant (reference engine)")
    ap.add_argument("request")
    ap.add_argument("--kb", default=DEFAULT_KB)
    ap.add_argument("--params", help="Parameters folder (contains <Release>\\<Release>-pipeline-config.json)")
    ap.add_argument("--watchlist", help="WatchList.xml to check against / apply to")
    ap.add_argument("--answer", action="append", default=[], help="id=value for a question")
    ap.add_argument("--apply", action="store_true")
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--learn-db", default=os.path.join(HERE, "pipeline-assistant.db"))
    ap.add_argument("--xml", action="store_true", help="print the generated XML")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args(argv)
    kb = KB(a.kb)
    store = LearnStore(a.learn_db)
    answers = dict(x.split("=", 1) for x in a.answer)
    result, _ = run(a.request, kb, params_dir=a.params, watchlist=a.watchlist, answers=answers, store=store,
                    do_apply=a.apply, force=a.force)
    if a.json:
        print(json.dumps(result, indent=2))
    else:
        _print(result, len(a.request.split()))
        if a.xml:
            print("\n".join(p["xml"] for p in result["pipelines"]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
