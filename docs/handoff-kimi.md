# Kimi 交接文档 — WuwaSpinePlayer 原生重写（2026-08-27，M5 已收官，全里程碑完成）

## 当前状态（2026-08-27 深夜，回退后部分恢复中）

- **工作区 = HEAD(1493916) + 门控双 bug 修复（2 文件）**：
  `Render/SequenceGates.cs`（section→track 去引号精确/点边界匹配，修 Track_1 误吸
  Track_10/11/12/14；附 AnyVisible/FirstVisibleTime/GateKeys/DumpCurves）+
  `Render/LayerGraph.cs`（parentOf 从 depth-stack 改 parentName 真实层级）。
  已验证：4chun t=1 开场黑（正确）、t=8 出 Shot01 场景；构建 EXIT=0，已发布重启。
- **其余近期工作全部在 `stash@{0}`**（"wip: 搜索框+缩略图+门控双bug修复+弹层滚动系列"），
  用户决定回退时封存，可随时 `git stash pop` 或按文件 `git checkout stash@{0} -- <path>` 取回：
  AutoCompleteBox 搜索框系列、ThumbCache 缩略图（含 ShotCommand 的
  --longside/--hide-sprites/--t-auto）、▼ 全量列表各版实现、handoff 当时的补记。
- **悬案：▼ 弹层"幻影横条"**。用户截图：弹层底部一条带 < > 的水平滚动条、右侧纵条不显示。
  但 b08 日志铁证：自有 ScrollViewer H=Disabled/V=Visible、extent 宽=vp 宽=520（无横向溢出），
  且剥光全部自定义代码后横条仍在——**该横条不是弹层代码渲染的**，疑似外部叠加（如
  AutoCompleteBox 自身下拉/其他窗口）。▲ 注意：当时还曾发现发布管道吞掉编译失败
  （`dotnet ... | tail` 管线退出码被掩）导致"改了没反应"，发布必须显式查 EXIT 码。
- 恢复顺序按用户指令进行，下一步等用户点名 stash 里的功能。

## 项目一句话

把 `F:\deeplearning\spine-player\cg_toolbox`（.NET10 exe + WebView2 内嵌网页播放器，40MB）
重写为本仓库的**纯原生 C# 单文件 exe**：Avalonia 12 + SkiaSharp 4 + spine-csharp 4.1.56
(vendor) + CUE4Parse 解包，GPU 优先/CPU 回退渲染，跳过 UINiagara 粒子。
目标排序：依赖少 > 系统要求低 > 包体小。方案全文 + 决策记录：`docs/rewrite-plan.md`（先读）。

## 仓库布局

```
F:\deeplearning\spine-player\wuwa-spine-player\
├── docs/rewrite-plan.md          方案 v2 + M0 审计结果 + 决策记录（必读）
├── src/SpineRuntime/             spine-csharp 4.1.56 直编（只 glob vendor 源码）
├── src/WuwaSpinePlayer/
│   ├── Program.cs                CLI: (空)=app / extract / recipe-test / spine-smoke / compose-smoke / shot / mp4 / version；--cpu 全局开关；app 模式 --r 选配方
│   ├── App.axaml(.cs) / MainWindow.axaml(.cs)   Avalonia 壳（HUD 浅字 #E8E8E8 配 #B0000000 底）
│   ├── AppStage.cs               双后端舞台 + 帧泵（后台线程 InvokeAsync，见坑表）
│   ├── TestPattern.cs            测试图案（内容加载失败时的回退）
│   ├── Toolbox/                  M1 移植：Config / Unpacker / RecipeBuilder / TextureExport / RecipeGoldenTest
│   ├── Render/                   M2/M3：SkiaSpineRenderer / AssetStore / StageContent / SpineSmoke / LayerGraph / SequenceGates / Compositor / ComposeSmoke
│   └── Export/                   M4：Offscreen（CreateLive/Advance/Frame 离屏管线）/ ExportOptions（NativeK/MaxDur）/ ShotCommand / Mp4Command / MfH264Writer
├── tests/golden/                 227 份配方金标准 + prefab_list.txt
└── vendor/spine-runtimes/        spine-csharp + spine-monogame（@77a5db0, 4.1.56；.git 已剥）
```

## 构建与运行（本机 dotnet 在用户目录！）

```bash
DOTNET="$LOCALAPPDATA/Microsoft/dotnet/dotnet.exe"     # Program Files 的 dotnet 没有 SDK
"$DOTNET" build src/WuwaSpinePlayer/WuwaSpinePlayer.csproj
BIN=src/WuwaSpinePlayer/bin/Debug/net10.0-windows/WuwaSpinePlayer.exe

"$BIN" recipe-test                # M1 验收：pass=227 fail=0
"$BIN" spine-smoke --r UiItem_CG1_3Anke_F --t 1.5 --out build/x.png
"$BIN" --r UiItem_CG1_3Anke_F     # GPU 舞台（默认配方 Anke_F）
"$BIN" --cpu                      # 强制 CPU 光栅
```

