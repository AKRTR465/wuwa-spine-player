# WuwaSpinePlayer

鸣潮 UI CG（Spine 骨骼动画）原生播放器与导出工具。纯 C# 单文件 exe，无 WebView、无
Node，self-contained 发布不要求安装 .NET 运行时；无独显也能跑（CPU 光栅后端自动兜底）。

## 快速开始

```
WuwaSpinePlayer.exe            # GUI 播放器（首次先点右上角"设置"）
WuwaSpinePlayer.exe --cpu      # 强制 CPU 渲染后端
```

首次使用：**设置 → 填 Pak 目录 + AES Key → 保存并开始解包**（约 10 分钟，进度条走完
后关掉设置窗即可选档案播放）。AES key 仅保存在本机 exe 旁的 `config.json`。

缺少 Oodle 解压 dll 时自动下载（GitHub OodleUE release）；也可手动把
`oodle-data-shared.dll` 或旧版 `oo2core_9_win64.dll` 放到 exe 旁。

## CLI

所有命令形式为 `WuwaSpinePlayer.exe <command> [options]`，读 exe 旁 `config.json`。

### extract — 从游戏 pak 解包

```
extract [cgName]        # 全量，或只解某个 CG（子串过滤）
```

产出 `.skel / .atlas / .png / recipes/*.json` 到 OutputDir（GUI 设置面板的后台解包
即此命令）。BC1/3/5/7、BC4/5 贴图自动解码转 PNG。

### shot / mp4 — 确定性导出

```
shot --r <recipe> [--t 0] [--scale 1|native] [--bg view|shot] [--cpu] --out x.png
mp4  --r <recipe> [--t 0] [--dur 5] [--fps 30] [--scale 1|native] [--cpu] --out x.mp4
```

- 默认 GPU（headless D3D12），`--cpu` 强制 CPU 光栅——**e2e 基线一律用 `--cpu` 生成**
  （CPU 管线 run-to-run 逐像素一致，跨机器可复现；GPU 同机实测 L1=0.004）
- `--scale native` 反推游戏内原生分辨率
- mp4 走 Media Foundation H264（Win10 1809+ 自带，无 ffmpeg 依赖）

### recipe-test — 配方金标准回归

```
recipe-test [name] [--golden <dir>]
```

227 份配方与金标准全量对拍（M1 移植验收基线）。

### 诊断 CLI（性能排查，详见 docs/handoff-kimi.md 末尾速查）

```
spine-smoke / compose-smoke   # 单骨架 / 合成渲染冒烟（--dump --noclip --onlyslot …）
stage-bench                   # headless 复刻 GUI 帧泵（--serial / --scale 钉档 A/B）
tri-dump / tri-bench          # DrawVertices 转储与重放微基准
```

环境开关：`WUWA_NOSTRIP=1` 回退串行光栅、`WUWA_STRIPWORKERS=N` 条带工人数、
`WUWA_STRIPBANDS=N` 条带数、`WUWA_STRIPDIAG=1|2|3` 条带诊断、`WUWA_STAGEPROBE=1` 舞台探针。

## 构建

.NET 10 SDK。开发构建：

```
dotnet build src/WuwaSpinePlayer/WuwaSpinePlayer.csproj -c Release
```

发布（单文件 trim+压缩，实测 ~29MB）：

```
dotnet publish src/WuwaSpinePlayer/WuwaSpinePlayer.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=true -p:TrimMode=partial \
  -p:DebugType=none -p:DebugSymbols=false -o publish
```

注意：`-p:DebugSymbols=false` 不能省，否则单文件里混入 105MB 原生 pdb。trim 用
`partial`——CUE4Parse 反射点在完全裁剪下会断（M6 才考虑去反射化）。

## e2e 验收

```
python scripts/e2e_test.py [path/to/WuwaSpinePlayer.exe]
```

四项检查：CPU run-to-run 逐像素一致 / GPU vs CPU L1 阈值 / 画面非空且颜色多样 /
mp4 落盘且为有效容器。需要 `pillow` + `numpy`。

## 架构速览

- `Toolbox/`：pak 解包（Unpacker，Oodle 自动下载）+ 配方构建（RecipeBuilder）+
  贴图解码（TextureExport）+ 金标准（RecipeGoldenTest）
- `Render/`：spine-csharp 运行时驱动的 Skia 渲染器（SkiaSpineRenderer）、图层合成
  （LayerGraph / SequenceGates / Compositor）、资产缓存（AssetStore，**急切解码**——
  惰性 SKImage 会拖垮 CPU 光栅 287×）
- `Export/`：离屏渲染（Offscreen，GPU D3D12 / CPU 光栅双路）、shot/mp4 命令、
  **StripedCpu 条带并行光栅**（多核交错条带 + 设备空间三角形级剔除，重配方 930× 加速）、
  MF H264 写入器
- GUI：Avalonia 12。GPU 走 render loop canvas lease（ICustomDrawOperation），CPU 走
  WriteableBitmap + 自适应分辨率（EMA 降档 0.35–1.0）；设置面板（SettingsWindow）内嵌
  配置编辑与后台解包

性能细节、根因分析、踩坑记录见 `docs/handoff-kimi.md`。

## 布局

```
src/SpineRuntime/        spine-csharp 4.1.56（vendor 源码直编，见 vendor/spine-runtimes/VENDOR_COMMIT.txt）
src/WuwaSpinePlayer/     应用：Avalonia 壳 + Toolbox（解包/配方）+ 渲染/导出
scripts/e2e_test.py      CLI 端到端验收（shot/mp4 + PIL 像素 diff）
tests/golden/            227 份配方金标准 + prefab_list.txt（recipe-test 基线）
vendor/spine-runtimes/   EsotericSoftware spine-runtimes 稀疏拷贝（spine-csharp + spine-monogame 参考）
docs/rewrite-plan.md     重写方案与决策记录；docs/handoff-kimi.md 开发交接与性能战役记录
```
