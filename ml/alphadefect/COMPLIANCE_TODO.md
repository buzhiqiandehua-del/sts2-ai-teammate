# AlphaDefect Compliance Status (`COMPLIANCE_TODO.md`)

> Directives #5.248, #5.250 & #5.261 — Public Release Compliance **100% COMPLETED**

## Summary of Refactor (#5.261)

All 6 character AlphaDefect macro ONNX models have been re-exported without any pre-baked `baked_content` table (`has_baked_content = false` across all 6 models). Zero Mega Crit derived `catalog.json` tables or game entity attribute matrices are bundled in `ml/alphadefect/*.onnx`, `mods/AiTeammate/`, or release zips.

### Verified Clean Models (MIT-Licensed Weights Only)
1. **Dynamic `content_feats` + `content_proj`**:
   - Each ONNX model keeps only the MIT-licensed `content_proj.weight` (`[d, 1195]`) trained parameter and accepts dynamic `content_feats` (`float32[N_vocab, 1195]`) as its 6th input tensor.
   - `src/AlphaDefect/AlphaDefectContentExtractor.cs` ports `python/sts2rl/content.py` + `Catalog.cs` to reflect directly over the user's locally installed `sts2.dll` (`ModelDb._contentById`, `DynamicVars`, keywords, tags, card upgrades, and IL hook/command/model-ref signatures) once at startup and caches the computed feature matrix in memory.
2. **FP32 & FP16 Parity + CPU Latency Benchmarks (48 frames / char)**:
   - `DEFECT` (`fmt=19`): FP32 `66.37 MB` (`48/48`, `100.00%`, `max_logit_diff=1.454e-05`, `load=109.07ms`, `p50=5.685ms`) | **FP16 `33.25 MB`** (`48/48`, `100.00%`, `max_logit_diff=8.899e-03`, `load=133.76ms`, `p50=5.386ms`)
   - `REGENT` (`fmt=20`): FP32 `65.12 MB` (`48/48`, `100.00%`, `max_logit_diff=1.049e-05`, `load=102.77ms`, `p50=5.022ms`) | **FP16 `32.63 MB`** (`48/48`, `100.00%`, `max_logit_diff=7.509e-03`, `load=115.0ms`, `p50=5.368ms`)
   - `SILENT` (`fmt=23`): FP32 `65.12 MB` (`48/48`, `100.00%`, `max_logit_diff=1.068e-04`, `load=100.43ms`, `p50=5.06ms`) | **FP16 `32.63 MB`** (`48/48`, `100.00%`, `max_logit_diff=2.824e-02`, `load=121.6ms`, `p50=5.6ms`)
   - `FOOL` (`fmt=27`): FP32 `65.12 MB` (`48/48`, `100.00%`, `max_logit_diff=1.450e-04`, `load=100.38ms`, `p50=5.213ms`) | **FP16 `32.63 MB`** (`48/48`, `100.00%`, `max_logit_diff=2.249e-02`, `load=120.86ms`, `p50=5.575ms`)
   - `IRONCLAD` (`fmt=28`): FP32 `65.20 MB` (`48/48`, `100.00%`, `max_logit_diff=6.104e-05`, `load=137.02ms`, `p50=8.709ms`) | **FP16 `32.69 MB`** (`48/48`, `100.00%`, `max_logit_diff=4.357e-02`, `load=163.7ms`, `p50=9.578ms`)
   - `NECROBINDER` (`fmt=28`): FP32 `65.12 MB` (`48/48`, `100.00%`, `max_logit_diff=4.578e-05`, `load=101.72ms`, `p50=4.844ms`) | **FP16 `32.63 MB`** (`48/48`, `100.00%`, `max_logit_diff=2.210e-02`, `load=113.75ms`, `p50=5.127ms`)
   - **Result**: FP16 weight storage (`~196.46 MB` total vs `~392.05 MB` FP32) achieves **100.00% (288/288) Top-1 parity** with `5.1–9.6 ms` p50 CPU inference and is deployed by default (with FP32 optional fallback).

## Checklist
- [x] Runtime `sts2.dll` Dynamic Content Extractor (`src/AlphaDefect/AlphaDefectContentExtractor.cs`)
- [x] Re-export all 6 ONNX models keeping dynamic `content_proj` and stripping `baked_content` (`ml/alphadefect/export_macro_onnx.py`)
- [x] Verify ZERO `baked_content` tensors and ZERO `catalog.json` tables in `mods/AiTeammate/` and release artifacts