config.json（放 exe 旁）现指向旧解包树做验证：
`PaksDir=D:\Wuthering Waves\...\Paks`，`OutputDir=F:\deeplearning\spine-player\cg_toolbox\test_output`（227 配方+资产齐全）。

发布（28.7MB，M0 实测参数，别丢 `-p:DebugSymbols=false` 否则混入 105MB 原生 pdb）：
```
publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
  -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
  -p:PublishTrimmed=true -p:TrimMode=partial -p:DebugType=none -p:DebugSymbols=false
```

## 已完成（可信）

- **M0**：骨架+审计。实测 28.7MB（预估 26-32 内）。Avalonia 12.1.1 / SkiaSharp 4.151.1 /
  CUE4Parse 1.2.2.202608。双后端 smoke 通过。
- **M1**：toolbox 移植完毕。去 Niagara（-813 行 C#）；**新增 LevelSequence 导出**
  （旧 exe 的历史缺口）；TextureExport 改 Skia PNG；GoldenTest 路径参数化 + 金标准入仓。
  **`recipe-test` 227/227 全绿**。
- **M2**：渲染内核 + 舞台集成，**已验收**（2026-08-26）。
  - 对拍：新 spine-smoke CPU 光栅 vs 旧 cgplayer headless 截图，四帧
    t=0/0.5/1.0/1.5 **L1 = 1.54/1.71/1.75/1.78**（基线要求个位数，肉眼一致）。
    对比法：旧图 1280x760 窗口截图 crop `(0,20,1280,740)`（m2_old_anke.png 是
    1280x800 crop `(0,40,1280,760)`）；新图 2560x1440 resize 1280x720，PIL L1。
  - 舞台双后端各验一遍：GPU(canvas lease) 与 CPU(writeablebitmap) 均正确出图、
    动画播放、HUD 可读（浅字）；GPU 满窗（DPI 缩放正确合成）、无 demote。
  - 实测帧率（Debug 构建）：GPU ~47-62fps，CPU ~14fps。CPU 慢在 82 槽×每帧
    精确尺寸数组分配 + 全图 memcpy 上传——**M3/M4 再优化，非正确性问题**。
- **M3**：合成与 UI，**已验收**（2026-08-26 深夜）。LayerGraph/SequenceGates/Compositor +
  图层面板/传输控制/档案选择；compose-smoke --all 227 绿；UI 双后端全元素渲染。
- **M4**：导出与 shot，**已验收**（2026-08-27）。
  - `Export/Offscreen.cs`（CreateLive=每层 fresh AnimationState+选动画；Advance=Update/Apply/
    UpdateWorldTransform；Frame=显式 (w,h) surface + Scale(w/RW,h/RH) + Compositor.Draw）——
    shot/mp4/compose-smoke 三方共用，纯 CPU 光栅天然确定。
  - `shot --r X [--t] [--scale 1|native] [--bg view|shot] --out x.png`：同机两次 L1=0；
    与 compose-smoke 同参 L1=0；native 实证 Anke worldScale 0.8→k=1.25→3200x1800。
  - `mp4 --r X [--t] [--dur] [--fps 30] [--scale 1|native] [--out]`：MF Sink Writer H264
    （CsWin32 0.3.183，NativeMethods.txt 21 个符号；Skia top-down BGRA 翻转到 MF bottom-up
    RGB32；采样时间 i*1e7/fps；bitrate=min(60,ceil(12k²))Mbps；时长默认 MaxDur=最长动画 0.1s 上取整）。
    ffprobe 实证元数据正确；抽帧对 shot L1≈2.1（仅量化噪声）。
  - 偏差记录：帧源定 CPU 光栅（确定性优先），GPU 离屏/硬编零回读降级为后续优化项——
    **当日被用户推翻并落地**：**默认 GPU、CPU 兜底、`--cpu` 强制**，走 `Export/GpuRaster.cs`
    （headless D3D12：DXGI 枚举 adapter → D3D12CreateDevice → DIRECT queue →
    `GRContext.CreateDirect3D`；坑：adapter 漏传会让 GrD3DGpu::Make 返回 null）。实证 GPU
    同机两次 L1=0、GPU vs CPU L1=0.043、3200x1800×60f GPU 2.1s vs CPU 13.8s（6.6x）。

## M2 三个真实根因（修复均已验证，别再重查）

1. **AssetStore 双重预乘**。旧代码 `SKBitmap.Decode`（已输出 premul 字节）→
   `CopyTo`（不做 alphaType 转换）→ 手写 unsafe 循环又 `rgb*=a/255`，半透明纹素
   变暗 ~a/255 倍，additive 光柱比旧播放器暗 6~23 倍。**修复**：`SkiaTextureLoader.Load`
   直接 `SKImage.FromEncodedData`（解码即 premul，与 canvas 2D 行为一致）。
