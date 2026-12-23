#!/usr/bin/env -S uv run --script
# /// script
# requires-python = ">=3.11"
# dependencies = [
#   "onnx>=1.17.0",
#   "onnxruntime>=1.20.0",
#   "numpy>=1.26.0",
#   "pillow>=10.0.0",
#   "requests>=2.32.0",
# ]
# ///
"""
Sift ONNX Model Stripper & Specializer.

Downloads upstream ONNX vision models, inspects their exact input/output graphs,
strips them specifically for Sift's batch-1 384x384 CPU classification pipeline:
  1. Static shape specialization: freezes dynamic batch/spatial dims to [1, 3, 384, 384]
  2. Uniform I/O contract: renames input -> "image", output -> "probs"
  3. Graph surgery: appends Softmax(axis=1) if the upstream model outputs raw logits
  4. Metadata & dead-node stripping: removes docstrings, metadata_props, unused initializers
  5. Offline ORT graph optimization (constant folding, Conv+BN fusion, MatMul+Add fusion)
  6. Precision evaluation (FP32-opt vs Dynamic INT8/QUInt8) with empirical drift & latency
     verification on real test images before selecting the optimal stripped artifact.
"""

from __future__ import annotations

import hashlib
import json
import os
import sys
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Tuple

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper, shape_inference
import onnxruntime as ort
from onnxruntime.quantization import QuantType, quantize_dynamic
from PIL import Image
import requests


@dataclass(frozen=True)
class ModelSpec:
    key: str
    description: str
    url: str
    labels: Tuple[str, ...]
    input_size: int = 384
    # Candidate quantization modes to benchmark; best passing drift threshold wins.
    max_allowed_drift: float = 0.035


MODELS: List[ModelSpec] = [
    ModelSpec(
        key="anime_real",
        description="Anime/2D vs Real Photo router (DeepGHS mobilenetv3_v1.4_dist)",
        url="https://huggingface.co/deepghs/anime_real_cls/resolve/main/mobilenetv3_v1.4_dist/model.onnx",
        labels=("anime", "real"),
    ),
    ModelSpec(
        key="anime_cls",
        description="2D style classifier: 3d, bangumi, comic (manga), illustration, not_painting (DeepGHS mobilenetv3_v1.5_dist)",
        url="https://huggingface.co/deepghs/anime_classification/resolve/main/mobilenetv3_v1.5_dist/model.onnx",
        labels=("3d", "bangumi", "comic", "illustration", "not_painting"),
    ),
    ModelSpec(
        key="anime_rating",
        description="2D/Anime/Manga safety classifier: safe, r15, r18 (DeepGHS mobilenetv3_v1_pruned_ls0.1)",
        url="https://huggingface.co/deepghs/anime_rating/resolve/main/mobilenetv3_v1_pruned_ls0.1/model.onnx",
        labels=("safe", "r15", "r18"),
    ),
    ModelSpec(
        key="nsfw_general",
        description="Real + general NSFW classifier: nsfw, safe (Marqo vit_tiny_patch16_384)",
        url="https://huggingface.co/KanariKanaru/nsfw-image-detection-384-onnx/resolve/main/model.onnx",
        labels=("nsfw", "safe"),
    ),
]

# Small set of safe public reference images (diverse textures: photo, anime/diagram, B&W comic-like)
# plus deterministic synthetic probes so accuracy drift verification works reliably offline/online.
PROBE_URLS = [
    ("beignets_photo", "https://huggingface.co/datasets/huggingface/documentation-images/resolve/main/beignets-task-guide.png"),
    ("anime_plot", "https://huggingface.co/deepghs/anime_real_cls/resolve/main/mobilenetv3_v1.4_dist/plot_sample_anime.png"),
    ("real_plot", "https://huggingface.co/deepghs/anime_real_cls/resolve/main/mobilenetv3_v1.4_dist/plot_sample_real.png"),
    ("comic_plot", "https://huggingface.co/deepghs/anime_classification/resolve/main/mobilenetv3_v1.5_dist/plot_sample_comic.png"),
]


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def download_file(url: str, dest: Path) -> None:
    if dest.exists() and dest.stat().st_size > 0:
        return
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp = dest.with_suffix(dest.suffix + ".part")
    print(f"  Downloading {url} -> {dest.name} ...")
    with requests.get(url, stream=True, timeout=120) as r:
        r.raise_for_status()
        with tmp.open("wb") as f:
            for chunk in r.iter_content(chunk_size=1 << 20):
                if chunk:
                    f.write(chunk)
    tmp.replace(dest)


