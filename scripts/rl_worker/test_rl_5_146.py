import sys
import os

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import train_from_traces as t


def main():
    # 1. classify_ironclad_sub_archetype covers all 4 sub-archetypes
    assert t.classify_ironclad_sub_archetype("CORRUPTION") == "EXHAUST"
    assert t.classify_ironclad_sub_archetype("FEEL_NO_PAIN") == "EXHAUST"
    assert t.classify_ironclad_sub_archetype("DRUM_OF_BATTLE") == "EXHAUST"
    assert t.classify_ironclad_sub_archetype("INFLAME") == "STRENGTH"
    assert t.classify_ironclad_sub_archetype("CONFLAGRATION") == "STRENGTH"
    assert t.classify_ironclad_sub_archetype("BODY_SLAM") == "BLOCK_BODYSLAM"
    assert t.classify_ironclad_sub_archetype("BARRICADE") == "BLOCK_BODYSLAM"
    assert t.classify_ironclad_sub_archetype("RUPTURE") == "SELF_DMG_VULN"
    assert t.classify_ironclad_sub_archetype("DISMANTLE") == "SELF_DMG_VULN"
    assert t.classify_ironclad_sub_archetype("STRIKE_IRONCLAD") is None

    # 2. dominant_tag_from_deck classifies IRONCLAD decks accurately
    assert t.dominant_tag_from_deck(["CORRUPTION", "FEEL_NO_PAIN", "BURNING_PACT"], "IRONCLAD") == "EXHAUST"
    assert t.dominant_tag_from_deck(["INFLAME", "SWORD_BOOMERANG", "CONFLAGRATION"], "IRONCLAD") == "STRENGTH"
    assert t.dominant_tag_from_deck(["BARRICADE", "BODY_SLAM", "IMPERVIOUS"], "IRONCLAD") == "BLOCK_BODYSLAM"
    assert t.dominant_tag_from_deck(["RUPTURE", "BLOODLETTING", "BASH"], "IRONCLAD") == "SELF_DMG_VULN"
    assert t.dominant_tag_from_deck(["STRIKE_IRONCLAD", "DEFEND_IRONCLAD"], "IRONCLAD") == "BALANCED"

    # 3. update_archetype_ema updates IRONCLAD:{ARCH} cleanly
    arch_table = {}
    t.update_archetype_ema(arch_table, "IRONCLAD:EXHAUST", 0.6, True, 4)
    assert "IRONCLAD:EXHAUST" in arch_table
    assert arch_table["IRONCLAD:EXHAUST"]["count"] == 1
    assert arch_table["IRONCLAD:EXHAUST"]["wins"] == 1
    assert arch_table["IRONCLAD:EXHAUST"]["bonus_score"] > 0.0

    print("PASS test_rl_5_146: all Ironclad RL archetype checks succeeded")


if __name__ == "__main__":
    main()
