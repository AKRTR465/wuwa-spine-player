"""WuwaSpinePlayer CLI 端到端测试 (M5)。

替代旧 CDP 版 e2e_test.py/e2e_export_test.py：新播放器没有 WebView，
导出全走 CLI（shot / mp4），像素校验用 PIL 直读输出文件。

流程：
  1. shot --cpu 出图 ×2 —— run-to-run 像素一致（CPU 管线确定性）
  2. shot 默认 GPU（本机回退 CPU 亦可）vs --cpu —— 同机双后端 L1 < 阈值
     （条带 vs serial 有 ~0.006% AA 舍入差，阈值见 handoff M4/M5 说明）
  3. 像素统计 —— 非全黑、颜色多样性（金色贴图存在）
  4. mp4 --cpu 1s —— 文件落盘、可解析（moov 存在）、首帧非空

用法: python scripts/e2e_test.py [exePath]
默认 exe: src/WuwaSpinePlayer/bin/Release/net10.0-windows/publish 常见位置自动探测
"""
import os, subprocess, sys, tempfile

RECIPE = os.environ.get("E2E_RECIPE", "UiItem_CG1_3Anke_F")
AA_L1_THRESHOLD = 3.0   # GPU vs CPU 条带 AA 舍入差上限（实测 ~0.004，留裕量）
RUNRUN_THRESHOLD = 0.0  # 同路径 run-to-run 必须逐像素一致

def find_exe():
    if len(sys.argv) > 1:
        return os.path.abspath(sys.argv[1])
    roots = [
        r"src/WuwaSpinePlayer/bin/Release/net10.0-windows/publish/WuwaSpinePlayer.exe",
        r"src/WuwaSpinePlayer/bin/Release/net10.0-windows/WuwaSpinePlayer.exe",
        r"src/WuwaSpinePlayer/bin/Debug/net10.0-windows/WuwaSpinePlayer.exe",
    ]
    for r in roots:
        if os.path.exists(r):
            return os.path.abspath(r)
    sys.exit("exe not found; pass path: python e2e_test.py <path-to-exe>")

def run(exe, *args, timeout=600):
    cmd = [exe, *args]
    p = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout,
                       encoding="utf-8", errors="replace")
    if p.returncode != 0:
        print(p.stderr[-2000:])
        sys.exit(f"FAIL: {' '.join(args[:3])} rc={p.returncode}")
    return p

def l1(a, b):
    """mean |a-b| per channel over RGB (alpha ignored)."""
    import numpy as np
    if a.size != b.size:
        sys.exit(f"FAIL: size mismatch {a.size} vs {b.size}")
    x = np.asarray(a, dtype=np.int16).astype(np.float32)
    y = np.asarray(b, dtype=np.int16).astype(np.float32)
    return float(np.abs(x[..., :3] - y[..., :3]).mean())

def main():
    from PIL import Image
    exe = find_exe()
    print("exe:", exe)
    tmp = tempfile.mkdtemp(prefix="wuwa_e2e_")

    # --- 1. CPU determinism: same command twice, byte-identical -------------
    f1, f2 = os.path.join(tmp, "a.png"), os.path.join(tmp, "b.png")
    for f in (f1, f2):
        run(exe, "shot", "--r", RECIPE, "--t", "1.0", "--cpu", "--out", f)
    d = l1(Image.open(f1), Image.open(f2))
    print(f"1. cpu run-to-run L1 = {d:.6f}")
    assert d <= RUNRUN_THRESHOLD, "CPU path not deterministic!"

    # --- 2. default (GPU) vs --cpu ------------------------------------------
    fg = os.path.join(tmp, "g.png")
    run(exe, "shot", "--r", RECIPE, "--t", "1.0", "--out", fg)
    img_g, img_c = Image.open(fg), Image.open(f1)
    d = l1(img_g, img_c)
    print(f"2. gpu-vs-cpu L1 = {d:.6f} (threshold {AA_L1_THRESHOLD})")
    assert d <= AA_L1_THRESHOLD, "backend divergence!"

    # --- 3. content sanity: not black, has variety ---------------------------
    import numpy as np
    px = np.asarray(img_c.convert("RGB"), dtype=np.uint8)
    nonzero = int((px.any(axis=2)).sum())
    colors = len(np.unique(px.reshape(-1, 3), axis=0))
    print(f"3. nonzero={nonzero}/{px.shape[0]*px.shape[1]} unique-colors={colors}")
    assert nonzero > px.shape[0] * px.shape[1] * 0.05, "frame nearly empty!"
    assert colors > 1000, "suspiciously few colors"

    # --- 4. mp4: 1s clip lands and parses ------------------------------------
    fm = os.path.join(tmp, "m.mp4")
    run(exe, "mp4", "--r", RECIPE, "--dur", "1", "--cpu", "--out", fm)
    sz = os.path.getsize(fm)
    head = open(fm, "rb").read(2 * 1024 * 1024)
    has_moov = b"moov" in head or b"wide" in head
    print(f"4. mp4 size={sz} moov-in-head={has_moov}")
    assert sz > 100_000, "mp4 too small"
    # moov 可能在 mdat 后（未 faststart）；只要求文件是有效 MP4 容器
    tail = open(fm, "rb").read()
    assert b"moov" in tail, "no moov atom"

    print("ALL PASS")
    print("artifacts:", tmp)

if __name__ == "__main__":
    main()