def preprocess_image(img: Image.Image, size: int = 384) -> np.ndarray:
    img = img.convert("RGB").resize((size, size), Image.Resampling.BILINEAR)
    arr = np.asarray(img, dtype=np.float32) * (2.0 / 255.0) - 1.0
    arr = np.transpose(arr, (2, 0, 1))
    return np.expand_dims(arr, axis=0).astype(np.float32, copy=False)


def build_probes(cache_dir: Path) -> List[Tuple[str, np.ndarray]]:
    probes: List[Tuple[str, np.ndarray]] = []
    probe_dir = cache_dir / "probes"
    probe_dir.mkdir(parents=True, exist_ok=True)

    for name, url in PROBE_URLS:
        p = probe_dir / f"{name}.png"
        try:
            download_file(url, p)
            with Image.open(p) as img:
                probes.append((name, preprocess_image(img)))
        except Exception as exc:
            print(f"  [warn] could not fetch probe {name}: {exc}")

    # Deterministic synthetic probes (B&W high-contrast manga-like grid, smooth gradient, noise)
    rng = np.random.default_rng(42)
    bw = np.zeros((384, 384, 3), dtype=np.uint8)
    bw[::16, :] = 255
    bw[:, ::24] = 255
    bw[40:180, 40:180] = 230
    bw[200:340, 100:300] = 40
    probes.append(("synth_bw_panels", preprocess_image(Image.fromarray(bw))))

    grad = np.zeros((384, 384, 3), dtype=np.uint8)
    grad[:, :, 0] = np.linspace(0, 255, 384, dtype=np.uint8)[None, :]
    grad[:, :, 1] = np.linspace(255, 0, 384, dtype=np.uint8)[:, None]
    grad[:, :, 2] = 128
    probes.append(("synth_gradient", preprocess_image(Image.fromarray(grad))))

    noise = rng.integers(0, 256, size=(384, 384, 3), dtype=np.uint8)
    probes.append(("synth_noise", preprocess_image(Image.fromarray(noise))))
    return probes


def make_session(model_path: Path, threads: int = 4) -> ort.InferenceSession:
    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    opts.intra_op_num_threads = threads
    opts.inter_op_num_threads = 1
    opts.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    opts.add_session_config_entry("session.intra_op.allow_spinning", "0")
    return ort.InferenceSession(str(model_path), sess_options=opts, providers=["CPUExecutionProvider"])


def softmax(x: np.ndarray) -> np.ndarray:
    x = x - np.max(x, axis=-1, keepdims=True)
    e = np.exp(x)
    return e / np.sum(e, axis=-1, keepdims=True)


def run_probes(model_path: Path, probes: List[Tuple[str, np.ndarray]], apply_softmax_if_logits: bool) -> Tuple[List[np.ndarray], float]:
    sess = make_session(model_path)
    in_name = sess.get_inputs()[0].name
    out_name = sess.get_outputs()[0].name

    # Warmup
    _ = sess.run([out_name], {in_name: probes[0][1]})

    outputs: List[np.ndarray] = []
    for _, tensor in probes:
        y = sess.run([out_name], {in_name: tensor})[0]
        if apply_softmax_if_logits:
            if float(np.min(y)) < -1e-4 or float(np.max(y)) > 1.0001 or abs(float(np.sum(y)) - 1.0) > 1e-3:
                y = softmax(y)
        outputs.append(y.reshape(-1))

    # Latency measurement (median of 30 runs on probe 0 to avoid CPU boost jitter)
    samples_ms = []
    for _ in range(30):
        t0 = time.perf_counter()
        _ = sess.run([out_name], {in_name: probes[0][1]})
        samples_ms.append((time.perf_counter() - t0) * 1000.0)
    median_ms = float(np.median(samples_ms))
    return outputs, median_ms


