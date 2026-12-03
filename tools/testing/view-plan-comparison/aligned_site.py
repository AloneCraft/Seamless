"""Combine the observed vDMPrep join tree with its single proved integer primary-key seek."""
import argparse
import json
from pathlib import Path


def make(graphs, sites):
    db = "AdventureWorksDW2016"
    view = db + ".dbo.vDMPrep"
    graph, = (g for g in graphs if g["database"] == db)
    loop, = (s for s in graph["stages"] if s["sql"] == "Nested Loops")
    left, left_key, right, right_key = loop["key"]
    if loop["probe"] != [left] or loop["build"] != [right]:
        raise ValueError("A single base table must feed each side of the lookup")
    definition = sites[view]
    site, = (s for s in definition["sites"] if s["table"] == "dbo." + right
             and s["key"] == right_key and s["sqlPointCandidate"])
    if graph["expected"] != definition["expected"]:
        raise ValueError("Physical graph and catalog describe different views")
    probe = f"l=>(int?)(l.{left_key})"
    build = f"r=>(int?)(r.{right_key})"
    syntax = f".JoinPairs(q.Database.dbo.{right},{probe},{build})"
    if graph["replacement"].count("q.Database.dbo." + left + syntax) != 1:
        raise ValueError("The lookup does not consume the expected outer input")
    return {view: dict(definition, verifiedGraph=graph["replacement"], leading="dbo." + left,
                       sites=[dict(site, syntax=syntax, probe=probe, build=build)],
                       sqlPlanSha256=graph["sqlPlanSha256"])}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for name in ("graphs", "sites", "output"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    data = make(json.loads(args.graphs.read_text(encoding="utf-8")),
                json.loads(args.sites.read_text(encoding="utf-8")))
    args.output.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