2. **DrawVertices 计数推断**。SkiaSharp 4.151 的 `canvas.DrawVertices(vmode, SKPoint[]...)`
   数组重载**按 array.Length 推断顶点/索引数**；渲染器曾用 grow-only 复用缓冲，小 mesh
   画在大 mesh 之后把尾部残留顶点+UV 连成垃圾三角形（additive 白色放射纹）。
   **修复**：每槽分配精确尺寸数组。该 SkiaSharp 版本**没有 span 重载**，别走回头路。
3. **舞台 canvas 矩阵逐帧累积**（黑屏根因）。CPU surface 的 SKCanvas 跨帧复用，
   StageContent.Draw 每帧 `Translate+Scale` 不复位 → 第 N 帧内容被缩放 0.5^N 倍，
   ~tick30 后塌成亚像素点 = 全黑。**修复**：整帧包 `Save/Restore`。
   **不能 `ResetMatrix`**：GPU lease canvas 自带 Avalonia DIP→物理像素缩放，
   Reset 会把它抹掉（内容只占 1/scale² 窗口左上角）。

旧文档两个嫌疑点**均已证伪**：图层级 blend=additive 未应用（不需要，槽级 blend
已够）、rotate:90 atlas region UV 未处理（现有 UV 路径已正确）。输入数据新旧两侧
100% 一致（UVS/TRIS/WV 逐字节同、82 槽 drawOrder 全同、世界 bbox 全同）。

## 舞台帧泵（Avalonia 12 坑，已解决）

`DispatcherTimer(4ms, DispatcherPriority.Render)` 在 Avalonia 12.1.1 **从不触发**；
`CompositionTarget.Rendering` 事件在 12 已删（`Avalonia.Rendering.Composition.CompositionTarget`
只剩 RequestRedraw）。**现方案**：后台线程 `Task.Run` 循环
`await Dispatcher.UIThread.InvokeAsync(Tick); await Task.Delay(15);`（~60fps），
`OnDetachedFromVisualTree` 置 `_attached=false` 停泵。GPU 路径 Tick 只喂
`_gpuDraw.SetFrame/InvalidateVisual`，实际绘制在渲染线程的 ICustomDrawOperation。

## M3 完成记录（2026-08-26 深夜）

**新增代码**（全在 `src/WuwaSpinePlayer/`，未提交、无 git 仓库）：`Render/LayerGraph.cs`（图层分类按字段存在性、
effAlpha parentName 链 guard32、parentOf 深度栈、close-overlay=recipe 级 levelSequences 槽名匹配 /close/i、
RenderOrder=分组拼接+drawOrder 稳定排序）、`Render/SequenceGates.cs`（只评 bIsUIActive 布尔轨；文件缺失=全可见；
seqLen=min UpperBound/tickRes）、`Render/Compositor.cs`（drawFrame 直译：spine 层**不上**层 alpha/blend——
spine-canvas 逐槽覆写已实证；sprite=fillRect、texture=整图拉伸、text=雅黑居中）、`Render/ComposeSmoke.cs`、
`Render/RecipeIndex.cs`。改动：`AssetStore.LoadImage` 层图缓存；`StageContent` 重接（seqT 时间轴 dt 钳
1/15×Speed、Paused/Speed/Zoom、Layers/SpineLayers、SetLayerHidden/SetLayerAnimation）；`AppStage.LoadRecipe`
+`ContentChanged`；`MainWindow` 全新 DockPanel 布局（顶/底/右栏+HUD，青色暗色系，默认最大化）。

**验收（全亲自跑过）**：recipe-test 227/227 绿；`compose-smoke --all --t 1.0` pass=227 fail=0；Brant_qte
t=35 全合成 16 层与旧播放器对拍 L1=1.64 肉眼一致；seq 门控 t=1 红色闭幕/t=35 开幕正确切换、1x1 白占位
（T_Filter）被门控未糊屏；texture 层（CG2_0haibao 4 层）/text 层（CG2_3manhua01 8 层）正常；UI 双后端
全元素渲染（顶/底/右栏+HUD+图层行），GPU ~47-51fps。

**compose-smoke 用法**：`WuwaSpinePlayer.exe compose-smoke --r <配方> --t <秒> --out f.png [--bg view|shot]`；
`--all` 全量 227 配方逐一出图并汇总 pass/fail（M4 shot CLI 的雏形，基线请固定 `--cpu`）。

