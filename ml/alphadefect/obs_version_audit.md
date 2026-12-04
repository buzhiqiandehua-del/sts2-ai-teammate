# AlphaDefect Macro Observation Audit (`v19`–`v28`, `v0.111.0`–`v0.114.0`) & Godot `.NET 9` ONNX Runtime Integration Design

> Scope: Directive #5.247 Phase 1 (`IRONCLAD` `obs_format=28`, `v0.113.1`, `ironclad_ema_v24782.pt`).
> Primary sources audited in `F:\dev\AiTeammate\scratch\alphadefect_ref\`:
> - `python/sts2env/protocol.py`, `python/sts2rl/features.py`, `python/sts2rl/model.py`, `python/sts2rl/content.py`
> - `engine/Sts2Headless/Engine/Observation.cs`, `Obs/Format.cs`, `Obs/Header.cs`, `Obs/RunInfo.cs`, `Obs/Cards.cs`, `Obs/Relics.cs`, `Obs/Events.cs`, `Obs/Map.cs`, `Obs/Candidates.cs`
> - `game-v0.111.0/engine/...`, `game-v0.114.0/engine/...`, `docs/22_engine_updates.md`, `docs/23_game_update_v0.113.0.md`, `docs/26_ironclad_and_necrobinder.md`, `game-v0.114.0/README.md`

---

## 1. Format Matrix: `v19` → `v28` (Macro Decisions)

In `Observation.EncodeBody` (`Observation.cs`), `inCombat = CombatManager.Instance.IsInProgress && me.PlayerCombatState != null`. For all **macro** decisions (`inCombat == false`, `DecisionKind != Combat / GameOver / Stuck`), the frame geometry and gating rules are:

| Version | Constant & Character (`FormatFor`) | Binary Layout (`Header` / `TokFeats` / `CandFeats`) | Gates Active (`Format.cs` / `Observation.cs`) | Macro Differences Relative to Previous Format |
|---|---|---|---|---|
| **v19** | `FormatVersion = 19` (Defect, baseline) | `34` / `20` / `12` | `obs_v16..v19` (none of `V20..V29`) | **Baseline macro schema**: `Header[28..29]` (shop removals), `Header[30]` (unclaimed `CardReward`s), `Header[32..33]=0` out of combat; unaffordable `d.Locked` shop items emitted as `TokenKind.Power` (`owner=globTok`, `_f[17]=1`, `zone=Offer`); `Option` tokens carry event `DynamicVars` in `8..11`, `16..19`. |
| **v20** | `FormatRegent = 20` (Regent) | `34` / `20` / `12` | `V20` | **Macro (`Cards.cs:38`)**: Star-X cost cards (`c.HasStarCostX`, e.g., Stardust) set `_f[1] = 2`, `_f[2] = 0` in all piles (Deck/Offer/Reward/Shop). `AddRelic` reads `UsedThisTurn` into `_f[8]` (`0` out of combat). `DrawTop` (`Zone 16..18`) requires model `n_zones >= 19` (always empty in macro frames). |
| **v21 / v23** | `FormatSilent = 21`, `FormatSilent2 = 23` (Silent) | `34` / `20` / `12` | `V20`, `V21`, (`V23`, `V22T`) | **Macro-identical to v20.** All v21/v23 additions (`PoisonNext`, `SilentPreview`, `Fx23`, `AddSilentStats`, Thorns/Withering `EndTurn`) are gated inside `inCombat`. |
| **v24–v27** | `FormatFool..FormatFool4` (The Fool, `v27` default) | **v24–25**: `34` / `20` / `12`<br>**v26**: `34` / `20` / **`14`**<br>**v27**: `34` / **`22`** / **`14`** | `V20, V21, V23..V27` (+ `F113` on v25–27) | **Wire expansion only for macro**: `CandFeats[12..13]` (`v26`) and `TokFeats[20..21]` (`v27`) are allocated in every token/candidate, but **`0.0f` in all macro frames** (`CandGains` in `Candidates.cs:289` and `ShouldGlowGold/Red` in `Cards.cs:118` both require `inCombat`). Major macro behavior updates come from **`F113`** (`RestSite` Evolve/Restore, `BathTowel`/`BathRobes` heal, `IdQuiet`, Neow vocab). |
| **v28** | `FormatIron2 = 28` (Ironclad in `weights-v6`, Necrobinder) | `34` / **`22`** / **`14`** | `V20..V27`, **`V22`**, **`F113`** (NO `V29`) | **Format 27 + Format 22**. In macro (`Cards.cs:54`), `V22` reads `OstyDamage` into `_f[5]` (`Damage`) for Necrobinder cards (0 impact on Ironclad cards). All `CAND_FEATS[12..13]` and `TOK_FEATS[20..21]` are `0.0f` out of combat. Note: `v29` (`34 / 30 / 20`, `obs_v29=True`) was introduced later on `Ironclad` v25,463 (`docs/26`) and is **NOT** used by `ironclad_ema_v24782.pt`. |

---

## 2. Game-Version Diff: `v0.111.0` → `v0.113.1` → `v0.114.0` (Macro Scope)

Verified by hashing & diffing all files under `Obs/` across `game-v0.111.0/`, root (`v0.113.1`), and `game-v0.114.0/`:

| Dimension | `v0.111.0` (`main`) | `v0.113.1` (Phase 1 Target) | `v0.114.0` (Public Beta 2026-11-25) |
|---|---|---|---|
| **Vocab Size** | `2,287` (`vocab.txt`) | `2,557` (+30 Neow relic options `2527..2556`, Fool & v0.113 entities, **append-only**) | `2,559` (+`CARD.OPTIMISM`, `CARD.TWIN_SHOT`) |
| **`aliases.txt`** | Absent (`0` aliases) | `7` aliases (3 Rocket moves, Tunneler move, Infested Prism move, `POWER.EXTRA_TURN_POWER -> POWER.AMBERGRIS_POWER`) | `8` aliases (+`CARD.TWIN_SHOT -> CARD.RAPID_SHOT`) |
| **`ContentPrior` Columns** | `1,072` cols (`catalog.json`) | `1,195` cols (+`content_enchant`, +`content_upgrade`, sorted alphabetically) | `1,196` cols (+1 column; **requires name-based alignment `remap_columns`**) |
| **Macro Encoder (`Obs/`) Changes** | Baseline (`v19..v23` + `v22`) | **`F113` + `V27` additions**: `Events.cs` (`IdQuiet` for Ancients/Architect/DollRoom, `THERMAE`/`WUPPY` `aux_id`, `Evolve`/`Restore` rest options, `BathTowel`/`BathRobes` heal `_f[12..13]`), `Relics.cs` (`Wuppy.MaxHp` in `_f[9]`), `Header.cs` (`F113` in-combat only; macro unchanged), `RunInfo.cs` (`EmitFuture` privileged value-head only). | **ZERO macro encoder changes.** Only `Cards.cs` (`RawPreview` for combat `HardToKill`), `Damage.cs`, `EndTurn.cs`, `Gains26.cs`, `Gains29.cs`, `Knap29.cs`, `Fool.cs`, `Silent.cs`, `Creatures29.cs`, `V29Common.cs` changed; plus `Snapshot.cs`/`CombatSpec.cs` migrating old `RAPID_SHOT` -> `TWIN_SHOT`. |

**Critical Migration Bug Caught by Upstream Audit (`docs/23 §5`):**
Because `ContentPrior` columns are sorted alphabetically by feature name, `v0.111.0 -> v0.113.1` (`1072 -> 1195`) kept only the **first 7 columns** at identical indices. Any loader that zero-pads the tail without matching `content_names` scrambles `content_proj.weight`. Both `macro_ironclad_v28_meta.json` and future C# exports must bind `content_names` explicitly or pre-bake `content_proj(content_table)`.

---

## 3. Per-Entity & Per-Screen Macro Schema (`obs_format = 28`, Ironclad)

Every macro decision runs on `mode = 1` (`MODE_RUN`), `inCombat = 0`, `macro_attend = False`:

### 3.1 `Header` (`int32[34]` → ONNX `int64[34]`)

| Index | Field | Macro Value / Role in ONNX Wrapper |
|---|---|---|
| `0` | `fmt` (`28`) | Format version (`>= 19` activates `obs_v16..v19` header linear layers) |
| `1` | `DecisionKind` | `3=CardReward, 4=Bundle, 5=Rewards, 6=Event, 7=RestSite, 8=Shop, 9=Treasure, 10=Minigame, 11=Map, 2=CardSelect` → `dec_emb` |
| `2, 3` | `NumTokens, NumCands` | Informative (`N_records`, `N_candidates`) |
| `4..15` | Meta/run ints (`done, victory, act, floor, hp, max_hp, gold, in_combat=0, combats_won, steps, vocab_missing, stuck`) | `Header[11] == 0` forces `macro == True` and `glob_draw = [1.0, 0.0]`; `act, floor, hp, gold` also live on `GLOBAL` token |
| `16, 17` | `glob_boss[2]` (`Act.BossEncounter`, `SecondBossEncounter`) | Vocab IDs → `boss_emb(gb).sum(1) + boss2_emb(gb[:, 1])` added to `GLOBAL` token |
| `18..20` | `glob_hist[3]` (`normalVisited, eliteVisited, weakRemaining`) | `squash(x)` → `hist_lin` added to `GLOBAL` |
| `21, 22` | `glob_last[2]` (last normal, last elite `EncounterModel`) | Vocab IDs → `hist_n_emb` + `hist_e_emb` added to `GLOBAL` |
| `24, 25` | `glob_stage[2]` (bosses beaten in act, bosses left in act) | `float32` → `stage_lin` added to `GLOBAL` |
| `26, 27` | `ShouldDraw`, `HandSpace` | Out of combat fixed `1, 0` → `glob_draw = [1.0, 0.0]` → `draw_lin` |
| `28, 29` | `CardShopRemovalsUsed`, `RemovalPrice(me)` | Scaled `[h[28]/5.0, h[29]/300.0]` → `shop_lin` |
| `30, 31` | Unclaimed `CardReward` count, `NextHandDraw` (`0` out of combat) | Scaled `[h[30]/3.0, 0.0]` → `v18_lin` |
| `32, 33` | `NextTurnStay`, `NextTurnActualDraw` | Both `0` out of combat → `glob_v19 = [0.0, 0.0]` → `v19_lin` |

### 3.2 Shared Token Slots across All Macro Screens (`tok_ints [N, 5]`, `tok_feats [N, 22]`)

All `tok_feats` and `cand_feats` enter `_encode` after **elementwise `squash(x) = sign(x) * log1p(min(|x|, 1e4))`**, except raw `tok_feats[:, 15]` on `RELIC_TRADER` `OPTION` (`gain_id = rint(tf[:, 15])`), which our ONNX wrapper extracts before `squash`!

| Component | `TokenKind` / `Zone` | Core vs Pool | Feature Layout (`_f[0..19]`, `_x[20..21]=0`) |
|---|---|---|---|
| **`Global`** | `kind=1 (Global)`, `zone=0`, `id=Character`, `aux=Act` | Core (`idx=0`) | `0`: act, `1`: floor, `2`: ascension, `3`: gold, `4`: hp, `5`: max_hp, `6..10`: 0 (combat only), `11`: potion_slots, `12`: deck_size, `13`: in_combat (`0`), `14`: `RoomType`, `15`: `d.Selected`, `16..18`: `UnknownMapPointOdds` (`Monster, Treasure, Shop`), `19`: `PotionRewardOdds`. Plus `EncounterPool` (`kind=16`, `id=Encounter`) added onto `Global` (`_f[0..2]` pool 1-hot weak/reg/elite, `3` count, `4` in bag, `5` next-prob). |
| **Player (`Ally`)** | `kind=2 (Creature)`, `zone=1 (Ally)`, `id=Character` | Core | `_f[0]=hp`, `_f[1]=max_hp`, `_f[3]=1 (alive)`, `_f[5]=1 (is_player)`. |
| **`Deck` Cards** | `kind=4 (Card)`, `zone=7 (Deck)`, `aux=Enchantment` | **Pool slot `3`** (`bind_pool`) | `_f[0]` cost, `_f[1]` costsX (`2` if StarX), `_f[2]` star_cost (`-1` if none), `_f[3]` upgrade_lvl, `_f[5]` dmg (`BaseValue`), `_f[6]` block, `_f[7..8]` top 2 vars (`Calculated` first), `_f[9..15]` `[Ethereal, Retain, Exhaust, Unplayable, EnchAmt, AfflictAmt, Innate]`, `_f[16..17]` `=_f[5..6]` (with Enchantment modifiers if `Enchantment != null`), `_f[18]` Sly, `_f[19]` Eternal. Any `Affliction`, disabled `Enchantment`, or `CARDMOD:BRIDGE_POOL` emits a `Power` child (`owner=card_idx`). |
| **Held `Relics`** | `kind=5 (Relic)`, `zone=1 (Ally)` | **Pool slot `4`** (`bind_pool`) | `_f[0]` `DisplayAmount`, `_f[1]` `ShowCounter`, `_f[2]` `IsUsedUp`, `_f[3]` `IsWax`, `_f[4]` disabled/melted, `_f[5]` active, `_f[6]` `0` (combat), `_f[7]` wax melt order, `_f[8]` `0`, `_f[9]` `Wuppy.MaxHp` (`F113`). |
| **Held `Potions`** | `kind=6 (Potion)`, `zone=1 (Ally)` | **Core** (attends!) | `_f[0]` slot idx (`0..N-1`), `_f[1]` usable now (`Usage == AnyTime ? 1 : 0`), `_f[2]` `0` (price). |

### 3.3 Screen-Specific Macro Tokens & Candidates

| Macro Screen (`DecisionKind`) | Additional Core Tokens Emitted | Candidates (`ActionKind`, `A`, `B`, `F0..F2`) |
|---|---|---|
| **`CardReward` (`3`)** | Cards offered in reward (`kind=4`, `zone=RewardGroup1..3` or `Offer`), plus unclaimed alt rewards (`CardReward` `Option` + `Zone.RewardGroup1..3`) | `PICK_CARD_REWARD (7)`: `A=card_tok`, `B=-1`, `key=card`; `CARD_REWARD_ALT (8)`: `A=-1`, `B=-1`, `key=ALT:SKIP/REROLL/SACRIFICE`. (Remember `feat[20..21]=0`, `cand_feats[4..13]=0`). |
| **`Rewards` / RelicChoice (`5`)** | `GoldReward` (`Option`), `PotionReward` (`Potion`, `zone=Offer`), `RelicReward` (`Relic`, `zone=Offer`), `CardReward` (`Option`, `zone=RewardGroup1..3`), Chest relics (`PICK_RELIC`). | `TAKE_REWARD (10)` (`PICK_RELIC (16)` / `SKIP_RELIC (17)` on chest/boss), `A=reward_tok`, `B=-1`; `LEAVE (11)` (`F0..F2=0`). |
| **`RestSite` / Campfire (`7`)** | `Option` (`zone=Offer`, `id=REST:<OptionId>`):<br>- `HEAL`: `_f[2]=actual/max`, `_f[3]=nominal/max`, `_f[4]=extra_fx`, `_f[12]=pre_combat_relic_heal/max` (incl. `BathTowel`/`BathRobes`), `_f[13]=actual_marginal_entry_hp_gain/max`<br>- `SMITH`: `_f[2]=upgradable/deck_count`<br>- `EVOLVE` (`F113`): `_f[2]=ByrdSwoop_cnt`, `_f[3]=upgraded_cnt`<br>- `RESTORE` (`F113`): `_f[2]=wuppy_miss/max`, `_f[3]=wuppy_miss`<br>- Other rest options (Dig/Lift/etc.): `_f[0..19]=0`. | `REST_OPTION (13)`: `A=rest_opt_tok`, `B=-1`, `key=REST:<OptionId>`. `LEAVE (11)` when done. |
| **`Shop` (`8`)** | Affordable cards (`Card`, `Offer`), relics (`Relic`, `Offer`), potions (`Potion`, `Offer`), removal entry (`Option`, `SHOP_REMOVAL`); **plus `d.Locked` unaffordable items** (`TokenKind.Power`, `owner=globTok`, `_f[0]=price`, `_f[1]=deficit`, `_f[2]=category 1..4`, `_f[17]=1`, `zone=Offer`). | `BUY (14)`: `A=item_tok`, `F0=price`, `F1=item_cat`, `cand_feats[4]=price_after_member_card`, `cand_feats[5]=is_member_card`, `cand_feats[6]=shop_has_unowned_member_card`; `LEAVE (11)`. |
| **`Event` (`6`)** | `Option` (`zone=Offer`, `aux=RelicId`): `_f[0]=locked`, `_f[1]=is_proceed`, `_f[2..7]` option vars, `_f[8..11, 16..19]` event-wide `DynamicVars` (`feat_v19`), `_f[12..15]` FuturePotions / Conveyor / RelicTrader `aux` (`feat_v16`, `gain_gate`); `CARDMOD:BRIDGE_POOL` `Power` (`_f[18]=1`) on deck cards if SlipperyBridge. | `EVENT_OPTION (12)`: `A=opt_tok`, `key=EVENTOPT:...`. |
| **`Map` (`11`)** | `MapNode` (`kind=8`): `0=row, 1=col, 2=visited, 3=travelable, 4=current, 5=reachable, 6..8=child_cols+1, 9..15=reach_from_next_k, 16..18=UnknownRoomProbs(m,t,sh)` (`map_v18`), `aux=quest_id`. `RouteSummary` (`kind=14`): DP stats (`toRest, toShop, elitesToRest, RestByElite[0..3], Covered`). | `MAP_MOVE (15)`: `A=node_tok`, `B=route_summary_tok`. |
| **`CardSelect` (`2`) / `Bundle` (`4`) / `Minigame` (`10`)** | `SelectPrompt` (`kind=12`), `SelectedCard` (`kind=13`), `UpgradePreview` (`kind=4, zone=12`), `Pack1/2` (`zone=10/11`), `SphereCell` (`kind=11`). | `SELECT_CARD (5)` (`A=card, B=upgrade_preview`), `CONFIRM_SELECTION (6)`, `PICK_BUNDLE (9)`, `MINIGAME_CELL (18)`. |

---

## 4. `ContentPrior` Layout & Normalization (`python/sts2rl/content.py`)

Given `vocab_size = 4096`, `catalog.json` (`engine/catalog/v0.113.1/catalog.json`), `content_enchant = True`, `content_upgrade = True`:

1. **Numeric squash**:
   $$\text{sq}(x) = \operatorname{sign}(x) \cdot \ln(1 + |x|)$$
   (Note: `tok_feats` / `cand_feats` `features.squash(x)` clamps $|x| \le 10^4$ first, whereas `content._sq(x)` applies $\operatorname{sign}(x)\ln(1+|x|)$ directly.)
2. **Column Blocks (Strict Concatenation Order)**:
   - **Block A — Base Catalog Features (sorted alphabetically, shared threshold `sig:* >= MIN_SIG = 2`)**:
     - `cat:<category>` (`1.0`), `{type,rarity,target,pool,usage,room,stack}:<val>` (`1.0`), `pool:<p>` (`1.0`), `kw:<k>` (`1.0`), `tag:<t>` (`1.0`)
     - `num:cost` (`_sq(cost)` if `cost >= 0`), `num:cost_x` (`1.0`), `num:star_cost` (`_sq(star_cost)` if `star_cost >= 0`), `num:min_hp` / `num:max_hp` (`_sq(...)`), `num:weak` (`1.0`)
     - `var:<DynamicVar>` (`_sq(v)`), `sig:<Hook/Cmd/Ref>` (`1.0` if doc frequency `>= 2`).
   - **Block B — Enchantment Effects (`content_enchant = True`, sorted alphabetically after Block A)**:
     - Joined by `ENCHANTMENT` suffix from `python/sts2rl/enchant_effects.json`; features named `ench:<effect>` with value `_sq(v)`.
   - **Block C — Upgrade Deltas (`content_upgrade = True`, sorted alphabetically after Block B)**:
     - Computed for `category == "CARD"` with `isinstance(e.get("upgrade"), dict)`:
       - `up:can = 1.0`
       - `up:dcost = float(up["cost"] - e["cost"])` (raw delta, non-X-cost, when changed)
       - `up:dstar = float(up["star_cost"] - e["star_cost"])` (raw delta when changed)
       - `up:kw+:<k> = 1.0`, `up:kw-:<k> = 1.0`
       - `up:var+:<name> = _sq(v)` (added var), `up:dvar:<name> = _sq(v) - _sq(base)` (changed var).
3. **Runtime Embedding Injection (`model.py:355-359`)**:
   - `content_table`: `float32[4096, 1195]` (`v0.113.1`; IDs outside catalog or `>= vocab_n=2557` are all-zeros).
   - Projected via `content_proj`: `Linear(1195 -> 256, bias=False)`.
   - Added to **both** primary ID and auxiliary ID: `content[ids] + content[aux]`.
   - **ONNX Optimization**: Since `vocab_id -> content_proj(content_table[id])` is linear and static per catalog version, our macro ONNX wrapper pre-bakes `baked_content = content_proj(content_table)` (`float32[4096, 256]`) as a fixed lookup table (`Gather`), removing the `4096 × 1195` matmul from every inference call while matching PyTorch to `< 1e-6`.

---

## 5. Godot `.NET 9` Host Integration Architecture (Phase 2 Blueprint)

Target host: `Slay the Spire 2` (`.NET 9` / Godot 4 C#, Windows x64, `mods/AiTeammate/` side-by-side with `AiTeammate.dll`, supporting `--workers N` multi-process headless eval per `WorkerIsolation5_231.cs`).

### 5.1 Native `onnxruntime.dll` Resolution (`NativeLibrary.SetDllImportResolver`)

Godot loads mod assemblies (`AiTeammate.dll`) from `mods/AiTeammate/` using a mod `AssemblyLoadContext`, which does **not** probe `mods/AiTeammate/runtimes/win-x64/native/` automatically for P/Invoke `[DllImport("onnxruntime")]`. Register a module initializer once per process before constructing `InferenceSession`:

```csharp
internal static class OrtNativeBootstrap
{
    private static int _initialized;

