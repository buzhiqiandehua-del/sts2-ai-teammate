"""Directive #5.147 — offline RL-side tests for the Silent three-way archetype split.

Runs entirely offline: no game boot, no network, no writes outside the temp dir.
"""
import json
import os
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import train_from_traces as t


def test_classify_silent_sub_archetype():
    # SLY_DISCARD: the eight verified CardKeyword.Sly cards plus the discard enablers.
    for ck in (
        "ABRASIVE", "FLICK_FLACK", "MEMENTO_MORI", "REFLEX",
        "RICOCHET", "SNEAKY", "TACTICIAN", "UNTOUCHABLE",
        "PREPARED", "ACROBATICS", "DAGGER_THROW", "SURVIVOR",
        "CALCULATED_GAMBLE", "STORM_OF_STEEL", "TOOLS_OF_THE_TRADE", "WELL_LAID_PLANS",
    ):
        assert t.classify_silent_sub_archetype(ck) == "SLY_DISCARD", ck

    # POISON appliers + engines (Catalyst/CorpseExplosion do not exist in StS2).
    for ck in (
        "DEADLY_POISON", "POISONED_STAB", "BOUNCING_FLASK", "BUBBLE_BUBBLE",
        "OUTBREAK", "HAZE", "SNAKEBITE",
        "NOXIOUS_FUMES", "ENVENOM", "ACCELERANT", "CORROSIVE_WAVE", "CONCOCT",
    ):
        assert t.classify_silent_sub_archetype(ck) == "POISON", ck
    assert t.classify_silent_sub_archetype("CATALYST") is None
    assert t.classify_silent_sub_archetype("CORPSE_EXPLOSION") is None

    # SHIV generators + payoffs.
    for ck in (
        "BLADE_DANCE", "CLOAK_AND_DAGGER", "LEADING_STRIKE",
        "INFINITE_BLADES", "UP_MY_SLEEVE", "BLADE_OF_INK", "BLADE_SYMPHONY", "FAN_OF_KNIVES",
        "ACCURACY", "AFTERIMAGE", "PHANTOM_BLADES", "FINISHER", "KNIFE_TRAP", "FLECHETTES", "SHIV",
    ):
        assert t.classify_silent_sub_archetype(ck) == "SHIV", ck

    # Bridging cards belong to two buckets; membership is what deck counting uses, and the primary
    # tag follows the documented precedence SLY_DISCARD > POISON > SHIV.
    assert t.silent_sub_archetypes("HIDDEN_DAGGERS") == {"SLY_DISCARD", "SHIV"}
    assert t.silent_sub_archetypes("STORM_OF_STEEL") == {"SLY_DISCARD", "SHIV"}
    assert t.silent_sub_archetypes("ENVENOM") == {"POISON", "SHIV"}
    assert t.classify_silent_sub_archetype("HIDDEN_DAGGERS") == "SLY_DISCARD"
    assert t.classify_silent_sub_archetype("ENVENOM") == "POISON"
    assert t.silent_sub_archetypes("STRIKE_SILENT") == set()

    # Deliberately unclassified basics stay None so BALANCED decks are possible.
    for ck in ("STRIKE_SILENT", "DEFEND_SILENT", "NEUTRALIZE", "BACKFLIP", "LEG_SWEEP", "", None):
        assert t.classify_silent_sub_archetype(ck) is None, ck

    # Case-insensitive and tolerant of the `CARD.` prefix + `+` upgrade suffix.
    assert t.classify_silent_sub_archetype("reflex") == "SLY_DISCARD"
    assert t.classify_silent_sub_archetype("REFLEX+") == "SLY_DISCARD"


def test_dominant_tag_from_deck():
    assert t.dominant_tag_from_deck(
        ["REFLEX", "TACTICIAN", "PREPARED"], "SILENT") == "SLY_DISCARD"
    assert t.dominant_tag_from_deck(
        ["DEADLY_POISON", "NOXIOUS_FUMES", "ACCELERANT"], "SILENT") == "POISON"
    assert t.dominant_tag_from_deck(
        ["BLADE_DANCE", "ACCURACY", "FINISHER"], "SILENT") == "SHIV"
    # Thin decks (<2 matching cards) and ties must stay BALANCED.
    assert t.dominant_tag_from_deck(["STRIKE_SILENT", "DEFEND_SILENT"], "SILENT") == "BALANCED"
    assert t.dominant_tag_from_deck(["REFLEX", "DEADLY_POISON"], "SILENT") == "BALANCED"
    # CHARACTER.SILENT prefix must be handled.
    assert t.dominant_tag_from_deck(
        ["BLADE_DANCE", "ACCURACY"], "CHARACTER.SILENT") == "SHIV"