**"新 UI 全黑"根因（M3 最后一坑）**：GPU lease canvas 上 `SKCanvas.Clear` 无视 op 边界（首帧 clip=整窗），
把整个窗口渲染目标抹成清底色，z 序在舞台下的顶/底/右栏全灭；ComboBox/HUD 走脏区重绘幸存，极具迷惑性。
CPU surface 只有舞台大小故 CPU 下正常——**双后端对比截图是定位关键**。修法：舞台清底改
`canvas.DrawRect(new SKRect(0,0,w,h))`（受矩阵+clip 约束，两后端安全）。ComposeSmoke 的 Clear 不动
（整张 surface 就是内容）。

**"底栏被覆盖"是误诊**：150% DPI 下 1400x860 DIP 窗口=2100x1336 物理，默认位置底栏滑出屏幕下沿；可视化树
dump（逐控件 Bounds/IsVisible）证明底栏布局渲染一直正常，窗口移进屏幕即见。教训：UI"没渲染"先 dump
可视化树、先跑 `--cpu` 对比，再动绘制代码。

## CPU 后端性能优化（2026-08-27，13→34fps）

- **三处改动**：①槽级持久 exact-size 缓冲（SkiaSharp 4.151 DrawVertices 按 Length 推断计数，精确数组必须——
  但只需每 attachment 建一次，不再每槽每帧 4 次分配；mesh 的 idx/uv 是常量一次转换）；②SKShader 按图集页缓存
  （不再每槽每帧新建；StageContent.Dispose 统一释放）；③WriteableBitmap 帧缓冲直绘零拷贝（SKSurface 直接包
  Lock 后的 Address/RowBytes，去掉每帧全图 memcpy）。
- **关键排查**：①③② 全做完只从 13→14fps——分配/上传根本不是瓶颈。计时探针证明瓶颈是 Skia CPU 光栅本身：
  draw 58ms@1406x798 vs 11ms@485x372（≈与像素数成正比）。→ ④**自适应降分辨率**（draw EMA>18ms 降档
  ×0.85、<9ms 回升 ×1.15，范围 0.35-1.0，Image.Stretch 放大显示）才是主收益：13→34fps（最大化窗口）。
  小窗口自动保持全分辨率；rewrite-plan 风险表预留的"半分辨率回退档"以此落地。
- **回归**：Brant_qte t=35（16 层含裁剪路径）优化前后逐像素 diff **L1=0**（git stash 双构建对照法，基线图
  曾被清理所以用 stash 重造）。GPU 后端共用渲染器，同一证明覆盖。

## 剩余工作（未做事项 + 优化 backlog，按优先级）

### M5 发布 ✅（2026-08-27 收官）

- 设置面板：`SettingsWindow.axaml(.cs)`（原 settings.html 内嵌化，解包在后台跑、
  关闭后 `RefreshRecipePicker` 刷新配方列表），MainWindow 顶栏加"设置"按钮。
- 单文件 trim+压缩发布：30.3MB（`publish/WuwaSpinePlayer.exe`，参数见上文"发布"节）。
  **trim 三连坑（全是反射 JsonSerializer 在 PublishTrimmed 下静默丢属性）**：
  Config.Load/Save、Unpacker 动态密钥反序列化、extract 报告序列化——全部改手写
  JsonDocument/Utf8JsonWriter。教训：**本仓库禁止反射 JsonSerializer**，新增 JSON
  读写一律手写（IL2026 警告当 error 对待）。剩余 IL2026 只有 Unpacker.ReadExportRaw
  的 dynamic binder（CUE4Parse 导出对象，partial trim 不裁该程序集，无害）。
  另附 Oodle 修复：CUE4Parse 1.2.2 自带 DownloadOodleDll 已 404，改为自己下载
  OodleUE release zip 解出 `oodle-data-shared.dll`（旧 `oo2core_9_win64.dll` 兼容复用）；
  TextureExport 补 BC7 解码。
- e2e：`scripts/e2e_test.py`（替代旧 CDP 版：shot×2 run-to-run L1=0、GPU vs CPU
  L1<3、像素统计、mp4 落盘+moov 校验；用法 `python scripts/e2e_test.py [exePath]`，
  自动探测 Release publish→Release→Debug）。发布产物实测 ALL PASS。
  发布版 recipe-test 227/227 绿（注意：publish 目录布局需带
  `--unpack/--golden/--list` 覆盖参数；其值曾被误当位置参数导致 total=0，
  已修 RecipeGoldenTest.Run 的 consumed 槽位）。
- README 重写（84+/21-）。
- **GUI 冒烟"配方随机变化"虚惊**：截图时用户正在操作窗口，ComboBox 被真实切换，
  非代码 bug（attach 日志 recipe 正确、`LoadRecipe` 调用方仅三处均正常）。

### M5 后用户实测修复（2026-08-27 傍晚）