    internal static void EnsureRegistered(string modDir)
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 1) return;
        string nativePath = Path.Combine(modDir, "onnxruntime.dll");
        if (!File.Exists(nativePath))
            nativePath = Path.Combine(modDir, "runtimes", "win-x64", "native", "onnxruntime.dll");

        NativeLibrary.SetDllImportResolver(typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly,
            (libraryName, assembly, searchPath) =>
            {
                if (libraryName.Equals("onnxruntime", StringComparison.OrdinalIgnoreCase) && File.Exists(nativePath))
                {
                    if (NativeLibrary.TryLoad(nativePath, out IntPtr handle))
                        return handle;
                }
                return NativeLibrary.Load(libraryName, assembly, searchPath);
            });
    }
}
```
- **Worker Isolation & Thread Contention (`--workers N`)**:
  - When `WorkerIsolation5_231` is active (`--workers N`), set `SessionOptions`:
    - `IntraOpNumThreads = 1` (single-frame transformer `d=256, L=6` takes `< 5 ms` on 1 thread and avoids OMP thread oversubscription across `N` headless workers!).
    - `InterOpNumThreads = 1`
    - `GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL`
    - `EnableMemoryPattern = true`, `EnableCpuMemArena = true`
  - For live interactive co-op (`N=1` client), use `IntraOpNumThreads = 2..4`.
- **Fail-safe fallback**: If `onnxruntime.dll` or the character's `.onnx` is missing or throws on init, log once and fall back cleanly to the existing C# heuristic `MacroBrain`.

### 5.2 Lazy-Load Per-Character Session LRU Cache (`Max 2–4 Sessions / Worker`)

In 2P–4P co-op runs (future multi-character Phase 2+), each teammate can be a different character (`IRONCLAD`, `SILENT`, `DEFECT`, `REGENT`, `NECROBINDER`, `FOOL`). Keeping all 6 INT8 sessions resident in each of `--workers N` workers wastes memory; loading from disk per decision adds ~50–150 ms.

- **Design (`MacroOnnxSessionPool`)**:
  - Key: `(string characterKey, int obsFormat)` (e.g. `("IRONCLAD", 28)`).
  - **Lazy load on first macro decision** for that character only (if a 2P run is `IRONCLAD + SILENT`, only `<= 2` sessions ever load in that process).
  - **Bounded LRU capacity**: configurable `maxSessions = 3` (clamped `[2, 4]` per worker process). On cache miss when `Count >= maxSessions`, evict least-recently-used entry under lock and call `session.Dispose()` **only when in-flight refcount == 0** (or dispose after scope).
  - Thread-safe via `ReaderWriterLockSlim` / per-session `SemaphoreSlim(1, 1)` (actually `InferenceSession.Run` in ORT is thread-safe for concurrent reads, and wrapping creation in `Lazy<CachedSession>` prevents double-loading).
  - **Artifact & Schema Verification on Load**: Read sibling `macro_<char>_v<fmt>_meta.json` and `vocab_<char>_v<fmt>.json`; assert model `obs_format` and `vocab_n` compatibility before running inference.
