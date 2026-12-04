#!/usr/bin/env python3
"""Export AlphaDefect macro-only FP32 ONNX models, metadata, and vocabs for all 6 characters,
and verify strict FP32 parity against PolicyValueNet.

Characters & formats supported:
  - DEFECT      (obs_format=19, tok_feats=20, cand_feats=12, v0.111.0, vocab_n=2286)
  - REGENT      (obs_format=20, tok_feats=20, cand_feats=12, v0.111.0, vocab_n=2286)
  - SILENT      (obs_format=23, tok_feats=20, cand_feats=12, v0.111.0, vocab_n=2286)
  - FOOL        (obs_format=27, tok_feats=22, cand_feats=14, v0.113.1, vocab_n=2557 + v0.114.0 alias)
  - IRONCLAD    (obs_format=28, tok_feats=22, cand_feats=14, v0.113.1, vocab_n=2557)
  - NECROBINDER (obs_format=28, tok_feats=22, cand_feats=14, v0.113.1, vocab_n=2557)

Strictly offline tooling: reads upstream reference source & checkpoints from
F:\\dev\\AiTeammate\\scratch\\alphadefect_ref and writes ONNX/JSON artifacts to
F:\\dev\\AiTeammate\\ml\\alphadefect without copying Mega Crit catalog tables into mod/.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
import onnxruntime as ort
import torch
import torch.nn as nn
import torch.nn.functional as F

REPO_ROOT = Path(__file__).resolve().parents[2]
REF_ROOT = REPO_ROOT / "scratch" / "alphadefect_ref"
REF_PY = REF_ROOT / "python"
OUT_DIR = Path(__file__).resolve().parent
DEFAULT_CKPT = REF_ROOT / "weights" / "ironclad_ema_v24782.pt"

if str(REF_PY) not in sys.path:
    sys.path.insert(0, str(REF_PY))

from sts2env.protocol import (  # noqa: E402
    CAND_FEATS_V25,
    CAND_FEATS_V28,
    HEADER_INTS,
    TOK_FEATS_V26,
    TOK_FEATS_V28,
    ActionKind,
    DecisionKind,
    Obs,
    TokenKind,
    Zone,
)
from sts2rl.content import content_table  # noqa: E402
from sts2rl.features import N_POOLS, Ragged, collate_ragged  # noqa: E402
from sts2rl.model import (  # noqa: E402
    COMBAT_STAT,
    CREATURE,
    MAP_NODE,
    OPTION,
    ORB,
    POWER,
    RELIC,
    ROUTE_SUMMARY,
    SPHERE_CELL,
    MINIGAME_CELL,
    BUY,
    ModelConfig,
    PolicyValueNet,
    _split_v11,
    _split_v13,
    _split_v14,
    _split_v15,
    _split_v16,
    _split_v17,
    _split_v18,
    _split_v19,
    load_state,
)

CARD = int(TokenKind.CARD)
POTION = int(TokenKind.POTION)
ENCOUNTER_POOL = int(TokenKind.ENCOUNTER_POOL)
FUTURE_CONTENT = int(TokenKind.FUTURE_CONTENT)
ORACLE = int(TokenKind.ORACLE)
MOVE = int(TokenKind.MOVE)
GLOBAL = int(TokenKind.GLOBAL)

ZONE_ALLY = int(Zone.ALLY)
ZONE_HAND = int(Zone.HAND)
ZONE_DRAW = int(Zone.DRAW)
ZONE_DISCARD = int(Zone.DISCARD)
ZONE_EXHAUST = int(Zone.EXHAUST)
ZONE_DECK = int(Zone.DECK)

MODE_RUN = 1

CHAR_SPECS: dict[str, dict[str, Any]] = {
    "DEFECT": {
        "ckpt": "student_e_v165018.pt",
        "obs_format": 19,
        "tok_feats_cols": TOK_FEATS_V26,
        "cand_feats_cols": CAND_FEATS_V25,
        "card_pool": "DEFECT_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "DEFECT_RELIC_POOL"),
        "char_key": "CHARACTER.DEFECT",
        "default_catalog_version": "v0.111.0",
        "extra_aliases": {},
    },
    "REGENT": {
        "ckpt": "regent_student_e8.pt",
        "obs_format": 20,
        "tok_feats_cols": TOK_FEATS_V26,
        "cand_feats_cols": CAND_FEATS_V25,
        "card_pool": "REGENT_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "REGENT_RELIC_POOL"),
        "char_key": "CHARACTER.REGENT",
        "default_catalog_version": "v0.111.0",
        "extra_aliases": {},
    },
    "SILENT": {
        "ckpt": "silent_ema_v26428.pt",
        "obs_format": 23,
        "tok_feats_cols": TOK_FEATS_V26,
        "cand_feats_cols": CAND_FEATS_V25,
        "card_pool": "SILENT_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "SILENT_RELIC_POOL"),
        "char_key": "CHARACTER.SILENT",
        "default_catalog_version": "v0.111.0",
        "extra_aliases": {},
    },
    "FOOL": {
        "ckpt": "fool_ema_v24181.pt",
        "obs_format": 27,
        "tok_feats_cols": TOK_FEATS_V28,
        "cand_feats_cols": CAND_FEATS_V28,
        "card_pool": "FOOL_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "FOOL_RELIC_POOL"),
        "char_key": "CHARACTER.FOOL",
        "default_catalog_version": "v0.113.1",
        "extra_aliases": {"CARD.TWIN_SHOT": "CARD.RAPID_SHOT"},
    },
    "IRONCLAD": {
        "ckpt": "ironclad_ema_v24782.pt",
        "obs_format": 28,
        "tok_feats_cols": TOK_FEATS_V28,
        "cand_feats_cols": CAND_FEATS_V28,
        "card_pool": "IRONCLAD_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "IRONCLAD_RELIC_POOL"),
        "char_key": "CHARACTER.IRONCLAD",
        "default_catalog_version": "v0.113.1",
        "extra_aliases": {},
    },
    "NECROBINDER": {
        "ckpt": "necrobinder_raw_v25875.pt",
        "obs_format": 28,
        "tok_feats_cols": TOK_FEATS_V28,
        "cand_feats_cols": CAND_FEATS_V28,
        "card_pool": "NECROBINDER_CARD_POOL",
        "relic_pools": ("SHARED_RELIC_POOL", "NECROBINDER_RELIC_POOL"),
        "char_key": "CHARACTER.NECROBINDER",
        "default_catalog_version": "v0.113.1",
        "extra_aliases": {},
    },
}


def _squash_tensor(x: torch.Tensor) -> torch.Tensor:
    return torch.sign(x) * torch.log1p(torch.clamp(torch.abs(x), max=1e4))


class _MacroEncoderLayer(nn.Module):
    """Exact ONNX-friendly replicate of nn.TransformerEncoderLayer (norm_first=True, relu, dropout=0)."""

    def __init__(self, src_layer: nn.TransformerEncoderLayer, d: int, heads: int):
        super().__init__()
        self.d = d
        self.heads = heads
        self.head_dim = d // heads
        self.scale = self.head_dim ** -0.5

        self.norm1 = src_layer.norm1
        self.norm2 = src_layer.norm2
        self.in_proj_weight = nn.Parameter(src_layer.self_attn.in_proj_weight.detach().clone())
        self.in_proj_bias = nn.Parameter(src_layer.self_attn.in_proj_bias.detach().clone())
        self.out_proj = src_layer.self_attn.out_proj
        self.linear1 = src_layer.linear1
        self.linear2 = src_layer.linear2

    def forward(self, x: torch.Tensor, attn_bias: torch.Tensor) -> torch.Tensor:
        h = self.norm1(x)
        seq_len = h.shape[1]
        qkv = F.linear(h, self.in_proj_weight, self.in_proj_bias)
        qkv = qkv.view(1, seq_len, 3, self.heads, self.head_dim).permute(2, 0, 3, 1, 4)
        q, k, v = qkv[0], qkv[1], qkv[2]
        scores = torch.matmul(q, k.transpose(-2, -1)) * self.scale + attn_bias
        attn = F.softmax(scores, dim=-1)
        out = torch.matmul(attn, v).transpose(1, 2).reshape(1, seq_len, self.d)
        x = x + self.out_proj(out)
        x = x + self.linear2(F.relu(self.linear1(self.norm2(x))))
        return x


class MacroPolicyValueNet(nn.Module):
    """Macro-only single-frame inference wrapper around AlphaDefect PolicyValueNet (v19..v28)."""

    def __init__(self, src: PolicyValueNet):
        super().__init__()
        cfg = src.cfg
        if cfg.macro_attend:
            raise ValueError("MacroPolicyValueNet expects macro_attend=False")
        if bool(getattr(cfg, "obs_v29", False)):
            raise ValueError("MacroPolicyValueNet does not support obs_v29 (macro phase supports v19..v28)")

        self.vocab_size = cfg.vocab_size
        self.d = cfg.d
        self.heads = cfg.heads
        self.n_kinds = cfg.n_kinds
        self.n_zones = cfg.n_zones
        self.n_actions = cfg.n_actions
        self.n_decisions = cfg.n_decisions
        self.obs_v16 = bool(cfg.obs_v16)
        self.obs_v17 = bool(cfg.obs_v17)
        self.obs_v18 = bool(cfg.obs_v18)
        self.obs_v19 = bool(cfg.obs_v19)
        self.obs_v26 = bool(getattr(cfg, "obs_v26", False))
        self.obs_v27 = bool(getattr(cfg, "obs_v27", False))
        self.recycle = bool(getattr(cfg, "recycle", False))
        self.use_value_hl = bool(cfg.value_hl and float(src.hl_beta) != 0.0)

        # Shared input embeddings & linear projections
        self.id_emb = src.id_emb
        self.aux_emb = src.aux_emb
        self.kind_emb = src.kind_emb
        self.zone_emb = src.zone_emb
        self.feat = src.feat
        self.feat_x = src.feat_x
        self.feat_c = src.feat_c
        self.feat_v11 = src.feat_v11
        self.feat_v13 = src.feat_v13
        self.feat_v14 = src.feat_v14
        self.feat_v15 = src.feat_v15
        self.pool_emb = src.pool_emb
        self.pool_n = src.pool_n
        self.dec_emb = src.dec_emb
        self.register_buffer("mode_macro_emb", src.mode_emb.weight[MODE_RUN].detach().clone())

        # Dynamic MIT-licensed content projection linear layer: [content_in_cols -> d]
        # Zero pre-baked Mega Crit entity tables stored in ONNX!
        self.content_proj = src.content_proj
        self.content_in_cols = int(src.content_proj.weight.shape[1])
        self.content_enchant = bool(getattr(cfg, "content_enchant", True))
        self.content_upgrade = bool(getattr(cfg, "content_upgrade", True))

        # Global / encounter / power / pool layers
        self.boss_emb = src.boss_emb
        self.boss2_emb = src.boss2_emb
        self.hist_lin = src.hist_lin
        self.hist_n_emb = src.hist_n_emb
        self.hist_e_emb = src.hist_e_emb
        self.stage_lin = src.stage_lin
        self.enc_next = src.enc_next
        self.enc_bag = src.enc_bag
        self.enc_seen = src.enc_seen
        self.move_in = src.move_in
        self.move_out = src.move_out
        self.bind_pw_in = src.bind_pw_in
        self.bind_pw_out = src.bind_pw_out
        self.bind_pool_in = src.bind_pool_in
        self.bind_pool_out = src.bind_pool_out

        # Versioned extensions (v16..v27)
        if self.obs_v16:
            self.draw_lin = src.draw_lin
            self.feat_v16 = src.feat_v16
            self.cand_feat_v16 = src.cand_feat_v16
            self.gain_gate = src.gain_gate
        if self.obs_v17:
            self.shop_lin = src.shop_lin
            self.pw_order = src.pw_order
            self.ret_gate = src.ret_gate
        if self.obs_v18:
            self.v18_lin = src.v18_lin
            self.map_v18 = src.map_v18
            self.bridge_gate = src.bridge_gate
        if self.obs_v19:
            self.cand_v19 = src.cand_v19
            self.v19_lin = src.v19_lin
            self.shop_gate = src.shop_gate
            self.feat_v19 = src.feat_v19
        if self.obs_v26:
            self.cand_v26 = src.cand_v26
        if self.obs_v27:
            self.feat_v27 = src.feat_v27

        # Explicit ONNX-safe Transformer encoder layers + final norm
        self.enc_layers = nn.ModuleList(
            [_MacroEncoderLayer(layer, cfg.d, cfg.heads) for layer in src.encoder.layers]
        )
        self.norm = src.norm

        # Recycling layers (when enabled)
        if self.recycle:
            self.rcy_a = src.rcy_a
            self.rcy_b = src.rcy_b
            self.rcy_c = src.rcy_c
            self.rcy_p = src.rcy_p

        # Macro policy & value heads (combat heads, fh_pred/fh_res, value_aux, fut_*, phi_mlp stripped)
        self.act_emb = src.act_emb
        self.cand_id_emb = src.cand_id_emb
        self.cand_feat = src.cand_feat
        self.cand_feat_x = src.cand_feat_x
        self.cand_feat_v15 = src.cand_feat_v15
        self.none_ref = src.none_ref
        self.cand_mlp_m = src.cand_mlp_m
        self.value_mlp_m = src.value_mlp_m
        if self.use_value_hl:
            self.value_hl_m = src.value_hl_m
            self.register_buffer("hl_centers", src.hl_centers.detach().clone())
            self.register_buffer("hl_beta", src.hl_beta.detach().clone())
        # priv_proj(zeros) = priv_proj.bias because macro frames have 0 DrawPile cards
        self.register_buffer("priv_zero_bias", src.priv_proj.bias.detach().clone())
        self.register_buffer("shop_scale", torch.tensor([5.0, 300.0], dtype=torch.float32))
        self.register_buffer("v18_scale", torch.tensor([3.0, 10.0], dtype=torch.float32))

    def _feat_tail(self, tf: torch.Tensor, kind: torch.Tensor) -> torch.Tensor:
        x = tf[:, 16:20]
        cr = (kind == CREATURE)[:, None].to(x.dtype)
        return self.feat_x(x * (1.0 - cr)) + self.feat_c(x * cr)

    def _cand_tail(self, x: torch.Tensor, act: torch.Tensor) -> torch.Tensor:
        mg = (act == MINIGAME_CELL)[:, None].to(x.dtype)
        if not self.obs_v16:
            return self.cand_feat_x(x * (1.0 - mg)) + self.cand_feat_v15(x * mg)
        buy = (act == BUY)[:, None].to(x.dtype)
        return self.cand_feat_x(x * (1.0 - mg - buy)) + self.cand_feat_v15(x * mg) + self.cand_feat_v16(x * buy)

    def _encode_base(
        self, header: torch.Tensor, tok_ints: torch.Tensor, tok_feats_raw: torch.Tensor, content_feats: torch.Tensor
    ) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        vs = self.vocab_size
        n_tok = tok_ints.shape[0]
        kind, ids, zone, owner, aux = tok_ints.unbind(-1)

        tf_sq = _squash_tensor(tok_feats_raw)
        tf_all = tf_sq[:, :20]

        tf, tf15 = _split_v15(tf_all, kind)
        if self.obs_v16:
            tf, tf16 = _split_v16(tf, kind)
        if self.obs_v17:
            tf, tf17 = _split_v17(tf, kind)
        if self.obs_v18:
            tf, tf18 = _split_v18(tf, kind)
        tf, tf19 = _split_v19(tf, kind)
        tf, tf14 = _split_v14(tf, kind)
        tf, tf13 = _split_v13(tf, kind)
        tf, tf_new = _split_v11(tf, kind)

        ids_c = ids.clamp(0, vs - 1)
        aux_c = aux.clamp(0, vs - 1)
        cf_n = content_feats.shape[0]
        ids_cf = ids.clamp(0, cf_n - 1)
        aux_cf = aux.clamp(0, cf_n - 1)
        content_sum = F.embedding(ids_cf, content_feats) + F.embedding(aux_cf, content_feats)
        content_vec = self.content_proj(content_sum).to(tf.dtype)
        kind_c = kind.clamp(0, self.n_kinds - 1)
        zone_c = zone.clamp(0, self.n_zones - 1)

        e = (
            self.id_emb(ids_c)
            + self.aux_emb(aux_c)
            + self.kind_emb(kind_c)
            + self.zone_emb(zone_c)
            + self.feat(tf[:, :16])
            + self._feat_tail(tf, kind)
            + content_vec
        )

        v11 = self.feat_v11(tf_new).to(e.dtype)
        e = torch.where((kind == COMBAT_STAT)[:, None], v11 + self.kind_emb(kind_c).to(e.dtype), e + v11)
        e = e + self.feat_v13(tf13).to(e.dtype) + self.feat_v14(tf14).to(e.dtype) + self.feat_v15(tf15).to(e.dtype)

        if self.obs_v16:
            e = e + self.feat_v16(tf16[:, 12:15]).to(e.dtype)
            gain_mask = ((kind == OPTION) & (tok_feats_raw[:, 15] > 0.0))[:, None].to(e.dtype)
            gain_id = torch.round(tok_feats_raw[:, 15]).clamp(0, vs - 1).long()
            e = e + (self.aux_emb(gain_id) * self.gain_gate).to(e.dtype) * gain_mask

        if self.obs_v17:
            e = e + self.pw_order(tf17[:, 7:8]).to(e.dtype)
        if self.obs_v18:
            e = e + self.map_v18(tf18[:, 16:19]).to(e.dtype)
        if self.obs_v19:
            e = e + self.feat_v19(torch.cat([tf19[:, 8:12], tf19[:, 16:20]], -1)).to(e.dtype)
        if self.obs_v27:
            e = e + self.feat_v27(tf_sq[:, 20:22]).to(e.dtype)

        # Header-derived global terms
        fmt = header[0]
        gb = header[16:18].clamp(0, vs - 1)
        gl = header[21:23].clamp(0, vs - 1)
        glob_hist = _squash_tensor(header[18:21].float())
        glob_stage = header[24:26].float()

        glob_delta = (
            self.boss_emb(gb).sum(0)
            + self.boss2_emb(gb[1])
            + self.hist_lin(glob_hist)
            + self.hist_n_emb(gl[0])
            + self.hist_e_emb(gl[1])
            + self.stage_lin(glob_stage)
        )

        if self.obs_v16:
            old_v16 = fmt < 16
            hand_cnt = ((kind == CARD) & (zone == ZONE_HAND)).float().sum()
            in_combat = (header[11] > 0).float()
            can_draw = torch.where(old_v16, header.new_ones((), dtype=torch.float32), header[26].float())
            space = torch.where(old_v16, (10.0 - hand_cnt).clamp(min=0.0), header[27].float()) * in_combat
            glob_draw = torch.stack([can_draw, space / 10.0])
            glob_delta = glob_delta + self.draw_lin(glob_draw)
        if self.obs_v17:
            glob_shop = torch.where(fmt >= 17, header[28:30].float() / self.shop_scale, torch.zeros(2, dtype=torch.float32, device=e.device))
            glob_delta = glob_delta + self.shop_lin(glob_shop)
        if self.obs_v18:
            glob_v18 = torch.where(fmt >= 18, header[30:32].float() / self.v18_scale, torch.zeros(2, dtype=torch.float32, device=e.device))
            glob_delta = glob_delta + self.v18_lin(glob_v18)
        if self.obs_v19:
            glob_v19 = torch.where(fmt >= 19, header[32:34].float() / 10.0, torch.zeros(2, dtype=torch.float32, device=e.device))
            glob_delta = glob_delta + self.v19_lin(glob_v19)

        # Encounter pool aggregation -> Global token
        is_enc = (kind == ENCOUNTER_POOL)[:, None].to(e.dtype)
        enc_vecs = (
            self.enc_next(ids_c) * tf_sq[:, 5:6]
            + self.enc_bag(ids_c) * tf_sq[:, 4:5]
            + self.enc_seen(ids_c) * tf_sq[:, 3:4]
        ) * is_enc
        glob_mask = (kind == GLOBAL)[:, None].to(e.dtype)
        e = e + (glob_delta + enc_vecs.sum(0)).unsqueeze(0) * glob_mask

        # Powers / CombatStat and Moves added to owner via dense [S, S] one-hot matmul
        valid_owner = (owner >= 0) & (owner < n_tok)
        owner_c = owner.clamp(0, n_tok - 1)
        owner_oh = F.one_hot(owner_c, num_classes=n_tok).to(e.dtype)

        valid_mv = (kind == MOVE) & valid_owner
        mv = self.move_out(F.gelu(self.move_in(e))).to(e.dtype) * valid_mv[:, None].to(e.dtype)
        mv_add = torch.matmul(owner_oh.t(), mv)

        valid_pw = ((kind == POWER) | (kind == COMBAT_STAT)) & valid_owner
        pw = e + self.bind_pw_out(F.gelu(self.bind_pw_in(e))).to(e.dtype)
        if self.obs_v17:
            ret = (kind == POWER) & (tf_sq[:, 19] > 0.0)
            pw = torch.where(ret[:, None], pw * self.ret_gate.to(pw.dtype), pw)
        if self.obs_v18:
            bridge = (kind == POWER) & (tf_sq[:, 18] > 0.0)
            pw = torch.where(bridge[:, None], pw * self.bridge_gate.to(pw.dtype), pw)
        locked = (kind == POWER) & (tf_sq[:, 17] > 0.0)
        pw = torch.where(locked[:, None], pw * self.shop_gate.to(pw.dtype) if self.obs_v19 else torch.zeros_like(pw), pw)
        pw = pw * valid_pw[:, None].to(e.dtype)
        pw_add = torch.matmul(owner_oh.t(), pw)

        e = e + pw_add + mv_add

        is_card = kind == CARD
        pool0 = is_card & (zone == ZONE_DRAW)
        pool1 = is_card & (zone == ZONE_DISCARD)
        pool2 = is_card & (zone == ZONE_EXHAUST)
        pool3 = is_card & (zone == ZONE_DECK)
        pool4 = (kind == RELIC) & (zone == ZONE_ALLY)
        pool_mask = torch.stack([pool0, pool1, pool2, pool3, pool4], dim=0).to(e.dtype)
        is_pool_any = pool0 | pool1 | pool2 | pool3 | pool4
        is_non_core = is_pool_any | (kind == POWER) | (kind == COMBAT_STAT) | (kind == MOVE) | (kind == ENCOUNTER_POOL) | (kind == FUTURE_CONTENT) | (kind == ORACLE)
        is_core = ~is_non_core
        return e, pool_mask, is_core

    def _attend_and_score(
        self,
        e: torch.Tensor,
        pool_mask: torch.Tensor,
        is_core: torch.Tensor,
        dec_idx: torch.Tensor,
        cand_ints: torch.Tensor,
        cand_feats_sq: torch.Tensor,
        pool_add: torch.Tensor | None = None,
        cand_add: torch.Tensor | None = None,
    ) -> tuple[torch.Tensor, torch.Tensor]:
        n_tok = e.shape[0]
        pt = e + self.bind_pool_out(F.gelu(self.bind_pool_in(e))).to(e.dtype)
        pool_cnt = pool_mask.sum(dim=1)
        sums = torch.matmul(pool_mask, pt)
        pools = (
            sums / pool_cnt[:, None].clamp(min=1.0)
            + self.pool_emb
            + (torch.log1p(pool_cnt)[:, None] * self.pool_n).to(sums.dtype)
        )
        if pool_add is not None:
            pools = pools + pool_add.unsqueeze(0).to(pools.dtype)

        x = torch.cat([e, pools], dim=0).unsqueeze(0)
        valid = torch.cat([is_core.to(e.dtype), torch.ones(N_POOLS, dtype=e.dtype, device=e.device)], dim=0)
        attn_bias = ((1.0 - valid) * -1e9).view(1, 1, 1, n_tok + N_POOLS)
        for layer in self.enc_layers:
            x = layer(x, attn_bias)
        h = self.norm(x).squeeze(0)

        valid_col = valid[:, None]
        g = (h * valid_col).sum(dim=0) / valid_col.sum(dim=0).clamp(min=1.0)
        g = g + self.dec_emb(dec_idx) + self.mode_macro_emb

        ctx = h[:n_tok]
        tok_ref = torch.where(is_core[:, None], ctx, e)

        ca = cand_ints[:, 1]
        cb = cand_ints[:, 2]
        ha = torch.where((ca >= 0)[:, None], tok_ref[ca.clamp(0, n_tok - 1)], self.none_ref)
        hb = torch.where((cb >= 0)[:, None], tok_ref[cb.clamp(0, n_tok - 1)], self.none_ref)

        act_k = cand_ints[:, 0].clamp(0, self.n_actions - 1)
        act_id = cand_ints[:, 3].clamp(0, self.vocab_size - 1)
        act = (
            self.act_emb(act_k)
            + self.cand_id_emb(act_id)
            + self.cand_feat(cand_feats_sq[:, :4])
            + self._cand_tail(cand_feats_sq[:, 4:8], cand_ints[:, 0])
        )
        if self.obs_v19:
            act = act + self.cand_v19(cand_feats_sq[:, 8:12])
        if self.obs_v26:
            act = act + self.cand_v26(cand_feats_sq[:, 12:14])
        if cand_add is not None:
            act = act + cand_add.to(act.dtype)

        zc = torch.cat([ha, hb, act, g.unsqueeze(0).expand(cand_ints.shape[0], -1)], dim=-1)
        logits = self.cand_mlp_m(zc).squeeze(-1)
        return logits, g

    def forward(
        self,
        header: torch.Tensor,
        tok_ints: torch.Tensor,
        tok_feats: torch.Tensor,
        cand_ints: torch.Tensor,
        cand_feats: torch.Tensor,
        content_feats: torch.Tensor,
    ) -> tuple[torch.Tensor, torch.Tensor]:
        n_tok = tok_ints.shape[0]
        n_cand = cand_ints.shape[0]
        dec_idx = header[1].clamp(0, self.n_decisions - 1)
        cand_feats_sq = _squash_tensor(cand_feats)

        # Pass 1
        e1, pool_mask, is_core = self._encode_base(header, tok_ints, tok_feats, content_feats)
        logits, g_out = self._attend_and_score(e1, pool_mask, is_core, dec_idx, cand_ints, cand_feats_sq)

        if self.recycle:
            lg = logits.float()
            lp = F.log_softmax(lg, dim=-1)
            p = lp.exp()
            ent = -torch.where(p > 0, p * lp, torch.zeros_like(p)).sum(dim=-1)
            p1 = p.max(dim=-1).values
            arg1 = p.argmax(dim=-1)
            idx_c = torch.arange(n_cand, device=p.device)
            p_rest = torch.where(idx_c == arg1, torch.zeros_like(p), p)
            p2 = p_rest.max(dim=-1).values
            ncand = torch.ones_like(lg).sum().clamp(min=1.0)

            fs = torch.stack([ent, p1, p1 - p2, torch.log(ncand) / 3.0], dim=-1)
            lg_max = lg.max(dim=-1).values
            fc = torch.stack(
                [
                    p,
                    lp.clamp(min=-20.0) / 8.0,
                    (lg - lg_max).clamp(min=-20.0) / 8.0,
                    (p >= p1 - 1e-6).float(),
                    ent.expand_as(p),
                    p1.expand_as(p),
                ],
                dim=-1,
            )

            ca = cand_ints[:, 1]
            cb = cand_ints[:, 2]
            va = (ca >= 0)[:, None].float()
            vb = (cb >= 0)[:, None].float()
            map_a = F.one_hot(ca.clamp(0, n_tok - 1), num_classes=n_tok).float()
            map_b = F.one_hot(cb.clamp(0, n_tok - 1), num_classes=n_tok).float()
            tok_add = torch.matmul(map_a.t(), self.rcy_a(fc) * va) + torch.matmul(map_b.t(), self.rcy_b(fc) * vb)
            pool_add = self.rcy_p(fs)
            cand_add = self.rcy_c(fc)

            # Pass 2
            e2 = e1 + tok_add.to(e1.dtype)
            logits, g_out = self._attend_and_score(
                e2, pool_mask, is_core, dec_idx, cand_ints, cand_feats_sq, pool_add=pool_add, cand_add=cand_add
            )

        val_in = torch.cat([g_out, self.priv_zero_bias.to(g_out.dtype)], dim=-1)
        state_value = self.value_mlp_m(val_in)
        if self.use_value_hl:
            z_hl = self.value_hl_m(val_in)
            v_hl = torch.matmul(F.softmax(z_hl.float(), dim=-1), self.hl_centers)
            state_value = state_value + self.hl_beta.to(state_value.dtype) * (v_hl.to(state_value.dtype) - state_value)
        return logits, state_value.reshape(1)


def load_vocab_for_size(vocab_n: int, catalog_ver: str) -> list[str]:
    if vocab_n <= 2287 and (REF_ROOT / "game-v0.111.0" / "engine" / "catalog" / "vocab.txt").exists():
        vpath = REF_ROOT / "game-v0.111.0" / "engine" / "catalog" / "vocab.txt"
    else:
        vpath = REF_ROOT / "engine" / "catalog" / "vocab.txt"
    keys = [k for k in vpath.read_text(encoding="utf-8").splitlines() if k]
    return keys[:vocab_n]


def generate_macro_frames_for_char(
    char_key: str,
    spec: dict[str, Any],
    vocab: list[str],
    catalog_path: Path,
    count: int = 32,
    seed: int = 20261201,
) -> list[Obs]:
    """Build diverse, realistic macro frames for the specified character and obs_format."""
    rng = np.random.default_rng(seed + sum(ord(ch) for ch in char_key))
    vmap = {k: i for i, k in enumerate(vocab)}
    max_vid = len(vocab)
    cat_doc = json.loads(catalog_path.read_text(encoding="utf-8"))
    ents = [e for e in cat_doc["entities"] if int(e.get("id", -1)) < max_vid]

    tok_cols = int(spec["tok_feats_cols"])
    cand_cols = int(spec["cand_feats_cols"])
    obs_fmt = int(spec["obs_format"])
    card_pool_name = spec["card_pool"]
    relic_pools = set(spec["relic_pools"])

    char_cards = [
        e for e in ents
        if e["category"] == "CARD" and e.get("pool") == card_pool_name
        and e.get("rarity") in ("Common", "Uncommon", "Rare", "Basic")
    ]
    if not char_cards:
        char_cards = [e for e in ents if e["category"] == "CARD" and e.get("rarity") in ("Common", "Uncommon", "Rare", "Basic")]
    relics = [
        e for e in ents
        if e["category"] == "RELIC" and e.get("pool") in relic_pools
    ]
    potions = [e for e in ents if e["category"] == "POTION"]
    encounters = [e for e in ents if e["category"] == "ENCOUNTER"]
    boss_encs = [e for e in encounters if e.get("room") == "Boss"] or encounters[:5]
    weak_encs = [e for e in encounters if e.get("weak")] or encounters[:5]
    reg_encs = [e for e in encounters if e.get("room") == "Monster" and not e.get("weak")] or encounters[:8]
    elite_encs = [e for e in encounters if e.get("room") == "Elite"] or encounters[:5]
    enchants = [e for e in ents if e["category"] == "ENCHANTMENT"]

    evt_opts = [i for i, k in enumerate(vocab) if k.startswith("EVENTOPT:") and "NEOW" not in k]
    act_ids = [i for i, k in enumerate(vocab) if k.startswith("ACT.") and "DEPRECATED" not in k]
    char_vid = vmap.get(spec["char_key"], 1)
    map_node_ids = {
        pt: vmap.get(f"MAPNODE:{pt}", 1)
        for pt in ("MONSTER", "ELITE", "UNKNOWN", "SHOP", "REST_SITE", "TREASURE", "BOSS")
    }
    rest_heal_id = vmap.get("REST:HEAL", 1)
    rest_smith_id = vmap.get("REST:SMITH", 1)
    reward_gold_id = vmap.get("REWARD:GoldReward", 1)
    reward_card_id = vmap.get("REWARD:CardReward", 1)
    alt_skip_id = vmap.get("ALT:SKIP", 1)
    shop_rem_id = vmap.get("SPECIAL:SHOP_REMOVAL", 1)

    def make_card_row(card_ent: dict, zone: int, upgraded: bool = False, ench_id: int = 0) -> tuple[list[int], list[float]]:
        tf = [0.0] * tok_cols
        cost = float(card_ent.get("cost", 1) or 0)
        is_x = 1.0 if card_ent.get("cost_x") else 0.0
        star_cost = float(card_ent.get("star_cost", -1))
        tf[0] = 0.0 if is_x else max(0.0, cost)
        tf[1] = 2.0 if (card_ent.get("star_cost_x") or False) else is_x
        tf[2] = 0.0 if tf[1] == 2.0 else star_cost
        tf[3] = 1.0 if upgraded else 0.0
        v = card_ent.get("vars") or {}
        dmg = float(v.get("Damage", v.get("CalculatedDamage", v.get("OstyDamage", 0.0))) or 0.0)
        blk = float(v.get("Block", v.get("CalculatedBlock", 0.0)) or 0.0)
        tf[5], tf[6] = dmg, blk
        tf[16], tf[17] = dmg, blk
        kws = set(card_ent.get("keywords") or [])
        tf[9] = 1.0 if "Ethereal" in kws else 0.0
        tf[10] = 1.0 if "Retain" in kws else 0.0
        tf[11] = 1.0 if "Exhaust" in kws else 0.0
        tf[12] = 1.0 if "Unplayable" in kws else 0.0
        tf[13] = 1.0 if ench_id else 0.0
        tf[15] = 1.0 if "Innate" in kws else 0.0
        return [CARD, int(card_ent["id"]), zone, -1, ench_id], tf

    screen_cycle = [
        DecisionKind.CARD_REWARD,
        DecisionKind.REWARDS,
        DecisionKind.SHOP,
        DecisionKind.REST_SITE,
        DecisionKind.EVENT,
        DecisionKind.MAP,
        DecisionKind.CARD_SELECT,
        DecisionKind.TREASURE,
        DecisionKind.MINIGAME,
    ]

    frames: list[Obs] = []
    for idx in range(count):
        dec = screen_cycle[idx % len(screen_cycle)]
        act = int(rng.integers(0, 3))
        floor = int(rng.integers(1, 52))
        max_hp = int(rng.integers(68, 96))
        hp = int(rng.integers(max(12, int(max_hp * 0.25)), max_hp + 1))
        gold = int(rng.integers(15, 420))
        deck_n = int(rng.integers(10, 26))
        relic_n = int(rng.integers(1, min(10, max(2, len(relics) + 1))))
        pot_n = int(rng.integers(0, min(3, len(potions) + 1)))

        ti_rows: list[list[int]] = []
        tf_rows: list[list[float]] = []
        ci_rows: list[list[int]] = []
        cf_rows: list[list[float]] = []

        # 0: GLOBAL token
        gtf = [0.0] * tok_cols
        gtf[0], gtf[1], gtf[2] = float(act), float(floor), 10.0
        gtf[3], gtf[4], gtf[5] = float(gold), float(hp), float(max_hp)
        gtf[11], gtf[12], gtf[13] = 3.0, float(deck_n), 0.0
        gtf[16], gtf[17], gtf[18], gtf[19] = 0.25, 0.05, 0.03, float(rng.uniform(0.1, 0.6))
        act_id = int(rng.choice(act_ids))
        ti_rows.append([GLOBAL, char_vid, int(Zone.NONE), -1, act_id])
        tf_rows.append(gtf)

        # 1: CREATURE ALLY
        ctf = [0.0] * tok_cols
        ctf[0], ctf[1], ctf[3], ctf[5] = float(hp), float(max_hp), 1.0, 1.0
        ti_rows.append([CREATURE, char_vid, ZONE_ALLY, -1, 0])
        tf_rows.append(ctf)

        # Deck cards (pooled slot 3)
        deck_idx_list = []
        chosen_deck = rng.choice(len(char_cards), size=deck_n, replace=True)
        for ci in chosen_deck:
            ce = char_cards[int(ci)]
            ench_id = int(enchants[int(rng.integers(0, len(enchants)))]["id"]) if (enchants and rng.random() < 0.08) else 0
            r_i, r_f = make_card_row(ce, ZONE_DECK, upgraded=(rng.random() < 0.25), ench_id=ench_id)
            deck_idx_list.append(len(ti_rows))
            ti_rows.append(r_i)
            tf_rows.append(r_f)

        # Relics (pooled slot 4)
        for ri in rng.choice(len(relics), size=relic_n, replace=False):
            re = relics[int(ri)]
            rtf = [0.0] * tok_cols
            rtf[0] = float(rng.integers(0, 5))
            rtf[1] = 1.0 if rtf[0] > 0 else 0.0
            ti_rows.append([RELIC, int(re["id"]), ZONE_ALLY, -1, 0])
            tf_rows.append(rtf)

        # Held potions (core)
        for pi_slot, pi in enumerate(rng.choice(len(potions), size=pot_n, replace=False)):
            pe = potions[int(pi)]
            ptf = [0.0] * tok_cols
            ptf[0] = float(pi_slot)
            ptf[1] = 1.0 if pe.get("usage") == "AnyTime" else 0.0
            ti_rows.append([POTION, int(pe["id"]), ZONE_ALLY, -1, 0])
            tf_rows.append(ptf)

        def add_cand(act_k: int, a: int, b: int, vid: int, f0: float = 0.0, f1: float = 0.0, f2: float = 0.0,
                     f3: float = 0.0, f4: float = 0.0, f5: float = 0.0, f6: float = 0.0):
            ci_rows.append([act_k, a, b, vid, 0])
            row = [f0, f1, f2, f3, f4, f5, f6] + [0.0] * (cand_cols - 7)
            cf_rows.append(row[:cand_cols])

        unclaimed_cr = 0
        if dec == DecisionKind.CARD_REWARD:
            unclaimed_cr = int(rng.integers(0, 2))
            for _ in range(3):
                ce = char_cards[int(rng.integers(0, len(char_cards)))]
                r_i, r_f = make_card_row(ce, int(Zone.REWARD_GROUP1), upgraded=(rng.random() < 0.2))
                tok_i = len(ti_rows)
                ti_rows.append(r_i)
                tf_rows.append(r_f)
                add_cand(int(ActionKind.PICK_CARD_REWARD), tok_i, -1, int(ce["id"]))
            add_cand(int(ActionKind.CARD_REWARD_ALT), -1, -1, alt_skip_id)
        elif dec == DecisionKind.REWARDS:
            unclaimed_cr = 1
            gtok = len(ti_rows)
            ti_rows.append([OPTION, reward_gold_id, int(Zone.OFFER), -1, 0])
            otf = [0.0] * tok_cols
            otf[0] = float(rng.integers(15, 60))
            tf_rows.append(otf)
            add_cand(int(ActionKind.TAKE_REWARD), gtok, -1, reward_gold_id)
            re = relics[int(rng.integers(0, len(relics)))]
            rtok = len(ti_rows)
            ti_rows.append([RELIC, int(re["id"]), int(Zone.OFFER), -1, 0])
            tf_rows.append([0.0] * tok_cols)
            add_cand(int(ActionKind.TAKE_REWARD), rtok, -1, int(re["id"]))
            ctok = len(ti_rows)
            ti_rows.append([OPTION, reward_card_id, int(Zone.REWARD_GROUP1), -1, 0])
            tf_rows.append([0.0] * tok_cols)
            add_cand(int(ActionKind.TAKE_REWARD), ctok, -1, reward_card_id)
            add_cand(int(ActionKind.LEAVE), -1, -1, 0)
        elif dec == DecisionKind.SHOP:
            for _ in range(3):
                ce = char_cards[int(rng.integers(0, len(char_cards)))]
                price = float(rng.integers(40, 180))
                r_i, r_f = make_card_row(ce, int(Zone.OFFER))
                tok_i = len(ti_rows)
                ti_rows.append(r_i)
                tf_rows.append(r_f)
                if price <= gold:
                    add_cand(int(ActionKind.BUY), tok_i, -1, int(ce["id"]), f0=price, f1=1.0, f4=price, f5=0.0, f6=0.0)
                else:
                    ltf = [0.0] * tok_cols
                    ltf[0], ltf[1], ltf[2], ltf[17] = price, price - gold, 1.0, 1.0
                    ti_rows.append([POWER, int(ce["id"]), int(Zone.OFFER), 0, 0])
                    tf_rows.append(ltf)
            rem_tok = len(ti_rows)
            ti_rows.append([OPTION, shop_rem_id, int(Zone.OFFER), -1, 0])
            tf_rows.append([0.0] * tok_cols)
            if gold >= 75:
                add_cand(int(ActionKind.BUY), rem_tok, -1, shop_rem_id, f0=75.0, f1=4.0, f4=75.0)
            add_cand(int(ActionKind.LEAVE), -1, -1, 0)
        elif dec == DecisionKind.REST_SITE:
            htok = len(ti_rows)
            htf = [0.0] * tok_cols
            heal_amt = int(max_hp * 0.3)
            actual = min(heal_amt, max_hp - hp)
            htf[2], htf[3], htf[12], htf[13] = actual / max_hp, heal_amt / max_hp, 0.0, actual / max_hp
            ti_rows.append([OPTION, rest_heal_id, int(Zone.OFFER), -1, 0])
            tf_rows.append(htf)
            add_cand(int(ActionKind.REST_OPTION), htok, -1, rest_heal_id)
            stok = len(ti_rows)
            stf = [0.0] * tok_cols
            stf[2] = 0.65
            ti_rows.append([OPTION, rest_smith_id, int(Zone.OFFER), -1, 0])
            tf_rows.append(stf)
            add_cand(int(ActionKind.REST_OPTION), stok, -1, rest_smith_id)
        elif dec == DecisionKind.EVENT:
            n_opt = int(rng.integers(2, 4))
            for o_i in range(n_opt):
                oid = int(rng.choice(evt_opts))
                aux_r = int(relics[int(rng.integers(0, len(relics)))]["id"]) if (o_i == 0 and idx % 2 == 0) else 0
                otf = [0.0] * tok_cols
                otf[2], otf[8], otf[15] = float(rng.integers(0, 30)), float(rng.integers(0, 80)), float(aux_r)
                otok = len(ti_rows)
                ti_rows.append([OPTION, oid, int(Zone.OFFER), -1, aux_r])
                tf_rows.append(otf)
                if o_i == n_opt - 1 and idx % 3 == 0:
                    btf = [0.0] * tok_cols
                    btf[18] = 1.0
                    ti_rows.append([POWER, vmap.get("CARDMOD:BRIDGE_POOL", 1), ZONE_DECK, deck_idx_list[0], 0])
                    tf_rows.append(btf)
                add_cand(int(ActionKind.EVENT_OPTION), otok, -1, oid)
        elif dec == DecisionKind.MAP:
            next_nodes = []
            for r_row in range(1, 5):
                for c_col in range(4):
                    pt = ("MONSTER", "ELITE", "UNKNOWN", "SHOP", "REST_SITE")[(r_row + c_col + idx) % 5]
                    mtf = [0.0] * tok_cols
                    mtf[0], mtf[1], mtf[3], mtf[5] = float(r_row), float(c_col), 1.0 if r_row == 1 else 0.0, 1.0
                    mtf[6] = float(min(c_col + 1, 4))
                    if pt == "UNKNOWN" and r_row == 1:
                        mtf[16], mtf[17], mtf[18] = 0.25, 0.08, 0.05
                    ntok = len(ti_rows)
                    ti_rows.append([int(TokenKind.MAP_NODE), map_node_ids[pt], int(Zone.NONE), -1, 0])
                    tf_rows.append(mtf)
                    if r_row == 1 and c_col < 3:
                        next_nodes.append((ntok, map_node_ids[pt]))
            for ntok, nvid in next_nodes:
                rstf = [0.0] * tok_cols
                rstf[0], rstf[1], rstf[2], rstf[3] = 12.0, 3.2, 4.0, 2.0
                rstok = len(ti_rows)
                ti_rows.append([ROUTE_SUMMARY, nvid, int(Zone.NONE), -1, 0])
                tf_rows.append(rstf)
                add_cand(int(ActionKind.MAP_MOVE), ntok, rstok, nvid)
        elif dec == DecisionKind.CARD_SELECT:
            ptf = [0.0] * tok_cols
            ptf[5], ptf[7], ptf[8], ptf[11], ptf[14] = 1.0, 1.0, 1.0, 3.0, 1.0
            ti_rows.append([int(TokenKind.SELECT_PROMPT), int(char_cards[0]["id"]), int(Zone.NONE), -1, 0])
            tf_rows.append(ptf)
            for _ in range(3):
                ce = char_cards[int(rng.integers(0, len(char_cards)))]
                r_i, r_f = make_card_row(ce, int(Zone.OFFER), upgraded=False)
                ctok = len(ti_rows)
                ti_rows.append(r_i)
                tf_rows.append(r_f)
                u_i, u_f = make_card_row(ce, int(Zone.UPGRADE_PREVIEW), upgraded=True)
                utok = len(ti_rows)
                ti_rows.append(u_i)
                tf_rows.append(u_f)
                add_cand(int(ActionKind.SELECT_CARD), ctok, utok, int(ce["id"]))
        elif dec == DecisionKind.TREASURE:
            re = relics[int(rng.integers(0, len(relics)))]
            rtok = len(ti_rows)
            ti_rows.append([RELIC, int(re["id"]), int(Zone.OFFER), -1, 0])
            tf_rows.append([0.0] * tok_cols)
            add_cand(int(ActionKind.PICK_RELIC), rtok, -1, int(re["id"]))
            if idx % 2 == 1:
                add_cand(int(ActionKind.SKIP_RELIC), rtok, -1, 0)
        elif dec == DecisionKind.MINIGAME:
            for x_i in range(3):
                stf = [0.0] * tok_cols
                stf[0], stf[1], stf[2], stf[3], stf[15], stf[16], stf[17], stf[18] = float(x_i), 1.0, 1.0, 1.0, 2.0, 2.0, 2.0, 1.0
                stok = len(ti_rows)
                ti_rows.append([SPHERE_CELL, 0, int(Zone.NONE), -1, 0])
                tf_rows.append(stf)
                add_cand(int(ActionKind.MINIGAME_CELL), -1, stok, 0, f0=float(x_i), f1=1.0, f2=0.0, f3=1.0, f4=1.0, f5=1.0)

        # EncounterPool tokens
        for ee in rng.choice(weak_encs, size=min(2, len(weak_encs)), replace=False):
            etf = [0.0] * tok_cols
            etf[0], etf[3], etf[4], etf[5] = 1.0, 1.0, 1.0, 0.5
            ti_rows.append([ENCOUNTER_POOL, int(ee["id"]), int(Zone.NONE), -1, 0])
            tf_rows.append(etf)
        for ee in rng.choice(reg_encs, size=min(2, len(reg_encs)), replace=False):
            etf = [0.0] * tok_cols
            etf[1], etf[3], etf[4], etf[5] = 1.0, 0.0, 1.0, 0.25
            ti_rows.append([ENCOUNTER_POOL, int(ee["id"]), int(Zone.NONE), -1, 0])
            tf_rows.append(etf)

        header = np.zeros(HEADER_INTS, dtype=np.int32)
        header[0] = obs_fmt
        header[1] = int(dec)
        header[2] = len(ti_rows)
        header[3] = len(ci_rows)
        header[6] = act
        header[7] = floor
        header[8] = hp
        header[9] = max_hp
        header[10] = gold
        header[11] = 0
        header[12] = max(0, floor - 2)
        header[13] = floor * 12
        header[16] = int(rng.choice(boss_encs)["id"])
        header[17] = int(rng.choice(boss_encs)["id"]) if act == 2 else 0
        header[18] = int(rng.integers(0, 5))
        header[19] = int(rng.integers(0, 3))
        header[20] = max(0, 3 - header[18])
        header[21] = int(rng.choice(weak_encs)["id"])
        header[22] = int(rng.choice(elite_encs)["id"]) if header[19] > 0 else 0
        header[24] = 0
        header[25] = 2 if act == 2 else 1
        header[26] = 1
        header[27] = 0
        header[28] = int(rng.integers(0, 3))
        header[29] = 75 + 25 * header[28]
        header[30] = unclaimed_cr
        frames.append(
            Obs(
                header=header,
                tok_ints=np.asarray(ti_rows, dtype=np.int32),
                tok_feats=np.asarray(tf_rows, dtype=np.float32),
                tok_priv=np.zeros((len(ti_rows), 2), dtype=np.float32),
                cand_ints=np.asarray(ci_rows, dtype=np.int32),
                cand_feats=np.asarray(cf_rows, dtype=np.float32),
            )
        )
    return frames


def generate_macro_frames(
    vocab: list[str],
    catalog_path: Path,
    count: int = 64,
    seed: int = 20261201,
) -> list[Obs]:
    """Backwards-compatible IRONCLAD v28 wrapper imported by test_5_247.py."""
    return generate_macro_frames_for_char("IRONCLAD", CHAR_SPECS["IRONCLAD"], vocab, catalog_path, count=count, seed=seed)


def load_reference_net(ckpt_path: Path) -> tuple[PolicyValueNet, dict[str, Any]]:
    blob = torch.load(str(ckpt_path), map_location="cpu", weights_only=False)
    cfg = ModelConfig(**blob["config"]["model"])
    net = PolicyValueNet(cfg).eval()
    load_state(net, blob["state"], blob.get("content_names"))
    net.infer_ready()
    return net, blob


def convert_weights_to_fp16_storage(fp32_path: Path, fp16_path: Path) -> int:
    """Convert large FLOAT32 weight initializers (>= 128 elems) to FLOAT16 on disk with Cast->FLOAT nodes."""
    model = onnx.load(str(fp32_path))
    graph = model.graph
    new_inits = []
    cast_nodes = []
    converted_count = 0
    for init in graph.initializer:
        if init.data_type == TensorProto.FLOAT:
            arr = numpy_helper.to_array(init)
            if arr.size >= 128:
                fp16_name = init.name + "__fp16_w"
                arr16 = np.clip(arr, -65504.0, 65504.0).astype(np.float16)
                new_inits.append(numpy_helper.from_array(arr16, name=fp16_name))
                cast_nodes.append(
                    helper.make_node(
                        "Cast",
                        inputs=[fp16_name],
                        outputs=[init.name],
                        name="Cast_fp16_" + init.name.replace(".", "_"),
                        to=TensorProto.FLOAT,
                    )
                )
                converted_count += 1
                continue
        new_inits.append(init)

    del graph.initializer[:]
    graph.initializer.extend(new_inits)
    existing_nodes = list(graph.node)
    del graph.node[:]
    graph.node.extend(cast_nodes + existing_nodes)
    onnx.checker.check_model(model)
    onnx.save(model, str(fp16_path))
    return converted_count


def _assert_no_baked_content(onnx_path: Path) -> None:
    model = onnx.load(str(onnx_path))
    bad_inits = [i.name for i in model.graph.initializer if "baked_content" in i.name.lower()]
    bad_nodes = [n.name for n in model.graph.node if "baked_content" in (n.name or "").lower()]
    if bad_inits or bad_nodes:
        raise AssertionError(f"Compliance violation in {onnx_path}: baked_content found inits={bad_inits} nodes={bad_nodes}")


def _benchmark_ort_session(onnx_path: Path, frames: list[Obs], tok_cols: int, cand_cols: int, content_tbl: np.ndarray | None):
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
    t0 = time.perf_counter()
    sess = ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])
    load_ms = (time.perf_counter() - t0) * 1000.0
    latencies_ms = []
    outputs = []
    for f in frames:
        feeds = {
            "header": f.header.astype(np.int64),
            "tok_ints": f.tok_ints.astype(np.int64),
            "tok_feats": f.tok_feats[:, :tok_cols].astype(np.float32),
            "cand_ints": f.cand_ints.astype(np.int64),
            "cand_feats": f.cand_feats[:, :cand_cols].astype(np.float32),
        }
        if content_tbl is not None:
            feeds["content_feats"] = content_tbl
        ts = time.perf_counter()
        ort_lg, ort_val = sess.run(["cand_logits", "state_value"], feeds)
        latencies_ms.append((time.perf_counter() - ts) * 1000.0)
        outputs.append((ort_lg, ort_val))
    p50_ms = float(np.median(latencies_ms)) if latencies_ms else 0.0
    return outputs, load_ms, p50_ms


def export_macro_assets_for_char(
    char_key: str,
    ckpt_path: Path | None = None,
    out_dir: Path = OUT_DIR,
    parity_frames: int = 36,
    opset: int = 17,
) -> dict[str, Any]:
    char_u = char_key.strip().upper()
    if char_u not in CHAR_SPECS:
        raise ValueError(f"Unsupported character: {char_key}")
    spec = CHAR_SPECS[char_u]
    if ckpt_path is None:
        ckpt_path = REF_ROOT / "weights" / spec["ckpt"]
    out_dir.mkdir(parents=True, exist_ok=True)

    net, blob = load_reference_net(ckpt_path)
    macro_net = MacroPolicyValueNet(net).eval()

    obs_fmt = int(blob.get("obs_format") or spec["obs_format"])
    vocab_n = int(blob["vocab_n"])
    cat_ver = str(blob.get("catalog_version") or spec["default_catalog_version"])
    vocab = load_vocab_for_size(vocab_n, cat_ver)
    catalog_json = REF_ROOT / "engine" / "catalog" / cat_ver / "catalog.json"
    frames = generate_macro_frames_for_char(char_u, spec, vocab, catalog_json, count=parity_frames)

    tok_cols = int(spec["tok_feats_cols"])
    cand_cols = int(spec["cand_feats_cols"])

    # Content table matching net.content_names (only used offline for export parity check; NOT saved in ONNX)
    c_names_tbl, full_content_tbl = content_table(
        int(net.cfg.vocab_size), enchant=macro_net.content_enchant, upgrade=macro_net.content_upgrade
    )
    if tuple(c_names_tbl) != tuple(net.content_names):
        raise ValueError(f"content_names mismatch for {char_u}: table={len(c_names_tbl)} vs net={len(net.content_names)}")
    content_tbl = full_content_tbl[:vocab_n].astype(np.float32)

    stem = f"macro_{char_u.lower()}_v{obs_fmt}"
    onnx_fp32_path = out_dir / f"{stem}_fp32.onnx"
    onnx_fp16_path = out_dir / f"{stem}_fp16.onnx"

    # Capture old baked ONNX logits if an older baked model exists on disk before we overwrite it
    old_baked_outputs = None
    if onnx_fp32_path.exists():
        try:
            old_model = onnx.load(str(onnx_fp32_path))
            if any("baked_content" in i.name.lower() for i in old_model.graph.initializer):
                old_baked_outputs, _, _ = _benchmark_ort_session(onnx_fp32_path, frames, tok_cols, cand_cols, None)
        except Exception:
            old_baked_outputs = None

    sample = frames[0]
    ex_inputs = (
        torch.from_numpy(sample.header.astype(np.int64)),
        torch.from_numpy(sample.tok_ints.astype(np.int64)),
        torch.from_numpy(sample.tok_feats[:, :tok_cols].astype(np.float32)),
        torch.from_numpy(sample.cand_ints.astype(np.int64)),
        torch.from_numpy(sample.cand_feats[:, :cand_cols].astype(np.float32)),
        torch.from_numpy(content_tbl),
    )

    torch.onnx.export(
        macro_net,
        ex_inputs,
        str(onnx_fp32_path),
        export_params=True,
        opset_version=opset,
        do_constant_folding=True,
        dynamo=False,
        input_names=["header", "tok_ints", "tok_feats", "cand_ints", "cand_feats", "content_feats"],
        output_names=["cand_logits", "state_value"],
        dynamic_axes={
            "tok_ints": {0: "N_records"},
            "tok_feats": {0: "N_records"},
            "cand_ints": {0: "N_candidates"},
            "cand_feats": {0: "N_candidates"},
            "cand_logits": {0: "N_candidates"},
            "content_feats": {0: "N_vocab"},
        },
    )
    onnx.checker.check_model(str(onnx_fp32_path))
    _assert_no_baked_content(onnx_fp32_path)

    convert_weights_to_fp16_storage(onnx_fp32_path, onnx_fp16_path)
    _assert_no_baked_content(onnx_fp16_path)

    fp32_outputs, fp32_load_ms, fp32_p50_ms = _benchmark_ort_session(onnx_fp32_path, frames, tok_cols, cand_cols, content_tbl)
    fp16_outputs, fp16_load_ms, fp16_p50_ms = _benchmark_ort_session(onnx_fp16_path, frames, tok_cols, cand_cols, content_tbl)

    max_logit_diff = 0.0
    max_val_diff = 0.0
    max_wrap_diff = 0.0
    top1_matches = 0
    fp16_max_logit_diff = 0.0
    fp16_max_val_diff = 0.0
    fp16_top1_matches = 0
    old_baked_top1_matches = 0
    old_baked_max_logit_diff = 0.0

    t_content = torch.from_numpy(content_tbl)
    for fi, f in enumerate(frames):
        obs_for_net = f
        if f.tok_feats.shape[1] < 22 and (net.cfg.obs_v27 or net.cfg.obs_v29):
            obs_for_net = Obs(
                header=f.header,
                tok_ints=f.tok_ints,
                tok_feats=np.pad(f.tok_feats, ((0, 0), (0, 22 - f.tok_feats.shape[1]))),
                tok_priv=f.tok_priv,
                cand_ints=f.cand_ints,
                cand_feats=f.cand_feats,
            )
        b = collate_ragged(Ragged.from_obs([obs_for_net], mode=np.array([MODE_RUN], dtype=np.int64)), attend=False).to("cpu")
        with torch.inference_mode():
            ref_logits, ref_val = net.forward_infer(b)
            ref_lg_np = ref_logits[0, : f.num_actions].cpu().numpy()
            ref_v_np = ref_val[0].cpu().numpy().reshape(1)

            t_hdr = torch.from_numpy(f.header.astype(np.int64))
            t_ti = torch.from_numpy(f.tok_ints.astype(np.int64))
            t_tf = torch.from_numpy(f.tok_feats[:, :tok_cols].astype(np.float32))
            t_ci = torch.from_numpy(f.cand_ints.astype(np.int64))
            t_cf = torch.from_numpy(f.cand_feats[:, :cand_cols].astype(np.float32))
            w_lg, w_val = macro_net(t_hdr, t_ti, t_tf, t_ci, t_cf, t_content)

        ort_lg, ort_val = fp32_outputs[fi]
        fp16_lg, fp16_val = fp16_outputs[fi]

        max_wrap_diff = max(max_wrap_diff, float(np.max(np.abs(w_lg.numpy() - ref_lg_np))))
        max_logit_diff = max(max_logit_diff, float(np.max(np.abs(ort_lg - ref_lg_np))))
        max_val_diff = max(max_val_diff, float(np.max(np.abs(ort_val - ref_v_np))))
        if int(np.argmax(ort_lg)) == int(np.argmax(ref_lg_np)):
            top1_matches += 1

        fp16_max_logit_diff = max(fp16_max_logit_diff, float(np.max(np.abs(fp16_lg - ref_lg_np))))
        fp16_max_val_diff = max(fp16_max_val_diff, float(np.max(np.abs(fp16_val - ref_v_np))))
        if int(np.argmax(fp16_lg)) == int(np.argmax(ref_lg_np)):
            fp16_top1_matches += 1

        if old_baked_outputs is not None:
            old_lg, _ = old_baked_outputs[fi]
            old_baked_max_logit_diff = max(old_baked_max_logit_diff, float(np.max(np.abs(ort_lg - old_lg))))
            if int(np.argmax(ort_lg)) == int(np.argmax(old_lg)):
                old_baked_top1_matches += 1

    # Vocab + aliases export
    vset = set(vocab)
    aliases: dict[str, str] = {}
    alias_path = REF_ROOT / "engine" / "catalog" / "aliases.txt"
    if alias_path.exists():
        for raw in alias_path.read_text(encoding="utf-8").splitlines():
            line = raw.split("#")[0].strip()
            if not line:
                continue
            parts = line.split()
            if len(parts) == 2 and parts[1] in vset:
                aliases[parts[0]] = parts[1]
    for new_k, old_k in spec.get("extra_aliases", {}).items():
        if old_k in vset:
            aliases[new_k] = old_k

    vocab_doc = {
        "character": char_u,
        "vocab_size_capacity": int(net.cfg.vocab_size),
        "vocab_n": vocab_n,
        "catalog_version": cat_ver,
        "pad_id": 0,
        "unk_id": 1,
        "keys": vocab,
        "aliases": aliases,
    }
    vocab_path = out_dir / f"vocab_{char_u.lower()}_v{obs_fmt}.json"
    vocab_path.write_text(json.dumps(vocab_doc, ensure_ascii=False, indent=2), encoding="utf-8")

    # Content names alignment record
    ckpt_content_names = blob.get("content_names")
    if ckpt_content_names:
        ckpt_cnames = list(ckpt_content_names)
    else:
        ckpt_cnames = []
    ckpt_sha256 = hashlib.sha256(ckpt_path.read_bytes()).hexdigest()
    onnx_sha256 = hashlib.sha256(onnx_fp32_path.read_bytes()).hexdigest()
    onnx_fp16_sha256 = hashlib.sha256(onnx_fp16_path.read_bytes()).hexdigest()
    graph = onnx.load(str(onnx_fp32_path)).graph
    meta_doc = {
        "character": char_u,
        "checkpoint_file": ckpt_path.name,
        "checkpoint_sha256": ckpt_sha256,
        "checkpoint_version": int(blob["version"]),
        "total_training_steps": int(blob.get("total_steps") or 0),
        "obs_format": obs_fmt,
        "tok_feats_cols": tok_cols,
        "cand_feats_cols": cand_cols,
        "catalog_version": cat_ver,
        "vocab_size": int(net.cfg.vocab_size),
        "vocab_n": vocab_n,
        "content_proj_in_cols": int(macro_net.content_in_cols),
        "content_enchant": bool(macro_net.content_enchant),
        "content_upgrade": bool(macro_net.content_upgrade),
        "has_baked_content": False,
        "content_names_count": len(net.content_names),
        "content_names": list(net.content_names),
        "model_config": blob["config"]["model"],
        "hl_beta": float(blob["state"].get("hl_beta", 0.0)),
        "onnx_fp32_file": onnx_fp32_path.name,
        "onnx_fp32_sha256": onnx_sha256,
        "onnx_fp32_size_bytes": onnx_fp32_path.stat().st_size,
        "onnx_fp16_file": onnx_fp16_path.name,
        "onnx_fp16_sha256": onnx_fp16_sha256,
        "onnx_fp16_size_bytes": onnx_fp16_path.stat().st_size,
        "onnx_opset": opset,
        "onnx_node_count": len(graph.node),
        "vocab_file": vocab_path.name,
        "parity": {
            "num_frames": len(frames),
            "wrapper_max_abs_logit_diff": max_wrap_diff,
            "ort_fp32_max_abs_logit_diff": max_logit_diff,
            "ort_fp32_max_abs_value_diff": max_val_diff,
            "top1_agreement": top1_matches / len(frames),
            "top1_matches": top1_matches,
            "fp32_load_ms": round(fp32_load_ms, 2),
            "fp32_p50_ms": round(fp32_p50_ms, 3),
            "fp16_top1_matches": fp16_top1_matches,
            "fp16_top1_agreement": fp16_top1_matches / len(frames),
            "fp16_max_abs_logit_diff": fp16_max_logit_diff,
            "fp16_max_abs_value_diff": fp16_max_val_diff,
            "fp16_load_ms": round(fp16_load_ms, 2),
            "fp16_p50_ms": round(fp16_p50_ms, 3),
            "old_baked_compared": old_baked_outputs is not None,
            "old_baked_top1_matches": old_baked_top1_matches if old_baked_outputs is not None else len(frames),
            "old_baked_max_abs_logit_diff": old_baked_max_logit_diff if old_baked_outputs is not None else 0.0,
        },
    }
    meta_path = out_dir / f"{stem}_meta.json"
    meta_path.write_text(json.dumps(meta_doc, ensure_ascii=False, indent=2), encoding="utf-8")
    return meta_doc


def export_macro_assets(
    ckpt_path: Path = DEFAULT_CKPT,
    out_dir: Path = OUT_DIR,
    parity_frames: int = 64,
    opset: int = 17,
) -> dict[str, Any]:
    """Backwards-compatible IRONCLAD single-character helper imported by test_5_247.py."""
    return export_macro_assets_for_char("IRONCLAD", ckpt_path=ckpt_path, out_dir=out_dir, parity_frames=parity_frames, opset=opset)


def main() -> None:
    parser = argparse.ArgumentParser(description="Export AlphaDefect macro-only FP32 ONNX models")
    parser.add_argument(
        "--char",
        nargs="+",
        default=["IRONCLAD"],
        help="Character key(s) or ALL (DEFECT REGENT SILENT FOOL IRONCLAD NECROBINDER)",
    )
    parser.add_argument("--ckpt", type=Path, default=None)
    parser.add_argument("--out-dir", type=Path, default=OUT_DIR)
    parser.add_argument("--parity-frames", type=int, default=36)
    parser.add_argument("--opset", type=int, default=17)
    args = parser.parse_args()

    chars = list(CHAR_SPECS.keys()) if any(c.upper() == "ALL" for c in args.char) else [c.upper() for c in args.char]
    if args.ckpt is not None and len(chars) != 1:
        raise ValueError("--ckpt can only be supplied for a single --char")

    failed = False
    for ch in chars:
        meta = export_macro_assets_for_char(
            ch, ckpt_path=args.ckpt, out_dir=args.out_dir, parity_frames=args.parity_frames, opset=args.opset
        )
        p = meta["parity"]
        print(
            f"[EXPORT OK] {ch}: {args.out_dir / meta['onnx_fp32_file']} "
            f"({meta['onnx_fp32_size_bytes'] / (1024*1024):.2f} MB, {meta['onnx_node_count']} nodes, fmt={meta['obs_format']}, hl_beta={meta['hl_beta']})"
        )
        print(
            f"[PARITY {ch}] FP32: {p['top1_matches']}/{p['num_frames']} ({p['top1_agreement']*100:.2f}%), "
            f"max_logit_diff={p['ort_fp32_max_abs_logit_diff']:.3e}, load={p['fp32_load_ms']}ms, p50={p['fp32_p50_ms']}ms | "
            f"FP16 ({meta['onnx_fp16_size_bytes']/(1024*1024):.2f} MB): {p['fp16_top1_matches']}/{p['num_frames']} ({p['fp16_top1_agreement']*100:.2f}%), "
            f"max_logit_diff={p['fp16_max_abs_logit_diff']:.3e}, load={p['fp16_load_ms']}ms, p50={p['fp16_p50_ms']}ms | "
            f"vs_old_baked={p['old_baked_top1_matches']}/{p['num_frames']} (diff={p['old_baked_max_abs_logit_diff']:.3e})"
        )
        if p["ort_fp32_max_abs_logit_diff"] >= 5e-4 or p["ort_fp32_max_abs_value_diff"] >= 5e-4 or p["top1_matches"] != p["num_frames"] or p["fp16_top1_matches"] != p["num_frames"]:
            failed = True
    if failed:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