- **纹理层 color 染色缺失（新旧播放器共同的历史 bug，用户报"底图非黑"）**：
  `UITextureActor` 的 color 未作用于纹理层——配方的 `heidi/heise` 衬底层
  color=[0,0,0] 本应渲染纯黑（纹理只提供覆盖形状），未染色时纹理原图
  （怪兽/平台场景）从主图上下边缘漏出。修法：Compositor 纹理层对非白色
  color 加 `SKColorFilter.CreateBlendMode(color, Modulate)`（白色层零影响）。
  全库 36 个配方有染色纹理层、全部黑色衬底类。验证：JBGC_Background_Female /
  C_06_p1 / M3_3_09 黑边干净主图无损；e2e 全绿；compose-smoke 227/227。
  注意：此修复后与旧播放器在这 36 个配方上**有意分歧**（旧播放器保持漏渲染）。
- **GPU 舞台越界绘制（"UI 消失/花屏"）**：症状是顶/底/右栏被舞台内容覆盖且
  不恢复。机制同 M3 Clear 淹没：某些帧（首帧/拉伸/恢复）lease canvas 的 clip
  是整个窗口，越界画到的区域 Avalonia 脏区跟踪不知道、不重绘。修复：
  SkiaOp.Render 绘制整段包 `Save + ClipRect(op 本地范围) + Restore`。
  诊断版带每秒 canvas 矩阵/clip 日志（`publish/run-probe.cmd` 启动，
  WUWA_STAGEPROBE=1），稳态基线 bounds=1406x798 / sx1.5 / tx0 ty68 /
  clip=舞台范围。用户实测期未再复现。
- **两棵解包树互补残缺（"纯黑图"根因）**：`F:\deeplearning\cg_toolbox\test_output`
  （309 png，有全部 116 个 LevelSequence JSON）与验证树
  `F:\deeplearning\spine-player\cg_toolbox\test_output`（587 png，缺 seq）互缺。
  publish/config.json 的 OutputDir 曾误指前者导致大批纹理缺失=纯黑；已改回验证树，
  并把 116 个 seq JSON 拷入验证树（缺 seq 时门控为空、SeqLen=Infinity、时间轴不循环，
  与旧播放器漂移；同名不同大的 318 张贴图未动，验证树是 M1-M4 验收基准）。
  **教训：config.json 的 OutputDir 必须指验证树。**
- 误诊排障记录：配方自带电影黑条（BlackA/BlackB sprite，新旧一致 L1=0.65）；
  "播放到 53.5s 全黑"是用户手动点了图层眼睛（◇=Hidden），非 bug。
- **sprite 层（White/Black 黑场转场布）GUI 默认隐藏**：全库 434 个 UISpriteActor
  层全部挂在 MatteCtrl 类容器下、全部无贴图，是引擎里由 LevelSequence
  （Ani_CG_Default_Start/Close）淡入淡出的转场色布；两个播放器都不播序列，
  眼睛开着就是一块纯色布盖全屏（用户报"White 开启黑图覆盖"，对拍实证旧播放器
  同样全黑，非回归）。修法：MainWindow.RebuildPanel 对 `Kind==Sprite` 的层默认
  `Hidden=true`（眼睛仍可手动打开）；shot/e2e 渲染路径不受影响，与旧播放器
  对拍基线保持一致。