def strip_and_specialize_graph(raw_path: Path, clean_fp32_path: Path, spec: ModelSpec, probes: List[Tuple[str, np.ndarray]]) -> Dict:
    model = onnx.load(str(raw_path))
    graph = model.graph

    assert len(graph.input) >= 1, "Expected at least 1 input"
    assert len(graph.output) >= 1, "Expected at least 1 output"

    # Identify actual graph input (ignore initializers listed as inputs in older opsets)
    init_names = {init.name for init in graph.initializer}
    real_inputs = [i for i in graph.input if i.name not in init_names]
    assert len(real_inputs) == 1, f"Expected 1 real input, got {len(real_inputs)}"

    orig_in_name = real_inputs[0].name
    orig_out_name = graph.output[0].name

    # Check whether upstream model outputs logits or probabilities
    orig_sess = make_session(raw_path)
    sample_out = orig_sess.run([orig_out_name], {orig_in_name: probes[0][1]})[0]
    is_already_probs = (
        float(np.min(sample_out)) >= -1e-4
        and float(np.max(sample_out)) <= 1.0001
        and abs(float(np.sum(sample_out)) - 1.0) <= 1e-3
    )

    # 1 & 2. Replace graph.input with a clean static [1, 3, H, W] input named "image"
    del graph.input[:]
    clean_input = helper.make_tensor_value_info(
        "image", TensorProto.FLOAT, [1, 3, spec.input_size, spec.input_size]
    )
    graph.input.append(clean_input)

    if orig_in_name != "image":
        for node in graph.node:
            for idx, name in enumerate(node.input):
                if name == orig_in_name:
                    node.input[idx] = "image"

    # 3. Keep only primary output; fuse Softmax if upstream outputs raw logits
    primary_out = graph.output[0]
    del graph.output[:]

    if not is_already_probs:
        softmax_node = helper.make_node(
            "Softmax",
            inputs=[orig_out_name],
            outputs=["probs"],
            name="sift_fused_softmax",
            axis=1,
        )
        graph.node.append(softmax_node)
        new_out = helper.make_tensor_value_info(
            "probs", TensorProto.FLOAT, [1, len(spec.labels)]
        )
        graph.output.append(new_out)
    else:
        if orig_out_name != "probs":
            for node in graph.node:
                for idx, name in enumerate(node.output):
                    if name == orig_out_name:
                        node.output[idx] = "probs"
                for idx, name in enumerate(node.input):
                    if name == orig_out_name:
                        node.input[idx] = "probs"
        new_out = helper.make_tensor_value_info(
            "probs", TensorProto.FLOAT, [1, len(spec.labels)]
        )
        graph.output.append(new_out)

    # 4. Strip metadata, docstrings, unused value_info, unused initializers
    model.doc_string = ""
    model.producer_name = "sift-stripper"
    model.producer_version = "1.0"
    model.domain = ""
    del model.metadata_props[:]
    graph.doc_string = ""
    del graph.value_info[:]

    for node in graph.node:
        node.doc_string = ""

    # Prune dead initializers not referenced by any node
    used_tensors = set()
    for node in graph.node:
        used_tensors.update(node.input)
    kept_inits = [init for init in graph.initializer if init.name in used_tensors]
    pruned_init_count = len(graph.initializer) - len(kept_inits)
    del graph.initializer[:]
    graph.initializer.extend(kept_inits)

    # Run shape inference so ORT optimizer has static shapes everywhere
    try:
        model = shape_inference.infer_shapes(model)
    except Exception as exc:
        print(f"  [warn] shape_inference skipped for {spec.key}: {exc}")

    # Save pre-opt stripped model
    tmp_preopt = clean_fp32_path.with_suffix(".preopt.onnx")
    onnx.save(model, str(tmp_preopt))

    # 5. Offline ORT graph optimization (basic/extended -> portable across CPUs)
    # Note: ORT_ENABLE_EXTENDED performs Conv+BN, MatMul+Add, Gelu/LayerNorm fusions
    # without locking weights to one microarchitecture layout (still portable + fast).
    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_EXTENDED
    opts.optimized_model_filepath = str(clean_fp32_path)
    _ = ort.InferenceSession(str(tmp_preopt), sess_options=opts, providers=["CPUExecutionProvider"])
    tmp_preopt.unlink(missing_ok=True)

    # Re-strip metadata/value_info added by ORT serializer
    opt_model = onnx.load(str(clean_fp32_path))
    opt_model.doc_string = ""
    opt_model.graph.doc_string = ""
    del opt_model.metadata_props[:]
    for n in opt_model.graph.node:
        n.doc_string = ""
    onnx.save(opt_model, str(clean_fp32_path))

    return {
        "upstream_was_probs": is_already_probs,
        "fused_softmax": not is_already_probs,
        "pruned_initializers": pruned_init_count,
        "node_count_before": len(onnx.load(str(raw_path)).graph.node),
        "node_count_after_opt": len(opt_model.graph.node),
    }