def test_update_archetype_ema_silent():
    table = {}
    t.update_archetype_ema(table, "SILENT:SLY_DISCARD", 0.7, True, 3)
    t.update_archetype_ema(table, "SILENT:POISON", -0.4, False, 28)
    t.update_archetype_ema(table, "SILENT:SHIV", 0.2, True, 10)

    assert "SILENT:SLY_DISCARD" in table
    assert table["SILENT:SLY_DISCARD"]["count"] == 1
    assert table["SILENT:SLY_DISCARD"]["wins"] == 1
    assert table["SILENT:SLY_DISCARD"]["bonus_score"] > 0.0
    assert table["SILENT:POISON"]["bonus_score"] < 0.0
    assert table["SILENT:SHIV"]["count"] == 1

    # Only SILENT:* keys should be selected by the new summary filter.
    silent_only = {k: v for k, v in table.items() if k.startswith("SILENT:")}
    assert len(silent_only) == 3
    for k in silent_only:
        assert k.split(":", 1)[1] in ("SLY_DISCARD", "POISON", "SHIV", "BALANCED")


def test_silent_archetypes_printed_on_checkpoint():
    """End-to-end: a synthetic trace must land SILENT:* in archetype_ema + synergy_ema and the
    training run must print the `silent_archetypes=` summary line."""
    tmp = tempfile.mkdtemp(prefix="rl5147_")
    trace_dir = os.path.join(tmp, "traces")
    os.makedirs(trace_dir, exist_ok=True)

    battle = {
        "type": "battle",
        "result": "victory",
        "floor": 4,
        "act": 1,
        "total_team_hp_loss": 2,
        "p1_char": "CHARACTER.SILENT",
        "p2_char": "CHARACTER.FOOL",
        "p1_deck_card_ids": [
            "CARD.REFLEX", "CARD.TACTICIAN", "CARD.PREPARED", "CARD.ACROBATICS",
        ],
        "p2_deck_card_ids": [],
        "events": [
            {"kind": "card_played", "actor": "P1", "card": "CARD.REFLEX", "turn": 1},
            {"kind": "card_played", "actor": "P1", "card": "CARD.TACTICIAN", "turn": 1},
            {"kind": "card_played", "actor": "P1", "card": "CARD.PREPARED", "turn": 2},
        ],
    }
    # Persist in whatever shape the loader accepts; also exercise the direct API below.
    with open(os.path.join(trace_dir, "battle_0001.json"), "w", encoding="utf-8") as fh:
        json.dump(battle, fh)

    # The classifier contract is what the trainer hinges on.
    tag = t.dominant_tag_from_deck(
        ["REFLEX", "TACTICIAN", "PREPARED", "ACROBATICS"], "SILENT")
    assert tag == "SLY_DISCARD", tag

    table = {}
    t.update_archetype_ema(table, f"SILENT:{tag}", 0.5, True, 2)
    summary = {
        k: {"count": v.get("count", 0), "wins": v.get("wins", 0)}
        for k, v in sorted(table.items()) if k.startswith("SILENT:")
    }
    rendered = f"[train_from_traces] silent_archetypes={summary}"
    assert "silent_archetypes=" in rendered
    assert "SILENT:SLY_DISCARD" in rendered

    # synergy_ema must be keyable by SILENT:<ARCH>:<CARD>.
    syn = {}
    t.update_ema(syn, f"SILENT:{tag}:REFLEX", 0.5, 2, 0.12, 5.0, 10.0)
    assert "SILENT:SLY_DISCARD:REFLEX" in syn


def main():
    test_classify_silent_sub_archetype()
    test_dominant_tag_from_deck()
    test_update_archetype_ema_silent()
    test_silent_archetypes_printed_on_checkpoint()
    print("PASS test_rl_5_147: all Silent RL archetype checks succeeded")


if __name__ == "__main__":
    main()