- **GUI 导出（对齐老阅读器底栏，此前只有 CLI）**：底栏新增 `导出帧` /
  `导出视频`（时长/帧率/分辨率 1x设计|原生1:1 + 进度条），输出目录可配
  （config.json `ExportDir`，设置面板带"浏览…"按钮，默认 exe 旁 `exports\`——
  老阅读器 WebView2 下载目录语义）。核心 `Export/GuiExport.cs`
  复用 Offscreen+MfH264Writer，**共享舞台的 AssetStore/LayerGraph**（导出时全缓存
  命中、只读，Hidden 层状态=所见即所得，且不再重复解码几百 MB 图集），自有
  skeletons/compositor/GpuRaster 在工作线程跑，不挡播放。配套改动：AssetStore 三个
  Load 统一 `_loadLock`（配方切换的缓存写与导出线程的缓存读会撞 Dictionary）；
  StageContent 暴露 Store/Graph/Gates 只读访问。gif 未做（新代码无 gif 编码器）。
  同批界面修正：图层面板收起后只留完整 `+` 按钮（原 36px 把按钮裁没）；
  舞台 HUD 浮层删除，backend·recipe·fps 合并进顶栏右侧一行状态。

### 优化 backlog（不阻塞 M5，按收益排序）

1. ~~**重配方 GPU 慢路径**~~ **已修复（2026-08-27）**。
   **根因：Ganesh 纹理资源缓存抖动**——Skia 默认预算 256MB < 重配方图集总量
   （Brant 5 spine 图集 >300MB），每帧驱逐+重传纹理，CPU 提交 504ms/帧。
   诊断矩阵实证：--noblend/--noclip/--noaa 无改善；--skip spine 1.2ms（全在 spine）；
   --flat（无纹理）8.5ms（60x）；--cache-mb 2048 → 28ms（18x）→ 锁定缓存。
   **修复**：`GpuRaster.SetCacheBudgetFrom(store.TextureBytes)`（纹理字节×2+256MB，
   钳 512MB-4GB；预算是上限不是分配），mp4/shot 均已接入。
   **验证**：Brant 2s 导出 34.4s→2.2s（15.6x）；修复前后 GPU mp4 30 帧逐帧 L1=0.000；
   GPU vs CPU L1=0.004；轻配方 anjier 无回退；compose-smoke vs shot--cpu L1=0.000。
   （Iris Xe 当时与 4060"同病"即同因，理论上同修，未在集显实测。）
   **诊断开关保留**（mp4/shot 通用）：`--diag`（分阶段计时 pose/draw/read/flip/encode）、
   `--noclip --noblend --noaa --flat --only <kind> --skip <kind> --cache-mb N`。
   **舞台侧同修（21157b7，2026-08-27）**：GUI 舞台 GPU lease context（Avalonia 全局
   GRContext，与导出 headless context 不是同一个）同样有此抖动。预算公式抽为
   `GpuRaster.BudgetFrom` 共用，`AppStage.SkiaOp.Render` 按 context/budget 变化时
   `SetResourceCacheLimit`（配方切换图集变大也覆盖）。验证：Brant_qte 舞台预算 1024MB，
   首帧暖机 72ms 后 draw EMA 稳定 2-3ms（渲染线程 draw EMA 探针 1/s 写 stage_debug.log——
   HUD fps 只计 UI 线程 tick，看不到渲染线程卡顿，此探针补盲区；
   **2026-08-27 起改 opt-in**：`WUWA_STAGEPROBE=1` 才写，默认不再常写文件）。`SetResourceCacheLimit`
   纯性能旋钮不改渲染输出，无需像素对拍。
2. ~~**重配方 CPU 光栅旧疾**~~ **已修复（2026-08-27，两个独立根因叠加）**。
   **根因 A（主凶，~500x）：`SKImage.FromEncodedData` 惰性解码**——lazy 图像给不了 CPU
   光栅管线 texture gather 直接像素，多页图集轮换采样时（Brant_qte 6×4096²）每个
   DrawVertices 反复重付编解码工作。**铁证 A/B**（tri-dump 转储真实调用逐条重放，同几何
   同纹理同 blend）：lazy 200.3s vs 先 `SKBitmap.Decode` 再 `FromBitmap` 0.70s，**287×**。
   修复：`AssetStore` 两处（atlas 页 + layer 图）全部改急切解码；像素中性（改前改后
   serial L1=0）。
   **根因 B（次凶）：单线程扛不动 2560×1440×650× overdraw**——加 `StripedCpu` 条带并行
   光栅（W worker×W×4 交错条带，每条带全场景+设备空间三角形级剔除+Nearest 拼接）。
   **修复后实测（Brant_qte t=35）**：serial 120s→0.13s 条带 16w（930×）；mp4 --cpu
   30 帧导出 8.1s，draw 222ms/帧；**CPU 后端首次反超 GPU（2.2s/帧）10×**。
   条带输出 run-to-run L1=0（确定性的）；vs serial 有 ~0.006% 像素 AA 舍入差
   （边缘被条带裁剪后 fixed-point 亚像素相位差，非边界对齐问题，视觉无感）。
   诊断遗产：`tri-bench`/`tri-dump` CLI（几何转储+重放微基准，本次定位根因的利器）、
   `WUWA_STRIPWORKERS/STRIPBANDS/STRIPDIAG(1|2|3)`、`WUWA_NOSTRIP=1` 回退串行。
   **GUI 舞台侧同修（同日续）**：`StripedCpu.RenderBands` 抽为通用核心（导出拉伸 fit 与
   舞台 letterbox fit 共用）；`StageContent.DrawStriped` 共享 `DrawImpl` 单一变换源
   （serial/条带永不漂移）；AppStage CPU 分支接入。**三个连环坑（全部 dotnet-stack 抓
   冻结堆栈定位，工具值得记住）**：
   ①急切解码把 6×4096² 解压压在 UI 线程 → 配方加载即冻结 → `LoadRecipe` 改异步
   （后台解图、`loading…` 状态、序号守卫防旧加载覆盖新选择、信号量串行化 AssetStore）；
   ②**Avalonia 死锁**：条带让 `_wb.Lock()` 持锁窗口从 ~15ms 暴涨到几百 ms，点下拉框
   弹 Popup → UI 线程 `SyncCommit` Task.Wait 等渲染线程 → 渲染线程 `DrawBitmap` 等
   `_wb.Unlock` → 互锁永久"未响应"。修法：舞台先画离屏 surface（无共享锁），再短
   Lock 只做全帧 blit（2-4ms），代价每帧多一次拷贝、锁窗口缩到不可撞；
   ③自适应降档参数是 serial 时代调的：18ms 降档阈值把档位一路打进 0.35 地板，而地板
   档 h=279<384 触发条带禁用 → 回 serial → 钉死。修法：条带门降到 h≥128，阈值改
   降>30/升<14ms。**stage-bench CLI**（headless 复刻 GUI 帧泵，`--scale` 钉档 `--serial`
   A/B）为调参工具。实测 Brant_qte 1406×798：轻段 0.46 档 47fps、QTE 爆发段自动落
   0.35 保 25-30fps、全程平均 30+（修复前 HUD fps:1）；GPU 舞台不受影响（无降档）。
   **预览/导出分辨率完全分离**：`_cpuScale` 只作用于预览位图，导出永远 `--scale` 全分辨率。
3. **硬编零回读**（D3D12 texture 直喂 MF，省每帧 ReadPixels ~15MB + 行翻转拷贝）。
   触发条件：轻配方已是编码瓶颈（anjier 30ms/帧里渲染只占几 ms），这是轻配方继续提速的
   唯一方向。注意 MF 吃 D3D11 surface，D3D12→11 需 D3D11On12 共享，工作量中等。
   **前置已做一半（6e87a00，2026-08-27）：mp4 流水线化**——flip+encode 尾巴搬到 MTA
   工作线程与渲染重叠（anjier 1.0→0.7s、Brant 2.3→1.8s）。**坑：[STAThread] 主线程上
   创建的 MF COM RCW 被工作线程调用会列送回 STA 死锁**——所有 MF 对象必须创建+调用都在
   MTA 工作线程，跨线程只传 byte[]。验证：解码域 framemd5 管道 vs 旧 writer 逐帧
   IDENTICAL、run-vs-run IDENTICAL；字节级 md5 run-to-run 本就不同（旧代码亦然，H264
   编码器非确定，**别拿字节 md5 当验收标准**）。剩余：D3D11On12 共享 surface + MF
   IMFVideoSampleAllocatorEx 才能真正消 ReadPixels+flip。
4. ~~GPU 纹理预上传缓存~~：**已证伪，别重做**（Brant 换 N 卡带宽翻倍耗时不变，瓶颈不在上传）。

### 已完成里程碑

- **M3** ✅(2026-08-26)：LayerGraph/SequenceGates/Compositor + 图层面板/传输控制/档案选择，见上节
- **M4** ✅(2026-08-27)：shot/mp4 CLI + 离屏 PNG(1x/nativeK) + MF Sink Writer H264 +
  GPU 默认（headless D3D12）/CPU 兜底，见"已完成"节
- **M5** ✅(2026-08-27)：设置面板 + trim 安全 + Oodle/BC7 + e2e + README + 30.3MB 单文件发布，
  见"M5 发布"节

参考源（移植对照表在 rewrite-plan §6）：
- 旧播放器逻辑：`F:\deeplearning\spine-player\spine_4.1\cgplayer\cgplayer.html`（940 行，核心是 load()/drawFrame()/renderFrames()）
- 旧 C#：`F:\deeplearning\spine-player\cg_toolbox\src\`
- spine 渲染器参考：`vendor/spine-runtimes/spine-monogame/spine-monogame/src/SkeletonRenderer.cs`
- spine-ts canvas renderer（旧播放器行为的 ground truth）：
  `F:\deeplearning\spine-player\spine_4.1\EsotericSoftware-spine-runtimes-77a5db0\spine-ts\spine-canvas\src\`

## spine-smoke 诊断 flags（M2 排查遗产，M3/M4 仍有用）

`--dump`（槽 blend/alpha/region/bbox；Watch={"a5","guang5","nv1","a1"} 打全量 UVS/TRIS/WV）、
`--slotviz`、`--onlyslot X`/`--skipslot X`（**精确匹配**，Contains 坑过两次：a1 带上 a10/a12）、
`--upto N`（drawOrder 前 N 槽）、`--noclip`、`--texdump`（读回页面 SKImage 原始字节）、
`--stage`（1280x800 + 深灰清底 + fit 变换，复刻舞台）、`--frames N`（N 次增量摆姿+整帧重画，复刻帧泵）。

## 性能诊断 CLI 速查（2026-08-27 CPU 光栅战役遗产）

- `tri-dump --r X --t N --max M --out calls.bin`：转储真实 DrawVertices 调用
  （几何+UV+CTM+blend+页尺寸），serial 转储（内部自动 WUWA_NOSTRIP）。
- `tri-bench --replay calls.bin [--h 23] [--real <atlas目录|目录!>]`：重放微基准；
  `--real` 用真实图集页轮换（`!` 后缀=急切解码 A/B——lazy vs eager 差 287× 就是它测出的）。
- `stage-bench --r X [--sec 8] [--w 1406 --h 798] [--scale 0.5] [--serial]`：headless
  复刻 GUI 帧泵（含自适应 EMA），调降档阈值用。
- `WUWA_STRIPWORKERS=N`（工人数）、`WUWA_STRIPBANDS=N`（条带数）、
  `WUWA_STRIPDIAG=1|2|3`（1=worker 汇总 2=+逐条带 ms 3=+calls/tris/devarea 计数器）、
  `WUWA_NOSTRIP=1`（回退串行）、`WUWA_STAGEPROBE=1`（舞台 stage_debug.log）。
- **冻结/死锁排查**：`dotnet tool install -g dotnet-stack` → `dotnet-stack report -p <PID>`
  抓全线程托管堆栈（本轮两个 GUI 冻结都是它定案的）。

## 旧验证环境速查

- 旧 serve：`cd cg_toolbox/publish && ./WuwaCgToolbox.exe serve`（54846）；
  cgplayer 截图 URL：`http://127.0.0.1:54846/app/cgplayer.html?r=<recipe>&mode=shot&t=<秒>&cb=$RANDOM`
  （**必须加 cb**，Chrome 对同 URL 有截图缓存）；探针页 `test_output/probe_upto.html?upto=K`、
  `probe_slot.html?slot=NAME`，路由前缀 `/wuwa_unpacked/`。
  **Chrome --screenshot 必须给绝对路径**。
