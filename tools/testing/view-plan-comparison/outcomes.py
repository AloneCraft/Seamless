"""Count only verified comparisons, once per view even if it has multiple experiments."""
from statistics import median


def improvement(differences):
    # Preserve reversal and guard against a result confined to one execution order.
    return len(differences) >= 6 and all(median(differences[p::2]) < 0 for p in (0, 1))


def summarize(rows, paired, graphs, sales, sites, fiscal_runs):
    pinned = set()
    faster = set()
    matched = set()
    different_faster = set()
    partial_counts = set()
    seek_views = set()
    seek_faster = set()
    observed_choice = set()
    remaining_mismatch = set()

    def check_direct(key, block):
        if not block or not all(block["fullMultiset"].get(arm) for arm in ("current", "fixed")):
            return
        pinned.add(key)
        if improvement(block["paired"]["fixed"]["differencesMs"]):
            faster.add(key)

    key = "AdventureWorksDW2016.dbo.vAssocSeqLineItems"
    validation = paired.get("validation", {})
    check_direct(key, paired.get("paired"))
    check_direct(key, validation)
    if validation.get("fullMultiset", {}).get("measured") and validation.get("selection", {}).get("measured") == "early":
        matched.add(key)
    for db, attempts in fiscal_runs.items():
        key=db+".dbo.vAssocSeqLineItems"
        check_direct(key,attempts.get("training"))
        validation=attempts.get("validation",{})
        check_direct(key,validation)
        if validation.get("fullMultiset",{}).get("measured") and validation.get("selection",{}).get("measured")=="early":
            matched.add(key)
    for db, graph in graphs.items():
        check_direct(db + ".dbo.vDMPrep", graph)
    if sales and all(sales["fullValues"].get(arm) for arm in ("current", "fixed")):
        key = "AdventureWorks2017.Sales.vSalesPerson"
        pinned.add(key)
        if improvement(sales["paired"]["fixed vs current"]["ms"]):
            faster.add(key)
    for key, site in sites.items():
        checks = site["checks"]
        if not checks.get("direct", {}).get("Equal") or not checks.get("measured", {}).get("Equal"):
            continue
        result = site["summary"].get("fixed", {}).get("direct", {})
        if "pairedMs" not in result or not site["decisions"].get("fixed.direct"):
            continue
        pinned.add(key)
        partial_counts.add(key)
        if any(decision["Route"]=="point" for decision in site["decisions"]["fixed.direct"].values()):
            seek_views.add(key)
            if improvement(result["pairedMs"]):
                seek_faster.add(key)
        for mismatch in site["mismatches"]:
            actual=mismatch["actualCountChoice"]
            if actual:
                if actual==mismatch["direct"]:
                    observed_choice.add(key)
                else:
                    remaining_mismatch.add(key)
        if improvement(result["pairedMs"]):
            faster.add(key)
        if site["measuredChoseFixedSites"] is True:
            matched.add(key)
        elif site["measuredChoseFixedSites"] is False:
            block = site["samples"]["validation"]
            if set(block["direct"]) == set(block["measured"]) == set(range(9)):
                if improvement([block["measured"][i] - block["direct"][i] for i in range(1, 9)]):
                    different_faster.add(key)
    roster = {r["database"] + "." + r["view"] for r in rows}
    groups = {
        "verifiedDirectAtLeastOneOperator": pinned,
        "verifiedDirectFasterInBothOrders": faster,
        "measuredSelectedDirectAtTestedOperators": matched,
        "differentMeasuredRouteFasterThanDirect": different_faster,
        "runtimeIntegerSitesVerified": partial_counts,
        "testedAtLeastOneEquivalentSqlKeySeek": seek_views,
        "equivalentSqlSeekArmFasterInBothOrders": seek_faster,
        "actualProbeCountRecoveredAtLeastOneRequestedChoice": observed_choice,
        "actualProbeCountStillMissedAtLeastOneRequestedChoice": remaining_mismatch,
        "withoutVerifiedDirectArm": roster - pinned,
    }
    return {name: {"count": len(items), "views": sorted(items)} for name, items in groups.items()}
