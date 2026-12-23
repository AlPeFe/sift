---
license: other
license_name: mixed-apache-2.0-mit-openrail
tags:
  - onnx
  - image-classification
  - nsfw-detection
  - anime
  - manga
  - cpu-optimized
  - sift
pipeline_tag: image-classification
---

# Sift Stripped ONNX Vision Models

Compact, graph-stripped, batch-1 specialized ONNX vision models prepared for **[Sift](https://github.com/AlPeFe/sift)** — a local, offline, ultra-fast `.NET 11` NativeAOT file organizer.

All 4 models share a **single uniform I/O contract** so an image only needs to be decoded, resized, and normalized **once** per file:

- **Input:** `"image"` — `float32[1, 3, 384, 384]` (`NCHW`, `RGB`, normalized `(px / 255.0 - 0.5) / 0.5` → `[-1, 1]`)
- **Output:** `"probs"` — `float32[1, N]` (post-`Softmax` probabilities fused into the graph)
- **Optimizations applied** (reproducible via `tools/strip_models.py` in `AlPeFe/sift`):
  - Static batch-1 shape specialization (`[1, 3, 384, 384]`)
  - Metadata, docstrings, and unused initializers stripped
  - Offline ONNX Runtime extended graph fusion (`Conv+BN`, `FusedConv`, `MatMul+Add`)
  - FP16 weight compression on `Conv`/`FusedConv`/`MatMul`/`Gemm` weights (`-49.3%` total size, `< 0.16%` max probability drift vs upstream FP32)
  - Full SHA-256 checksums published in `manifest.json` and verified fail-closed at runtime

## Included Models (37.0 MB total vs 72.9 MB upstream)

| File | Role | Labels | Upstream | Stripped | CPU Latency | Max Drift | Upstream Source & License |
|---|---|---|---:|---:|---:|---:|---|
| `anime_real.onnx` | 2D/Anime vs Real Photo router | `anime`, `real` | 16.82 MB | **8.48 MB** | ~2.8 ms | `0.00094` | [`deepghs/anime_real_cls`](https://huggingface.co/deepghs/anime_real_cls) (`mobilenetv3_v1.4_dist`) — OpenRAIL |
| `anime_cls.onnx` | 2D style / manga / UI classifier | `3d`, `bangumi`, `comic`, `illustration`, `not_painting` | 16.84 MB | **8.49 MB** | ~2.7 ms | `0.00158` | [`deepghs/anime_classification`](https://huggingface.co/deepghs/anime_classification) (`mobilenetv3_v1.5_dist`) — OpenRAIL |
| `anime_rating.onnx` | 2D / anime / manga safety tiers | `safe`, `r15`, `r18` | 16.83 MB | **8.48 MB** | ~3.3 ms | `0.00063` | [`deepghs/anime_rating`](https://huggingface.co/deepghs/anime_rating) (`mobilenetv3_v1_pruned_ls0.1`) — MIT |
| `nsfw_general.onnx` | Real & general NSFW detector | `nsfw`, `safe` | 22.45 MB | **11.56 MB** | ~15.8 ms | `0.00033` | [`Marqo/nsfw-image-detection-384`](https://huggingface.co/Marqo/nsfw-image-detection-384) via [`KanariKanaru/nsfw-image-detection-384-onnx`](https://huggingface.co/KanariKanaru/nsfw-image-detection-384-onnx) — Apache-2.0 |

## Verification & Integrity

Every model file is listed in `manifest.json` with its exact SHA-256 digest. Sift verifies checksums fail-closed before loading any model into ONNX Runtime.

## Attribution & Licenses

These artifacts are graph-optimized/compressed derivatives of the upstream models linked above. Please respect each upstream model's respective license (Apache-2.0 for Marqo, MIT for `anime_rating`, OpenRAIL for `anime_real_cls` and `anime_classification`).
