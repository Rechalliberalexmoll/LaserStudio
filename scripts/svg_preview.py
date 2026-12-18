#!/usr/bin/env python3
"""导入 SVG → 雕刻机轮廓预览。
  python svg_preview.py <svg> [--port COM10] [--margin 0.1] [--mode bbox|trace] [--loops 1] [--eps 3] [--speed-delay 0]
  python svg_preview.py --stop [--port COM10]
bbox 模式：用固件原生 0x04 区域定位，光头沿 SVG 外接矩形轮廓连续循环走（直到发 0x06 停止）。
trace 模式：用 0x0E 绝对移动沿 SVG 真实轮廓逐点走（闭环，每步等到位再发下一个点）。
"""
import argparse, math, struct, sys, time
from laser_probe import Link
from svgelements import SVG, Path, Move, Close

WORK_W, WORK_H = 1600, 1520   # 80x76mm @ 0.05mm/px
CENTER_X, CENTER_Y = 800, 760

def flatten_svg(path):
    """返回 [(points[(x,y)...], closed), ...]，坐标为 SVG 原始用户坐标。"""
    svg = SVG.parse(path)
    polylines = []
    for el in svg.elements():
        if not isinstance(el, Path):
            continue
        cur = []
        for seg in el:
            if isinstance(seg, Move):
                if len(cur) > 1: polylines.append(cur)
                cur = [(seg.end.x, seg.end.y)]
                continue
            if len(cur) == 0:
                cur = [(seg.start.x, seg.start.y)]
            try:
                ln = seg.length(error=1e-3)
            except Exception:
                ln = 0
            steps = max(1, min(64, int(math.ceil(ln / 2.0))))  # 每段最多种 2 单位 ≈ 2px 采样
            for i in range(1, steps + 1):
                p = seg.point(i / steps)
                cur.append((p.x, p.y))
        if len(cur) > 1: polylines.append(cur)
    return polylines

def bbox_of(polylines):
    xs = [p[0] for pl in polylines for p in pl]; ys = [p[1] for pl in polylines for p in pl]
    return min(xs), min(ys), max(xs), max(ys)

def fit_transform(bb, margin):
    x0, y0, x1, y1 = bb
    bw, bh = max(x1 - x0, 1e-6), max(y1 - y0, 1e-6)
    usable_w = WORK_W * (1 - 2 * margin); usable_h = WORK_H * (1 - 2 * margin)
    s = min(usable_w / bw, usable_h / bh)
    w, h = bw * s, bh * s
    ox = CENTER_X - w / 2 - x0 * s
    oy = CENTER_Y - h / 2 - y0 * s
    return s, ox, oy, w, h

def to_machine(polylines, s, ox, oy):
    return [[(p[0] * s + ox, p[1] * s + oy) for p in pl] for pl in polylines]

def rdp(points, eps):
    if len(points) < 3: return points[:]
    (x1, y1), (x2, y2) = points[0], points[-1]
    dx, dy = x2 - x1, y2 - y1
    den = math.hypot(dx, dy)
    imax, dmax = 0, 0.0
    for i in range(1, len(points) - 1):
        x0, y0 = points[i]
        d = abs(dy * x0 - dx * y0 + x2 * y1 - y2 * x1) / den if den > 1e-9 else math.hypot(x0 - x1, y0 - y1)
        if d > dmax: imax, dmax = i, d
    if dmax <= eps: return [points[0], points[-1]]
    left = rdp(points[:imax + 1], eps); right = rdp(points[imax:], eps)
    return left[:-1] + right

def cmd_bbox(L, cx, cy, w, h):
    L.send(0x04, struct.pack(">HHHH", cx, cy, w, h))

def wait_flag(L, mask, want, timeout=3.0):
    end = time.time() + timeout
    while time.time() < end:
        s = L.latest(0.5)
        if s and ((s["flags1"] & mask) != 0) == want: return s
    return None

def move_abs(L, x, y):
    L.send(0x0E, struct.pack(">HH", int(round(x)), int(round(y))))

