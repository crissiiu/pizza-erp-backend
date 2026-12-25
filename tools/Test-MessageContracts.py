"""Conservative backward-compatibility gate; uses a trusted Git base, not an editable snapshot."""
import argparse
import copy
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
META = {"title", "description", "examples", "$comment"}

def compatible(old, new, path="$"):
    if not isinstance(old, dict) or not isinstance(new, dict):
        if old != new:
            raise ValueError(f"{path}: changing an existing validation rule requires a new schema version")
        return
    if set(new.get("required", [])) - set(old.get("required", [])):
        raise ValueError(f"{path}: newly required properties break old producers")
    for key, value in old.items():
        if key in META or key == "required":
            continue
        if key not in new:
            raise ValueError(f"{path}.{key}: removal requires a new schema version")
        if key == "properties":
            for prop, definition in value.items():
                if prop not in new[key]:
                    raise ValueError(f"{path}.{prop}: property removed")
                compatible(definition, new[key][prop], f"{path}.{prop}")
        else:
            compatible(value, new[key], f"{path}.{key}")
    for key in set(new) - set(old) - META - {"properties", "required"}:
        raise ValueError(f"{path}.{key}: new validation keyword requires review/new schema version")

def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True)

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-ref", default="main")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        original = {"type":"object", "required":["id"], "properties":{"id":{"type":"string"}}}
        additive = copy.deepcopy(original); additive["properties"]["note"] = {"type":"string"}
        compatible(original, additive)
        cases = []
        required = copy.deepcopy(additive); required["required"].append("note"); cases.append(required)
        changed = copy.deepcopy(original); changed["properties"]["id"]["type"] = "integer"; cases.append(changed)
        removed = copy.deepcopy(original); del removed["properties"]["id"]; cases.append(removed)
        tightened = copy.deepcopy(original); tightened["properties"]["id"]["minLength"] = 1; cases.append(tightened)
        for case in cases:
            try: compatible(original, case)
            except ValueError: pass
            else: raise AssertionError("Breaking fixture passed")
        print("Compatibility gate: additive fixture accepted, 4 breaking fixtures rejected")
    git("rev-parse", "--verify", args.base_ref + "^{commit}")
    files = git("ls-tree", "-r", "--name-only", args.base_ref, "contracts/events").splitlines()
    if not files:
        raise ValueError("Trusted base has no event contracts; refuse empty comparison")
    for name in files:
        if name.endswith(".schema.json"):
            compatible(json.loads(git("show", f"{args.base_ref}:{name}")), json.loads((ROOT / name).read_text(encoding="utf-8-sig")), name)
    for schema in (ROOT / "contracts/events").glob("*.schema.json"):
        document = json.loads(schema.read_text(encoding="utf-8-sig"))
        if document.get("$schema") != "https://json-schema.org/draft/2020-12/schema" or not document.get("$id"):
            raise ValueError(f"{schema}: missing schema dialect or id")
    print(f"Contracts compatible with {args.base_ref}; complex/oneOf rule changes require a new version")

if __name__ == "__main__":
    main()
