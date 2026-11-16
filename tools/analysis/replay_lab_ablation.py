"""Ablation table for the glove hand: GloveReplayLab runs with one part switched off at a time, scored against the hand-labelled
benchmark frames (the hand-model program's labels/benchmark/), so each part's contribution is measured on the same test set.

Usage: python replay_lab_ablation.py <lab_out_root> [python_folder]
  <lab_out_root>/<set>/<recording>/frames.csv, one <set> per configuration (e.g. full, no_pinch, ...), run on the 5 benchmark
  recordings: GloveReplayLab -labRec "<the 5 recordings>" -labEvery 0 -labSets "full|no_pinch:PinchWeight=0|..."
The benchmark labels are only used to SCORE here, never to tune.

Per set, pooled over all recordings:
  vs labels  - the SHOWN hand's 9 joints projected on the image vs the 9 labelled points, on the labelled glove frames: median px,
               PCK@0.1 and AUC (0 -> 0.5 palm lengths), as in benchmark_extra.py. A labelled frame where no glove hand is shown
               (lost) counts as wrong at every threshold. Also the raw solve (before smoothing).
  shown      - share of labelled glove frames where the glove hand is shown
  jitter     - shown wrist / thumb tip / index tip while the hand is still: distance to its own 0.4 s median (median mm) and
               distance travelled per second (mm/s), as in replay_lab_jitter.py
  lag        - shown point vs the raw solve's 0.4 s centred median while the hand moves (median mm)
  jumps      - shown wrist rotation steps > 25 degrees per minute (replay_lab_score.py)
  3D         - recordings with the second camera only: shown joints vs the joints triangulated from both cameras (median cm)
Writes <lab_out_root>/ablation.md and ablation.csv; the printed table is in Vietnamese.
"""
import csv
import json
import os
import sys

import numpy as np
import pandas as pd

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from replay_lab_jitter import centered_median  # noqa: E402
from replay_lab_score import qang, stereo_truth  # noqa: E402

THRESH = np.linspace(0.0, 0.5, 101)
TIPS = (0, 4, 8)
LABELS = {"full": "Đầy đủ", "no_pinch": "Bỏ luật pinch", "no_temporal": "Bỏ lực kéo về ảnh trước",
          "no_depthprior": "Bỏ gợi ý độ sâu của Quest", "no_poseprior": "Bỏ tư thế tay thường gặp",
          "no_euro": "Bỏ bộ lọc One Euro", "no_hold": "Bỏ 'dây giữ' khi tay đứng yên",
          "no_smooth": "Bỏ mọi bước làm mượt", "two_cams": "Dùng cả 2 camera"}


def load_labels(py_dir):
    labels = {}
    for line in open(os.path.join(py_dir, "labels", "benchmark", "test_labels.jsonl"), encoding="utf-8"):
        if line.strip():
            r = json.loads(line)
            labels[(r["recording"], r["frame"])] = r  # last line = final label
    return {k: (np.array(r["kpts"], float)[:9], np.array(r["visible"], int)[:9] > 0)
            for k, r in labels.items() if not r["skip"]}


def label_errors(d, rec, labels, prefix):
    """Per labelled frame of this recording: errors of its labelled points (px, palm lengths); inf where no glove hand is shown."""
    out = []
    rows = d.set_index("frame")
    for (r, f), (gt, vis) in labels.items():
        if r != rec:
            continue
        palm = max(float(np.linalg.norm(gt[0] - gt[5])), 1.0)
        if f not in rows.index or rows.at[f, "state"] == 2 or rows.at[f, "solved"] != 1:
            out.append((np.full(vis.sum(), np.inf), np.full(vis.sum(), np.inf)))
            continue
        uv = np.array([[rows.at[f, f"{prefix}u{i}"], rows.at[f, f"{prefix}v{i}"]] for i in range(9)])
        e = np.linalg.norm(uv - gt, axis=1)[vis]
        out.append((e, e / palm))
    return out


def motion(d):
    """Still jitter, still drift and moving lag of the shown wrist / thumb tip / index tip (mm), as replay_lab_jitter.py."""
    d = d[(d.solved == 1) & (d.sx0.abs() + d.sz0.abs() > 0)]
    t = d.t.values
    truth0 = centered_median(d[["rx0", "ry0", "rz0"]].values, t)
    speed = np.r_[0, np.linalg.norm(np.diff(truth0, axis=0), axis=1) / np.maximum(np.diff(t), 1e-3)]
    still, moving = speed < 0.08, speed > 0.15
    both = still[1:] & still[:-1]
    jit, lag, dist, dur = [], [], 0.0, 0.0
    for i in TIPS:
        raw = d[[f"rx{i}", f"ry{i}", f"rz{i}"]].values
        shown = d[[f"sx{i}", f"sy{i}", f"sz{i}"]].values
        jit.append(np.linalg.norm(shown - centered_median(shown, t), axis=1)[still] * 1000)
        lag.append(np.linalg.norm(shown - centered_median(raw, t), axis=1)[moving] * 1000)
        dist += np.linalg.norm(np.diff(shown, axis=0), axis=1)[both].sum() * 1000
        dur += np.diff(t)[both].sum()
    return np.concatenate(jit), np.concatenate(lag), dist, dur


