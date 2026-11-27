"""Are the Quest's own finger poses of the GLOVED hand usable? From one glove_diag_*.csv with the qf* columns (build of 17/11/2026:
GloveWristStabilizer.RawFingerJoints, logged by FingerUDPReceiver; turn on Log Diagnostics).

Reference = our camera solve of the same moment (the glove hand of this project, 37/37 pinches on the benchmark): its RAW thumb-index
tip gap (tipgap_raw_mm) and its raw index angles (ra4..ra7). The Quest data (qf0..qf8 = thumb metacarpal, proximal, distal, tip,
index metacarpal, proximal, intermediate, distal, tip, in the Quest's joint space) is compared on frames where the camera sees the
glove (hstate 0) and the Quest tracks the hand (qvalid 1).

Measures, fixed BEFORE looking at the data (17/11/2026):
  confidence - share of those frames where the Quest marks the thumb / the index as high confidence
  pinch      - camera says PINCH when tipgap_raw_mm <= 15, OPEN when >= 40 (in between: dropped). Quest says pinch when its own
               thumb-index tip distance <= 2 cm. Recall / precision of the Quest against the camera, and the Quest tip distance
               (median) on camera-pinch and camera-open frames
  curl       - index curl = sum of the three bend angles of the index chain (proximal, intermediate, distal joints), Quest vs camera
               (ra5 + ra6 + ra7, the solver's flexion angles): Pearson r over the frames, and the share of frames where the two
               differ by more than 45 degrees
The printed report is in Vietnamese.

Usage:
  python tools/analysis/quest_finger_check.py glove_diag_xxx.csv [--from-rt SECONDS]   (--from-rt: only rows with rt >= SECONDS)
"""
import csv
import math
import sys

PINCH_MM, OPEN_MM, QUEST_PINCH_M = 15.0, 40.0, 0.02


def vec(r, i):
    return [float(r[f"qf{i}{a}"]) for a in "xyz"]


def sub(a, b):
    return [a[k] - b[k] for k in range(3)]


def norm(a):
    return math.sqrt(sum(x * x for x in a))


def bend(a, b, c):
    """Angle (degrees) between bone a->b and bone b->c: 0 = straight."""
    u, v = sub(b, a), sub(c, b)
    nu, nv = norm(u), norm(v)
    if nu < 1e-6 or nv < 1e-6:
        return float("nan")
    return math.degrees(math.acos(max(-1.0, min(1.0, sum(u[k] * v[k] for k in range(3)) / (nu * nv)))))


def median(v):
    v = sorted(v)
    return v[len(v) // 2] if v else float("nan")


def main(path, from_rt):
    rows = []
    with open(path, newline="", encoding="utf-8") as f:
        reader = csv.DictReader(f)
        if "qf0x" not in (reader.fieldnames or []):
            sys.exit("File thieu cot qf* -- can ban build 17/11 tro di.")
        for r in reader:
            try:
                if float(r["rt"]) < from_rt or r["hstate"] != "0" or r["qvalid"] != "1":
                    continue
                q = [vec(r, i) for i in range(9)]
                if norm(sub(q[3], q[8])) == 0.0:
                    continue
                rows.append((r, q))
            except (KeyError, ValueError, TypeError):
                continue
    if len(rows) < 100:
        sys.exit(f"Chi co {len(rows)} khung vua co gang trong camera vua co Quest theo doi.")
    n = len(rows)
    th = sum(r["qthumbconf"] == "1" for r, _ in rows) / n
    ix = sum(r["qindexconf"] == "1" for r, _ in rows) / n
    print(f"{path}: {n} khung (camera thay gang + Quest theo doi tay)")
    print(f"  Quest tin chac ngon cai {100 * th:.0f}% khung, ngon tro {100 * ix:.0f}% khung")

    tp = fp = fn = 0
    d_pinch, d_open = [], []
    for r, q in rows:
        cam = float(r["tipgap_raw_mm"])
        dq = norm(sub(q[3], q[8]))
        if cam <= 0:
            continue
        if cam <= PINCH_MM:
            d_pinch.append(dq * 100)
            tp += dq <= QUEST_PINCH_M
            fn += dq > QUEST_PINCH_M
        elif cam >= OPEN_MM:
            d_open.append(dq * 100)
            fp += dq <= QUEST_PINCH_M
    rec = tp / max(tp + fn, 1)
    prec = tp / max(tp + fp, 1) if tp + fp else float("nan")
    print(f"  Chum ngon (camera: chum <= {PINCH_MM:.0f} mm, mo >= {OPEN_MM:.0f} mm; Quest: 2 dau ngon <= 2 cm):")
    print(f"    khung camera thay CHUM {len(d_pinch)}, MO {len(d_open)}")
    print(f"    Quest bat dung {tp}/{tp + fn} lan chum (recall {100 * rec:.0f}%), bao chum nham {fp}/{len(d_open)} khung mo, precision {100 * prec:.0f}%")
    print(f"    khoang cach 2 dau ngon theo Quest: trung vi {median(d_pinch):.1f} cm khi camera thay chum, {median(d_open):.1f} cm khi mo")

    qc, cc = [], []
    for r, q in rows:
        try:
            cam_curl = sum(abs(float(r[f"ra{k}"])) for k in (5, 6, 7))
        except ValueError:
            continue
        quest_curl = bend(q[4], q[5], q[6]) + bend(q[5], q[6], q[7]) + bend(q[6], q[7], q[8])
        if math.isfinite(quest_curl):
            qc.append(quest_curl)
            cc.append(cam_curl)
    if len(qc) > 30:
        mq, mc = sum(qc) / len(qc), sum(cc) / len(cc)
        cov = sum((a - mq) * (b - mc) for a, b in zip(qc, cc))
        r = cov / math.sqrt(sum((a - mq) ** 2 for a in qc) * sum((b - mc) ** 2 for b in cc) or 1e-9)
        off = sum(abs(a - b) > 45 for a, b in zip(qc, cc)) / len(qc)
        print(f"  Do co ngon tro (tong 3 khop), Quest vs camera: r = {r:.2f}, lech > 45 do o {100 * off:.0f}% khung"
              f" (trung vi Quest {median(qc):.0f} do, camera {median(cc):.0f} do)")


if __name__ == "__main__":
    args = sys.argv[1:]
    fr = float(args[args.index("--from-rt") + 1]) if "--from-rt" in args else -1.0
    main(args[0], fr)