def trace(L, polylines_px, loops, eps, settle_ms):
    # RDP 简化 + 闭合判定
    paths = []
    for pl in polylines_px:
        closed = math.hypot(pl[0][0] - pl[-1][0], pl[0][1] - pl[-1][1]) < 3.0
        pts = rdp(pl, eps)
        if len(pts) < 2: continue
        paths.append((pts, closed))
    total = sum(len(p) for p, _ in paths)
    print(f"轮廓折线 {len(paths)} 条，简化后 {total} 点，预计 {loops} 圈")
    t0 = time.time(); done = 0
    try:
        for loop in range(loops):
            for pts, closed in paths:
                for i, (x, y) in enumerate(pts):
                    L.send(0x01); s = L.latest(0.05)
                    if s and abs(s["x"] - x) <= 1.5 and abs(s["y"] - y) <= 1.5:
                        continue  # 已在该点
                    move_abs(L, x, y)
                    done += 1
                    # 等到位
                    t1 = time.time()
                    while time.time() - t1 < 3.0:
                        L.send(0x01); s = L.latest(0.03)
                        if s and abs(s["x"] - x) <= 2.5 and abs(s["y"] - y) <= 2.5: break
                        if s and (s["x"] > 1700 or s["y"] > 1700):
                            raise RuntimeError(f"越界保护 x={s['x']} y={s['y']}")
                    if settle_ms: time.sleep(settle_ms / 1000)
            print(f"  第 {loop+1} 圈完成 用时 {time.time()-t0:.1f}s，已走 {done} 点")
    except KeyboardInterrupt:
        print("\n中断：发 0x07 停止")
        L.send(0x07)
    print(f"trace 结束，用时 {time.time()-t0:.1f}s")

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("svg", nargs="?")
    ap.add_argument("--port", default="COM10")
    ap.add_argument("--margin", type=float, default=0.10)
    ap.add_argument("--mode", choices=["bbox", "trace"], default="bbox")
    ap.add_argument("--loops", type=int, default=1)
    ap.add_argument("--eps", type=float, default=3.0)
    ap.add_argument("--settle", type=int, default=0)
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--stop", action="store_true")
    args = ap.parse_args()

    port = args.port
    if args.stop:
        L = Link(port)
        try:
            L.send(0x06); time.sleep(0.2); L.send(0x07)
            time.sleep(0.8); print("已停止预览:", L.latest(1.0)["flags1"])
        finally: L.close()
        return
    if not args.svg: ap.error("需要 SVG 路径 或 --stop")

    polylines = flatten_svg(args.svg)
    bb = bbox_of(polylines)
    s, ox, oy, w, h = fit_transform(bb, args.margin)
    # 按变换后的外框中心/尺寸（居中于工作区）
    cx = round(CENTER_X); cy = round(CENTER_Y)
    wpx, hpx = round(w), round(h)
    print(f"SVG: {args.svg}")
    print(f"  原始 bbox = ({bb[0]:.2f},{bb[1]:.2f}) - ({bb[2]:.2f},{bb[3]:.2f})  尺寸 {bb[2]-bb[0]:.2f} x {bb[3]-bb[1]:.2f}")
    print(f"  缩放 {s:.3f} -> 设备像素 {wpx}x{hpx}px = {wpx*0.05:.1f}x{hpx*0.05:.1f}mm, 中心 ({cx},{cy})")
    print(f"  轮廓框范围: X {cx-wpx//2}..{cx+wpx//2}  Y {cy-hpx//2}..{cy+hpx//2} (设备 px，原点左上)")
    if args.dry_run:
        return
    L = Link(port)
    try:
        st = L.latest(1.0)
        print(f"真机: x={st['x']} y={st['y']} w={st['w_mm']}mm h={st['h_mm']}mm machine=0x{st['machine']:02x}")
        if args.mode == "bbox":
            cmd_bbox(L, cx, cy, wpx, hpx)
            time.sleep(0.25)
            s1 = wait_flag(L, 0x40, True, 2.0)
            print("已下发 0x04 区域定位（持续循环），flags1 =", hex(s1["flags1"]) if s1 else "?")
        else:
            px = to_machine(polylines, s, ox, oy)
            trace(L, px, args.loops, args.eps, args.settle)
    finally:
        L.close()

if __name__ == "__main__":
    main()
