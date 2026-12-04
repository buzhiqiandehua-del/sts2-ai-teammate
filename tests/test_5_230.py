#!/usr/bin/env python3
"""Directive #5.230 unit tests: shop-native-rl & P1 shop unsafe-shop-relic filter."""

import os

REPO_ROOT = r"F:\dev\AiTeammate"


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_blacklist_and_shop_paths():
    flow_txt = open(os.path.join(REPO_ROOT, "src", "FlowAndRoomPatches.cs"), "r", encoding="utf-8").read()
    for tok in (
        "ORRERY", "CAULDRON", "DOLLYS_MIRROR", "BOTTLED_", "CALLING_BELL",
        "CURSED_PEARL", "MASSIVE_SCROLL", "PANDORAS_BOX", "ASTROLABE", "EMPTY_CAGE",
    ):
        assert_true(f'"{tok}"' in flow_txt, f"IsShopRelicSafeForBackgroundPurchase missing {tok}")

    # Verify ExecuteP2NativeShopLoop (called by shop-native-rl) filters unsafe relics
    idx_native = flow_txt.find("ExecuteP2NativeShopLoop(")
    assert_true(idx_native >= 0, "ExecuteP2NativeShopLoop not found")
    native_slice = flow_txt[idx_native:idx_native + 6000]
    assert_true("IsShopRelicSafeForBackgroundPurchase(model)" in native_slice,
                "ExecuteP2NativeShopLoop missing IsShopRelicSafeForBackgroundPurchase(model)")
    assert_true("unsafe-shop-relic" in native_slice,
                "ExecuteP2NativeShopLoop missing unsafe-shop-relic log")

    # Verify fallback shop path also filters unsafe relics
    idx_fb = flow_txt.find("shop-core-fallback")
    assert_true(idx_fb >= 0, "shop-core-fallback not found")
    fb_slice = flow_txt[idx_fb:idx_fb + 4000]
    assert_true("IsShopRelicSafeForBackgroundPurchase" in fb_slice,
                "shop-core-fallback missing IsShopRelicSafeForBackgroundPurchase")

    # Verify LocalDuoHost P1 shop scan also filters unsafe relics
    ld_txt = open(os.path.join(REPO_ROOT, "src", "LocalDuoHost.cs"), "r", encoding="utf-8").read()
    idx_p1 = ld_txt.find("Check RelicEntries")
    assert_true(idx_p1 >= 0, "LocalDuoHost Check RelicEntries not found")
    p1_slice = ld_txt[idx_p1:idx_p1 + 1500]
    assert_true("FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(rm)" in p1_slice,
                "LocalDuoHost P1 shop missing IsShopRelicSafeForBackgroundPurchase(rm)")
    print("[PASS] All shop relic purchase paths & blacklist tokens verified")


if __name__ == "__main__":
    test_blacklist_and_shop_paths()
    print("[ALL PASS] test_5_230.py")