def make_fp16_weights_only(fp32_path: Path, fp16_path: Path) -> bool:
    """
    Convert large FP32 constant initializers (>= 256 elements) used by Conv/MatMul/Gemm
    to FP16 with a lightweight Cast->FP32 node (cuts disk size in half with near-zero drift,
    and keeps full FP32 accumulation on CPU).
    """
    model = onnx.load(str(fp32_path))
    graph = model.graph

    # Find tensor names consumed by Conv/MatMul/Gemm (including ORT fused ops) as weights
    weight_consumers = set()
    weight_ops = ("Conv", "FusedConv", "MatMul", "FusedMatMul", "Gemm", "FusedGemm", "Attention")
    for node in graph.node:
        if node.op_type in weight_ops and len(node.input) >= 2:
            weight_consumers.add(node.input[1])

    new_inits = []
    cast_nodes = []
    converted = 0

    for init in graph.initializer:
        if init.name in weight_consumers and init.data_type == TensorProto.FLOAT:
            arr = numpy_helper.to_array(init)
            if arr.size >= 256:
                arr16 = arr.astype(np.float16)
                fp16_name = init.name + "_f16"
                new_inits.append(numpy_helper.from_array(arr16, name=fp16_name))
                cast_nodes.append(
                    helper.make_node(
                        "Cast",
                        inputs=[fp16_name],
                        outputs=[init.name],
                        name=f"cast_{converted}",
                        to=TensorProto.FLOAT,
                    )
                )
                converted += 1
                continue
        new_inits.append(init)

    if converted == 0:
        return False

    del graph.initializer[:]
    graph.initializer.extend(new_inits)
    existing_nodes = list(graph.node)
    del graph.node[:]
    graph.node.extend(cast_nodes)
    graph.node.extend(existing_nodes)

    onnx.save(model, str(fp16_path))
    return True