def jumps(d):
    q = d[["dqx", "dqy", "dqz", "dqw"]].values
    steps = qang(q[1:], q[:-1])
    shown = d.state.values[1:] != 2
    return int(np.sum((steps > 25) & shown)), max(d.t.values[-1] - d.t.values[0], 1e-3) / 60


def stereo(d, rec_dir):
    truth = stereo_truth(rec_dir)
    errs = []
    for _, r in d[d.solved == 1].iterrows():
        T = truth.get(int(r["frame"]))
        if T is None:
            continue
        ok = ~np.isnan(T[:, 0])
        if ok.sum() >= 4:
            sh = np.array([[r[f"sx{i}"], r[f"sy{i}"], r[f"sz{i}"]] for i in range(9)])
            errs.append(np.linalg.norm(sh[ok] - T[ok], axis=1).mean() * 100)
    return errs


def summarize(errs):
    px = np.concatenate([e for e, _ in errs])
    en = np.concatenate([n for _, n in errs])
    pck = (en[None, :] <= THRESH[:, None]).mean(axis=1)
    return float(np.median(px)), float(np.mean(en < 0.1)), float(np.trapz(pck, THRESH) / THRESH[-1])


def main():
    root = sys.argv[1]
    py_dir = sys.argv[2] if len(sys.argv) > 2 else "D:/untitled folder 2/VR"
    labels = load_labels(py_dir)
    sets = [s for s in LABELS if os.path.isdir(os.path.join(root, s))]
    sets += sorted(s for s in os.listdir(root) if os.path.isdir(os.path.join(root, s)) and s not in sets)
    table = []
    for s in sets:
        shown_e, raw_e, jit, lag, s3d = [], [], [], [], []
        dist = dur = n_jump = minutes = 0.0
        n_frames = n_shown = 0
        for rec in sorted(os.listdir(os.path.join(root, s))):
            p = os.path.join(root, s, rec, "frames.csv")
            if not os.path.exists(p):
                continue
            d = pd.read_csv(p)
            se = label_errors(d, rec, labels, "s")
            shown_e += se
            raw_e += label_errors(d, rec, labels, "r")
            n_frames += len(se)
            n_shown += sum(bool(np.isfinite(e).all()) for e, _ in se)
            j, l, di, du = motion(d)
            jit.append(j)
            lag.append(l)
            dist, dur = dist + di, dur + du
            nj, mi = jumps(d)
            n_jump, minutes = n_jump + nj, minutes + mi
            s3d += stereo(d, os.path.join(py_dir, "recordings", rec))
        med, pck, auc = summarize(shown_e)
        rmed, rpck, rauc = summarize(raw_e)
        jit, lag = np.concatenate(jit), np.concatenate(lag)
        table.append({"set": s, "frames": n_frames, "med_px": med, "pck10": pck, "auc": auc,
                      "raw_med_px": rmed, "raw_pck10": rpck, "raw_auc": rauc, "shown": n_shown / max(n_frames, 1),
                      "jit_mm": float(np.median(jit)), "drift_mm_s": dist / max(dur, 1e-3), "lag_mm": float(np.median(lag)),
                      "jumps_min": n_jump / max(minutes, 1e-3),
                      "s3d_cm": float(np.median(s3d)) if s3d else float("nan"), "n3d": len(s3d)})

    with open(os.path.join(root, "ablation.csv"), "w", newline="", encoding="utf-8") as fh:
        w = csv.DictWriter(fh, fieldnames=list(table[0].keys()))
        w.writeheader()
        w.writerows(table)
    lines = [f"Tay ảo hiện ra so với nhãn người gán ({table[0]['frames']} khung có găng). "
             "Khung không hiện tay găng = sai ở mọi ngưỡng.", "",
             "| Cấu hình | Trung vị (px) ↓ | PCK@0.1 ↑ | AUC ↑ | Có hiện tay ↑ | Rung khi đứng yên (mm) ↓ | Trôi (mm/s) ↓ "
             "| Trễ khi di chuyển (mm) ↓ | Giật xoay >25° (/phút) ↓ | 3D (cm) ↓ |",
             "|---|---|---|---|---|---|---|---|---|---|"]
    for r in table:
        s3d = f"{r['s3d_cm']:.1f} (n={r['n3d']})" if r["n3d"] else "-"
        lines.append(f"| {LABELS.get(r['set'], r['set'])} | {r['med_px']:.1f} | {100 * r['pck10']:.0f}% | {r['auc']:.3f} | "
                     f"{100 * r['shown']:.0f}% | {r['jit_mm']:.1f} | {r['drift_mm_s']:.0f} | {r['lag_mm']:.1f} | "
                     f"{r['jumps_min']:.1f} | {s3d} |")
    lines += ["", "Lời giải thô (trước khi làm mượt): " + "; ".join(
        f"{LABELS.get(r['set'], r['set'])} {r['raw_med_px']:.1f} px / {100 * r['raw_pck10']:.0f}%" for r in table)]
    text = "\n".join(lines) + "\n"
    open(os.path.join(root, "ablation.md"), "w", encoding="utf-8").write(text)
    sys.stdout.reconfigure(encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