- `node build/probe_ts.cjs <t>`=旧 runtime 槽状态地面真值（spine-ts bundle eval）。
- 窗口截屏验证法：exe 后台起 → sleep 7 → **AppActivate 置前**（见坑表）→
  `python -X utf8 -c "from PIL import ImageGrab; ImageGrab.grab().save('build/x.png')"` → taskkill。
- python 中文输出先 `sys.stdout.reconfigure(encoding='utf-8')` 或用 `python -X utf8`。

## 已踩坑速查（别再踩）

| 坑 | 解法 |
|---|---|
| Program Files 的 dotnet 无 SDK | 用 `$LOCALAPPDATA/Microsoft/dotnet/dotnet.exe` |
| **构建失败时 exe 是旧的，渲染数字会骗人（被坑两次）** | `grep "error CS"` 无输出≠成功；构建后核对 dll 时间戳 |
| **exe 被残留进程占用导致构建失败 MSB3021** | 构建前 `taskkill //IM WuwaSpinePlayer.exe //F` |
| Avalonia 12：`Panel.Render` 密封（v11 起） | GPU 绘制走 Control 子类 Render + `context.Custom(op)` |
| Avalonia 12：`ICustomDrawOperation.Render` 参数是 `ImmediateDrawingContext` | using Avalonia.Rendering.SceneGraph |
| `ISkiaSharpApiLeaseFeature` 在 12.1 无 XML 文档（搜文档=没有≠已删） | 实际存在，用即可 |
| **Avalonia 12：DispatcherTimer@Render 不触发、无 CompositionTarget.Rendering** | 后台线程泵 `InvokeAsync(Tick)+Delay(15)`，见"舞台帧泵"节 |
| **SKCanvas 跨帧复用：变换不复位会逐帧累积（黑屏）** | 整帧 `Save/Restore`；GPU lease 勿 `ResetMatrix`（会抹掉 DPI 缩放） |
| SkiaSharp 4：文本=`SKFont`；`DrawImage` 要 `SKSamplingOptions`；`ClipRect`（非 ClipSKRect） | 照 src 现有写法抄 |
| SkiaSharp 4 `DrawVertices` 数组重载按 Length 推断计数（无 span 重载） | 每次画精确尺寸数组，勿复用 grow-only 缓冲 |
| AssetRipper DXT/BC 解码返回 (int, byte[]) 元组 | 见 Toolbox/TextureExport.cs 的 Dxt1/BC4 包装 |
| 单文件发布混入 105MB 原生 pdb | `-p:DebugSymbols=false`（已固化进发布参数） |
| spine 4.1 无 `Skeleton.Physics`（那是 4.2） | `skeleton.UpdateWorldTransform()` 无参 |
| spine-csharp `Atlas` ctor 吃 TextReader | `new Atlas(new StringReader(text), dir, loader)` |
| 后台起的窗口被最大化终端挡住，截图全黑误判 | 截图前 `powershell (New-Object -ComObject WScript.Shell).AppActivate('WuwaSpinePlayer')` |
| **GPU lease canvas 上 `SKCanvas.Clear` 淹没整个窗口渲染目标**（无视 op 边界，首帧 clip=整窗） | 舞台清底用 `DrawRect(0,0,w,h)`；UI 异常先跑 `--cpu` 对比定位 |
| UI 元素"没渲染"实为窗口底边滑出屏幕（150% DPI 下 860 DIP=1336px） | 先可视化树 dump（Bounds/IsVisible）再动绘制；窗口已默认最大化 |
| Windows 控制台 GBK | python 输出中文先 `sys.stdout.reconfigure(encoding='utf-8')` |