def main() -> int:
    root = Path(__file__).resolve().parent.parent
    raw_dir = root / ".cache" / "raw_models"
    out_dir = root / "models"
    raw_dir.mkdir(parents=True, exist_ok=True)
    out_dir.mkdir(parents=True, exist_ok=True)

    print("== Building verification probes ==")
    probes = build_probes(root / ".cache")
    print(f"  Loaded {len(probes)} probes: {[p[0] for p in probes]}")

    manifest = {
        "schemaVersion": 1,
        "input": {
            "name": "image",
            "width": 384,
            "height": 384,
            "layout": "NCHW",
            "dtype": "float32",
            "color": "RGB",
            "mean": [0.5, 0.5, 0.5],
            "std": [0.5, 0.5, 0.5],
        },
        "output": {
            "name": "probs",
            "isSoftmaxed": True,
        },
        "models": {},
    }

    total_raw_bytes = 0
    total_final_bytes = 0

    for spec in MODELS:
        print(f"\n== Processing {spec.key} ==")
        raw_path = raw_dir / f"{spec.key}.raw.onnx"
        download_file(spec.url, raw_path)
        raw_size = raw_path.stat().st_size
        total_raw_bytes += raw_size

        # Baseline reference outputs & latency
        ref_outputs, ref_ms = run_probes(raw_path, probes, apply_softmax_if_logits=True)
        print(f"  Upstream FP32 : {raw_size / 1e6:6.2f} MB | {ref_ms:6.2f} ms/img")

        # 1. Stripped + optimized FP32
        fp32_opt = raw_dir / f"{spec.key}.stripped.fp32.onnx"
        surgery_info = strip_and_specialize_graph(raw_path, fp32_opt, spec, probes)
        opt_outputs, opt_ms = run_probes(fp32_opt, probes, apply_softmax_if_logits=False)
        opt_drift = max(float(np.max(np.abs(a - b))) for a, b in zip(ref_outputs, opt_outputs))
        opt_size = fp32_opt.stat().st_size
        print(
            f"  Stripped FP32 : {opt_size / 1e6:6.2f} MB | {opt_ms:6.2f} ms/img | max_drift={opt_drift:.6f} "
            f"| nodes {surgery_info['node_count_before']}->{surgery_info['node_count_after_opt']}"
        )

        candidates: List[Tuple[str, Path, int, float, float]] = [
            ("fp32_stripped", fp32_opt, opt_size, opt_ms, opt_drift)
        ]

        # 2. Dynamic INT8 quantization (MatMul + Gemm; safe & fast on AVX-512 VNNI)
        int8_path = raw_dir / f"{spec.key}.stripped.int8.onnx"
        try:
            quantize_dynamic(
                model_input=str(fp32_opt),
                model_output=str(int8_path),
                weight_type=QuantType.QUInt8,
                op_types_to_quantize=["MatMul", "Gemm"],
                extra_options={"WeightSymmetric": False},
            )
            q_outputs, q_ms = run_probes(int8_path, probes, apply_softmax_if_logits=False)
            q_drift = max(float(np.max(np.abs(a - b))) for a, b in zip(ref_outputs, q_outputs))
            q_size = int8_path.stat().st_size
            print(f"  Dynamic INT8  : {q_size / 1e6:6.2f} MB | {q_ms:6.2f} ms/img | max_drift={q_drift:.6f}")
            candidates.append(("int8_dynamic", int8_path, q_size, q_ms, q_drift))
        except Exception as exc:
            print(f"  [warn] INT8 MatMul/Gemm failed: {exc}")

        # 3. Full Dynamic INT8 (including Conv if beneficial)
        int8_full_path = raw_dir / f"{spec.key}.stripped.int8conv.onnx"
        try:
            quantize_dynamic(
                model_input=str(fp32_opt),
                model_output=str(int8_full_path),
                weight_type=QuantType.QUInt8,
                op_types_to_quantize=["Conv", "MatMul", "Gemm"],
            )
            qf_outputs, qf_ms = run_probes(int8_full_path, probes, apply_softmax_if_logits=False)
            qf_drift = max(float(np.max(np.abs(a - b))) for a, b in zip(ref_outputs, qf_outputs))
            qf_size = int8_full_path.stat().st_size
            print(f"  Full INT8+Conv: {qf_size / 1e6:6.2f} MB | {qf_ms:6.2f} ms/img | max_drift={qf_drift:.6f}")
            candidates.append(("int8_conv_dynamic", int8_full_path, qf_size, qf_ms, qf_drift))
        except Exception as exc:
            print(f"  [warn] Full INT8+Conv failed: {exc}")

        # 4. FP16-compressed weights (halves size with <0.001 drift, great for Conv-heavy MobileNetV3)
        fp16w_path = raw_dir / f"{spec.key}.stripped.fp16w.onnx"
        try:
            if make_fp16_weights_only(fp32_opt, fp16w_path):
                f16_outputs, f16_ms = run_probes(fp16w_path, probes, apply_softmax_if_logits=False)
                f16_drift = max(float(np.max(np.abs(a - b))) for a, b in zip(ref_outputs, f16_outputs))
                f16_size = fp16w_path.stat().st_size
                print(f"  FP16 Weights  : {f16_size / 1e6:6.2f} MB | {f16_ms:6.2f} ms/img | max_drift={f16_drift:.6f}")
                candidates.append(("fp16_weights", fp16w_path, f16_size, f16_ms, f16_drift))
        except Exception as exc:
            print(f"  [warn] FP16 weights failed: {exc}")

        # Select Pareto-optimal passing candidate:
        # Must satisfy drift <= spec.max_allowed_drift; minimize weighted score of (latency * 0.65 + size * 0.35)
        passing = [c for c in candidates if c[4] <= spec.max_allowed_drift]
        if not passing:
            passing = [candidates[0]]

        def score(c: Tuple[str, Path, int, float, float]) -> float:
            _, _, sz, ms, _ = c
            return (ms / max(opt_ms, 0.1)) * 0.65 + (sz / max(opt_size, 1)) * 0.35

        best = min(passing, key=score)
        best_mode, best_path, best_size, best_ms, best_drift = best
        final_path = out_dir / f"{spec.key}.onnx"
        final_path.write_bytes(best_path.read_bytes())
        total_final_bytes += best_size

        print(
            f"  >>> SELECTED  : {best_mode} -> {final_path.name} "
            f"({best_size / 1e6:.2f} MB, -{(1 - best_size / raw_size) * 100:.1f}% size, "
            f"{best_ms:.2f} ms/img, max_drift={best_drift:.5f})"
        )

        manifest["models"][spec.key] = {
            "file": final_path.name,
            "sha256": sha256_file(final_path),
            "description": spec.description,
            "labels": list(spec.labels),
            "optimization": best_mode,
            "upstreamBytes": raw_size,
            "strippedBytes": best_size,
            "sizeReductionPct": round((1.0 - best_size / raw_size) * 100.0, 2),
            "upstreamLatencyMs": round(ref_ms, 2),
            "strippedLatencyMs": round(best_ms, 2),
            "maxProbDrift": round(best_drift, 6),
            "surgery": surgery_info,
        }

    manifest_path = out_dir / "manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print("\n== Summary ==")
    print(
        f"Total models size: {total_raw_bytes / 1e6:.2f} MB -> {total_final_bytes / 1e6:.2f} MB "
        f"(-{(1.0 - total_final_bytes / total_raw_bytes) * 100:.1f}%)"
    )
    print(f"Manifest written to: {manifest_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
