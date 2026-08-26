# WuwaSpinePlayer 原生重写方案（纯 C# exe，跳过 UINiagara）

日期：2026-08-26（v2，替换 webui 方案）
来源：对 `F:\deeplearning\spine-player\cg_toolbox` 全量代码调研（~3000 行 C# + 3555 行 JS）
目标排序：**① 依赖尽量少 ② 系统要求最低 ③ exe 包体最小**（在此前提下保留播放/导出全功能）

---

## 1. 非目标与整体删除清单

- 不走 webui / 不内嵌浏览器：`AssetServer.cs`(317) + `WebViewShell.cs`(142) + `settings.html` + EmbeddedResource 嵌入 + WebView2 Runtime 依赖**全部删除**，`serve` 模式取消
- 跳过 UINiagara：删 `NiagaraExporter/VectorFieldExport/MeshExport/MaterialExport.cs`（−813 行）、`vvm.js + niagara_*.js + m5_test.html`（−2259 行）、cgplayer 全部 fx 分支；`RecipeBuilder` 去 `NiagaraLayerInfo`；`Unpacker` 去 ns 导出。9/227 份含粒子 CG 缺粒子层，其余正常
- 不要求安装 .NET 运行时（self-contained）、不要求 WebView2、不硬性要求 GPU（CPU 光栅即可跑）

## 2. 现状盘点（保留部分）

| 模块 | 行数 | 处置 |
|---|---|---|
| `Unpacker.cs` | 337 | 移植，去 ns 导出，**新增 LevelSequence 导出**（见 §5.3） |
| `RecipeBuilder.cs` | 855 | 移植，去 Niagara 字段；输入仍为 fmodel 风格 JSON 文档 |
| `TextureExport.cs`+`PngWriter.cs` | 179 | BC 解码保留（AssetRipper.TextureDecoder）；PNG 编码改走 Skia，删自写 PngWriter |
| `Program/Config/App/RecipeGoldenTest` | 342 | 移植；GoldenTest 路径参数化，金标准 **227 份配方 vendor 进本仓库** |
| `cgplayer.html` | 940 | **唯一真正的重写**：JS→C#，canvas2D→Skia（API 几乎 1:1） |

数据面不变：配方 JSON 格式、`wuwa_unpacked/` 镜像布局、.skel/.atlas 资产。

## 3. 目标架构

单 csproj（`WuwaSpinePlayer.csproj`，WinExe），零前端工具链、零 Node。

```
渲染管线（每帧）:
  LayerGraph (图层树/有效alpha/序列门控)
    → Compositor (SKCanvas: 变换/混合/alpha)
      → SkiaSpineRenderer (spine 骨骼层)
      → DrawRect / DrawImage / DrawText (sprite/texture/text 层)
    → SKSurface(CPU 光栅, 窗口分辨率)
      → WriteableBitmap 拷贝 → Avalonia Image 上屏 (UI 框架即宿主)

导出（离屏, 像素确定性）:
  同一 Compositor → 离屏 SKSurface(原生分辨率, 定步长)
    → PNG: SKImage.Encode
    → MP4: Media Foundation Sink Writer (系统自带 H.264 软编)
    → GIF: 移植 gif.js 量化+LZW (~400 行)
```

### 3.1 依赖清单（全部家当）

| 依赖 | 类型 | 体积影响 | 为什么必须留 |
|---|---|---|---|
| CUE4Parse | NuGet | ~3-4MB | pak 挂载/AES/Oodle/属性读取，Node/C++ 之外唯一可行实现 |
| AssetRipper.TextureDecoder | NuGet | ~0.3MB | BC1/3/5/7→RGBA，纯托管，重写不现实 |
| SkiaSharp | NuGet(+libskia 原生) | ~5-6MB(压缩后) | 唯一大件：一次拿到混合模式/贴图三角形(逐顶点色)/系统字体文本/PNG 编码/CPU+GPU 双后端，替代 5 个小依赖；**与 Avalonia 对齐版本共享同一 libskia，不双份** |
| Avalonia | NuGet | ~5-8MB(压缩后增量) | UI 框架（2026-08-26 决策，见 §3.2）；trim/AOT 友好、Skia 同源、XAML 可换肤 |
| spine-csharp 4.1 | **vendor 源码** | ~0.4MB | 本地 runtimes 树是稀疏检出（只有 spine-c/spine-ts），需从同 repo 4.1 分支拉取后直接编入 csproj，零 NuGet |
| CsWin32 | **仅编译期** source gen | 0 | Win32/MF interop 按需生成，无运行时包 |
| oo2core_9_win64.dll | sidecar（沿用现状自动下载） | ~2.6MB | 鸣潮 pak 为 Oodle 压缩，无替代 |
| 系统组件 | 不随包分发 | 0 | mf.dll+mfplat（MP4 编码）Win10 自带；d3d11（GPU 加速）可选，缺失/失败自动回退 CPU；**不需要 WebView2** |

（CsWin32 仅编译期 source generator，不占运行时体积；oo2core 是现状既有 sidecar。）

构建链 = `dotnet publish` 一条命令（对比 v1 方案的 npm+vite+dotnet 两级链）。

### 3.2 UI：Avalonia（2026-08-26 决策：放弃手绘，换可维护性）

用户决策：UI 必须带框架，方便后续改版（旧 cgplayer 本身就经历过一次 HTML reskin——改版是真实迭代需求）。选 Avalonia，理由按序：

- **Skia 同源**：Avalonia 自身经 SkiaSharp 光栅；对齐版本后**共享同一 libskia**，不双份体积。舞台 = Compositor 渲染窗口分辨率 SKSurface(CPU) → memcpy 进 `WriteableBitmap` → `Image` 控件（1600×900 BGRA 每帧 ~5MB 拷贝，亚毫秒级）；性能不足再换 `NativeControlHost` 子 HWND + BitBlt 零拷贝路径
- **trim + Native AOT 友好**：唯一保住 M6 冲刺的框架（WinForms/WPF 反射重、WPF 不可 trim）——与包体目标不冲突
- **XAML 换肤**：切角/青色暗色系做成 Styles/Resources 一次落地，后续改 UI = 改 XAML，不动渲染内核；MVVM 基建用 CommunityToolkit.Mvvm（source-gen，0 运行时体积）
- 排除项：WinUI3/MAUI（需 Windows App Runtime，违反"系统要求最低"）、WPF（trim 差、无 AOT）、WinForms（要这套自定义皮肤就得 owner-draw 全套自绘，"方便改 UI"不成立；保留为 M0 实测不合格时的回退宿主）

**回退开关**：若 M0 实测 Avalonia 体积/集成不可接受 → WinForms 宿主 + 同一渲染内核（+4MB，M6 作废），架构不变。

### 3.3 渲染后端：GPU 优先（D3D11），CPU 自动回退（2026-08-26 决策）

实时播放渲染链（按可用性自动降级，运行时探测，无需用户配置）：

```
① GPU 直绘(零拷贝): Compositor → Avalonia GPU SKCanvas(ICustomDrawOperation)
    — Avalonia Win32 自带 Skia+GPU 渲染上下文，舞台画在同一张 GPU canvas 上，
      纹理(SKImage)按 GRContext 缓存，无回读无拷贝
② CPU 光栅回退: Compositor → SKSurface(raster, 窗口分辨率) → WriteableBitmap → Image 控件
    — 触发条件: GPU 上下文创建失败 / 远程桌面(RDP) / 驱动黑名单 / 用户强制 --cpu
    — 探测点: 启动时试创建 GRContext / 检查 RenderInterface；失败静默降级并在状态栏标注
```

- 两条路径共享同一 `Compositor.Draw(SKCanvas)` 内核与同一套纹理缓存管理（键控 GRContext），UI 层不感知后端差异
- **导出/shot 跟随后端选择（GPU 优先，`--cpu` 全局强制 CPU）**：
  - GPU 导出 = 离屏 GPU SKSurface → readPixels 回读 → MF/GIF/PNG。光栅在 GPU，仅每帧一次回读（离线导出不敏感），原生分辨率(可达 5120×2880)全速；且与 GPU 预览**所见即所得**（同后端同光栅）。后续可选优化：D3D11 纹理直喂 MF 硬编，零回读
  - CPU 导出 = 兜底路径，同时是 **e2e/金标准基线的固定后端**（跨机器逐字节可复现）
- **确定性分级**（2026-08-26 修订）：
  - 同机两次运行像素一致 —— **两后端都保证**（GPU 光栅同硬件同输入是确定的；这是 e2e 对拍的实际需求）
  - 跨机器/驱动逐字节一致 —— 仅 CPU 后端保证（只有 e2e 基线需要，用户导出 MP4/GIF/PNG 不需要，视觉无损即可）
- 暂停时仅脏区重绘（liveDirty 方案）在两条路径下同样适用
- D3D11 上下文经 Avalonia/SkiaSharp 自身机制获得（libskia 已含 GPU 后端，**不新增任何依赖**；不引 Silk.NET/SharpDX）

### 3.4 视频编码：Media Foundation，不带 ffmpeg

ffmpeg sidecar +80MB，直接排除。Win10/11 系统自带 H.264 软件编码器（MF Sink Writer），COM interop 经 CsWin32 生成约 400-600 行，输出 .mp4 零体积成本。极旧机器无编码器时明确报错（不再做 webm 实录回退——浏览器没了，MF 是系统级保障）。

## 4. 系统要求与包体预算

| | 旧 WuwaCgToolbox | 本方案（M5 发布） | AOT 冲刺（M6，可选） |
|---|---|---|---|
## M0 审计结果（2026-08-26 实测）

| 配置 | 体积 |
|---|---|
| 全家桶单文件（无 trim） | 52.5MB（混入 105MB 原生 pdb，须 `-p:DebugSymbols=false`） |
| trim(partial) 散文件（去 pdb） | 64MB / 150 文件 |
| **trim(partial) + 单文件压缩（M5 基线）** | **28.7MB 实测**（预估带 26-32MB 内） |

- 依赖版本落定：Avalonia 12.1.1 / SkiaSharp 4.151.1 / CUE4Parse 1.2.2.202608 / TextureDecoder 2.6.2 / spine-csharp 4.1.56（vendor @77a5db0，.git 已剥，4.9MB）
- **Avalonia 12 破坏性变更（实测踩坑）**：`Panel.Render` 密封（v11 起）；`ICustomDrawOperation.Render` 收 `ImmediateDrawingContext`；`ISkiaSharpApiLeaseFeature` 仍在但无 XML 文档（别信文档搜不到就当删了）。GPU 直绘路径按 Control 子类 + `context.Custom(op)` 实现，可用
- SkiaSharp 4.x API 变化：文本走 `SKFont`（`SKPaint.Typeface/TextSize` 已删）、`DrawImage` 带 `SKSamplingOptions`、`ClipRect`、`SKShader.CreateLinearGradient` 静态工厂
- 双后端 smoke 通过：GPU/`--cpu` 两模式进程存活、无 demote、渲染内容有（像素统计验证金色纹理+高颜色多样性）；pdb 陷阱与 `-p:DebugSymbols=false` 已固化进发布参数
- 未做：WriteableBitmap 路径的 60fps 精确帧率（M2 用真实 CG 帧测，测试图案过轻无意义）

| exe 体积 | 40+MB 实测 | **~26-32MB 估**（self-contained+trim+压缩单文件，含 Avalonia） | **~12-18MB 估**（Native AOT；Avalonia AOT 友好，仍可行） |
| WebView2 Runtime | 必须 | **不需要** | 不需要 |
| .NET 运行时 | 无需(已内嵌) | 无需 | 无需 |
| GPU | WebGL(粒子) | **可选**（有则 GPU 直绘加速；RDP/无驱动自动回退 CPU，功能完整） | 同左 |
| 最低系统 | Win10 1803+ | Win10 1809+ x64 | 同左 |
| sidecar | oo2core | oo2core（自动下载，不变） | 同左 |

数字标注"估"的项由 M0 实测校准。

## 5. 里程碑

| | 内容 | 验收 |
|---|---|---|
| **M0 尺寸审计 spike**（半天） | 拉 spine-csharp 4.1 入仓；空壳 Avalonia exe 分别加 CUE4Parse / SkiaSharp / Avalonia `publish -p:PublishTrimmered` 实测增量；验证两条上屏路径（GPU `ICustomDrawOperation` 直绘 / CPU WriteableBitmap）60fps 播放一条龙 + 强制降级开关 | 体积表（实测），确定 trim 策略与宿主（Avalonia 或 WinForms 回退）；双路径切换可用 |
| **M1 toolbox 移植** | Unpacker（去 ns、加 LevelSequence 导出）/RecipeBuilder（去 Niagara，暂留 Newtonsoft）/TextureExport（BC→RGBA→Skia PNG）；金标准 vendor 入仓，GoldenTest 参数化 | recipe-test 227 金标准全绿；对同 pak 解包产物与旧版语义一致 |
| **M2 渲染内核** ✅(2026-08-26) | SkiaSpineRenderer（spine-csharp 加载 .skel/.atlas，对照 spine-ts canvas renderer + spine-monogame 混合/双色调色/裁剪行为）+ 舞台集成双路径（GPU ICustomDrawOperation 直绘 / CPU WriteableBitmap，运行时探测自动选择，`--cpu` 强制开关） | 单骨架截图与旧播放器肉眼一致（两条后端各验一遍）；GPU↔CPU 切换无状态丢失 |
| **M3 合成与 UI** ✅(2026-08-26) | LayerGraph（图层树/effAlpha/序列门控）+ Compositor + Avalonia 图层面板/传输控制/档案选择（青色暗色系 XAML 皮肤） | 全部 227 配方浏览无错；抽查与旧 cgplayer 肉眼一致；GPU 路径帧率 ≥ CPU 路径 |
| **M4 导出与 shot** ✅(2026-08-27) | 离屏 PNG（1x/native，nativeK 反推）；MP4（MF Sink Writer，CPU 光栅帧源直喂——2026-08-27 决策：确定性优先于 GPU 回读速度，GPU 离屏/硬编零回读留作优化）；CLI：`shot --r X --t 3.2 --out f.png` / `mp4 --r X --dur 5 --out f.mp4`（~~GIF~~ 2026-08-27 用户决策砍掉） | 导出文件可播；shot 同机两次运行像素一致（CPU 管线天然确定，两次 L1=0 已验）；e2e 基线固定 `--cpu` 生成 |
| **M5 发布** | 设置面板（原 settings.html 内嵌化）；单文件 trim+压缩发布；oo2core 自动下载；e2e（python: CLI shot + pillow diff，移植 e2e_test.py）；README | 双击 exe 全流程；体积落表 |
| **M6 AOT 冲刺（可选）** | Newtonsoft→System.Text.Json JsonNode（RecipeBuilder 机械改写）；CUE4Parse 对象序列化去反射化（RecipeBuilder 直读 CUE4Parse 对象模型，金标准兜底）；Native AOT + 尖叫裁剪 | 若 CUE4Parse 反射点不可封 → 止损回 M5 产物（预期结局，故 M6 仅为奖金项） |

M0 顺序关键：spine-csharp 缺失与体积疑点最先消除。

## M2 验收结果（2026-08-26）

- **对拍达标**：spine-smoke CPU 光栅 vs 旧 cgplayer headless 截图，四帧
  t=0/0.5/1.0/1.5 L1=1.54/1.71/1.75/1.78（要求个位数），肉眼一致。输入数据新旧
  两侧逐字节一致（UVS/TRIS/WV、82 槽 drawOrder、世界 bbox 全部 dump 对比过）。
- **双后端舞台各验一遍**：GPU(canvas lease) 与 CPU(writeablebitmap) 均正确出图、
  动画播放、HUD 可读；GPU 无 demote、DPI 缩放正确。Debug 帧率 GPU ~47-62 / CPU ~14fps
  （CPU 慢在 82 槽每帧精确尺寸数组分配 + 全图 memcpy 上传，留待 M3/M4 优化）。
  **2026-08-27 补记**：CPU 已优化至 ~34fps（最大化）——槽级持久缓冲+shader 缓存+零拷贝上传仅 13→14，
  计时证明瓶颈为 CPU 光栅（58ms@1406x798 vs 11ms@485x372），主收益是自适应降分辨率（0.35-1.0，仅 CPU 路径）；
  优化前后逐像素 diff L1=0。详见 handoff "CPU 后端性能优化"节。
- **三个真实根因**（旧文档两个嫌疑点——图层 additive 未应用、rotate:90 UV 未处理——均已证伪）：
  1. AssetStore 双重预乘：`SKBitmap.Decode` 已是 premul 又手写 `rgb*=a/255` → `SKImage.FromEncodedData` 直接解码；
  2. SkiaSharp 4.151 `DrawVertices` 数组重载按 `array.Length` 推断计数，grow-only 复用缓冲尾部残留连成垃圾三角形 → 每槽精确尺寸数组（该版本无 span 重载）；
  3. 舞台 SKCanvas 跨帧复用，`Translate+Scale` 逐帧累积，N 帧后内容塌成亚像素（黑屏）→ 整帧 `Save/Restore`；**不可 `ResetMatrix`**（GPU lease canvas 自带 DIP→物理缩放，会被抹掉）。
- **Avalonia 12 帧泵**：`DispatcherTimer@Render` 实测从不触发、`CompositionTarget.Rendering`
  已删 → 后台线程 `InvokeAsync(Tick)+Delay(15)` 泵（AppStage），detach 时停泵。

## M3 验收结果（2026-08-26）

- **227 配方浏览无错**：`compose-smoke --all --t 1.0` pass=227 fail=0（离屏整帧合成，含图层树/门控/文本层）。
- **抽查与旧 cgplayer 肉眼一致**：Brant_qte t=35 全合成 16 层（5 spine+sprite+texture+门控）对旧 serve
  对拍 L1=1.64；seq 门控实证 t=1 红色闭幕 vs t=35 开幕正确切换，1x1 白占位纹理（T_Filter）被门控未糊屏；
  texture 层（UiItem_CG2_0haibao 海报墙 4 层）、text 层（UiItem_CG2_3manhua01 漫画 8 层）出图正常。
- **UI 双后端实机验证**：GPU(canvas lease) 与 CPU(writeablebitmap) 均出图；顶栏（档案+配方下拉+状态）、
  底栏（暂停/速度/缩放/t=）、右侧图层面板（眼睛 toggle/动画下拉）、HUD 全部渲染；Debug 帧率 GPU ~47-51fps。
- **一个真实根因（"新 UI 全黑"）**：GPU lease canvas 上 `SKCanvas.Clear` 无视 op 边界（首帧 clip=整窗），
  淹没整个窗口渲染目标，z 序在舞台下的栏位全被抹掉（CPU surface 只有舞台大小故不暴露）→ 舞台清底改
  `DrawRect(0,0,w,h)`（受矩阵约束，两后端安全）。排查插曲：底栏"被覆盖"实为 150% DPI 下窗口
  （1400x860 DIP=2100x1336 物理）底边滑出屏幕，可视化树 dump 证实布局从未异常 → 窗口改默认最大化。

## M4 验收结果（2026-08-27）

- **shot CLI**：`shot --r X [--t] [--scale 1|native] [--bg view|shot] --out x.png`。同机两次 L1=0；
  与同参数 compose-smoke L1=0（同一 Offscreen 管线）；`--scale native` 实证 Anke worldScale 0.8
  → nativeK=1.25 → 3200x1800，画面正确。
- **MP4 CLI**：`mp4 --r X [--t] [--dur] [--fps 30] [--scale 1|native] [--out]`。MF Sink Writer
  （CsWin32 0.3.183 生成互操作，H264 + 自翻转到 bottom-up RGB32）；ffprobe 实证 2560x1440@30
  h264/时长/帧数正确，native 3200x1800 可编码；抽帧对 shot 对拍 L1≈2.1（仅量化噪声，未翻转）。
- **重构零回归**：ComposeSmoke 改共用 `Export/Offscreen`（CreateLive/Advance/Frame），
  对重构前基线逐像素 L1=0；`Offscreen.Frame` 改显式 (w,h) 后 shot/compose-smoke 仍 L1=0。
- **recipe-test 227 绿**（CsWin32 引入后复跑）。
- **与原里程碑的偏差**：帧源定为 CPU 光栅（确定性优先），"GPU 导出显著更快"验收未执行
  ——GPU 离屏渲染/硬编零回读降级为后续优化项。
  **当日即被用户推翻并落地**（见下）。
- **GPU 帧源补落地（2026-08-27，用户要求）**：**默认 GPU、CPU 兜底、`--cpu` 强制**（shot/mp4 统一），
  `Export/GpuRaster.cs` = headless D3D12（CreateDXGIFactory1 枚举 adapter → D3D12CreateDevice
  → DIRECT queue → `GRContext.CreateDirect3D`；无窗口无 swapchain，ReadPixels 回读喂编码）。
  坑：`GrD3DGpu::Make` 要求 adapter/device/queue 三者非空，漏 adapter 返回 null。
  实证（Iris Xe）：GPU 同机两次 **L1=0**（原"确定性只能 CPU"论据在同机场景不成立）；
  GPU vs CPU 同帧 L1=0.043（纯光栅差异，肉眼一致）；3200x1800×60f **GPU 2.1s vs CPU 13.8s
  （6.6x）**，原里程碑"GPU 导出显著更快"验收达成。e2e 基线仍固定 `--cpu` 生成。
- **独显优先（2026-08-27）**：`EnumAdapterByGpuPreference(HIGH_PERFORMANCE)` 选卡
  （裸 `EnumAdapters1(0)` 在双显卡本上拿到的是核显——Iris Xe 而非 RTX 4060），
  adapter 名打进 backend 日志。基准修正：Brant CPU ~15s/帧是**旧疾**（GUI CPU HUD fps:1 实证，
  此前性能测量全在轻配方上做的，从未暴露）；Brant GPU 在 Intel/NVIDIA 上均 ~0.6-0.8s/帧
  （与硬件无关 → Skia Ganesh D3D12 对该配方裁剪/混合绘制模式的慢路径，非带宽非光栅），
  但仍比 CPU 快 ~20x。结论：GPU 默认对所有配方成立，Brant 级重配方的 GPU 慢路径留作
  专项排查（候选：裁剪 stencil、PSO 变体重编译、DrawVertices 慢路径）。

## 优化 backlog（2026-08-27 盘点，不阻塞 M5，按收益排序）

1. **重配方 GPU 慢路径**：Brant（16 层 5 spine）0.6-0.8s/帧，Iris Xe 与 RTX 4060 同病
   → 与硬件/带宽无关，Ganesh D3D12 对该配方绘制模式的慢路径。候选：裁剪 stencil /
   PSO 变体重编译 / DrawVertices 慢路径。入手：导出加隐藏诊断开关逐项关闭对比计时。
2. **重配方 CPU 光栅旧疾**：Brant ~15s/帧，GUI 舞台 CPU HUD fps:1（旧疾非回归）。
   CPU 兜底在重配方上不可用；舞台有自适应降分辨率，导出没有。
3. **硬编零回读**：D3D12 texture 直喂 MF（需 D3D11On12 共享），省每帧 ReadPixels+翻转拷贝。
   轻配方已编码瓶颈（anjier 30ms/帧渲染只占几 ms），这是轻配方继续提速的唯一方向。
4. ~~GPU 纹理预上传缓存~~：已证伪（N 卡带宽翻倍耗时不变），别重做。

## 6. 移植对照表（cgplayer.html → 原生模块）

| JS（cgplayer.html） | C# 模块 | 备注 |
|---|---|---|
| fillRecipePicker | `RecipeIndex`：扫 OutputDir/recipes | 原 /api/recipes 逻辑内联 |
| loadAtlas（TextureAtlas+CanvasTexture） | spine-csharp `Atlas` + SKBitmap 缓存 | spine-csharp 自带 atlas 解析 |
| load() 图层分类/effAlpha 链/parentOf(depth) | `LayerGraph.Build` | 纯数据结构，直译 |
| 序列门控（fetch seq JSON→MovieScene 解析→seqActive） | `SequenceGates` | **新依赖 LevelSequence 导出**（§5.3） |
| drawFrame/layerRect/blend | `Compositor.Draw(SKCanvas)` | globalAlpha→paint alpha；lighter/multiply/screen→SKBlendMode.Plus/Multiply/Screen；setTransform→Concat |
| spine 绘制 | `SkiaSpineRenderer` | DrawVertices(逐顶点色+UV) 反而强于 canvas 版 |
| shot 模式（?mode=shot） | `ShotCommand` CLI | title='READY' 约定作废，进程退出码即结果 |
| renderFrames/encodeMp4 | `Export/OffscreenRenderer`+`MfMp4Writer` | 定步长循环直译；webm 回退删除；~~encodeGif/GifWriter~~（GIF 已砍，§8） |
| nativeK/maxDur 预填/fps 联动 | `Export/ExportOptions` | 直译 |
| T_CommonDefault_UI 跳过、sprite 黑白猜测、close-overlay 定势 | `LayerGraph` 内同名规则 | 直译，含注释 |
| 图层面板/底栏/设置页 | `Ui/`（Avalonia XAML + 青色暗色系 Styles） | 设计语言移植（切角/青色/暗底）为资源字典，改版只动 XAML |
| fail/status | `StatusLine` + 日志文件 | GL probe 系列删除 |

### 6.1 新增：LevelSequence 导出（旧 exe 的历史缺口）

旧版 exe 模式从不导出 LevelSequence，序列门控只有 dev 模式（fmodel dumps）生效。原生版 `Unpacker` 在配方导出后：收集各配方 `levelSequences` 引用的包 → CUE4Parse 加载 → fmodel 风格 JSON 落盘到 `LevelSequence/`，与 dev 模式同构，`SequenceGates` 直接消费。小增量，修好 CG2_1 类 PnlFilter 门控。

## 7. 风险与回退

| 风险 | 概率 | 缓解 |
|---|---|---|
| CUE4Parse 在 trim/AOT 下反射断裂 | 中 | M0 实测；M5 用保守 trim；M6 是奖金项且有明确止损线 |
| MF interop 工作量超预期 | 低中 | CsWin2 生成；最坏 ffmpeg sidecar 作可选包（不进默认发布） |
| CPU 回退路径大 CG 帧率不足（RDP/无 GPU 机器） | 低中 | 按窗口分辨率渲染+脏区重绘；实测若不足可加"半分辨率回退"档（仅回退路径生效） |
| GPU 与 CPU 路径渲染结果细微差异（跨驱动） | 低 | 同一 Compositor 内核，差异仅亚像素 AA 级；e2e/金标准基线固定 `--cpu`（跨机器可复现）；用户导出跟随后端、同机确定即可 |
| ~~gif.js 移植枯燥~~ | — | 2026-08-27 用户决策：GIF 砍掉，只做 PNG/MP4 |
| spine-csharp 4.1 与资产细微不匹配 | 低 | 同一 commit 树的 spine-ts 已跑通全部 227 配方，格式一致；M2 单骨架先验收 |
| Avalonia 体积/集成超预期 | 中 | M0 先验：WriteableBitmap 帧率 + trim 实测；不合格换 WinForms 宿主（+4MB，M6 作废，渲染内核不变） |

## 8. 决策记录

- **SkiaSharp 而非 D3D11 裸写**：混合模式/文本/PNG/三角形一次到位，与 canvas 2D 语义 1:1 把 940 行移植变成"改 API 名"；裸 D3D11 省 ~4MB 但多写 1500+ 行且文本/编码全自担——违背"依赖少+包体小的边际收益"权衡
- **UI 框架 = Avalonia（2026-08-26 用户决策）**：手绘方案省 ~6-10MB 但每次改 UI 都是重写控件；Avalonia Skia 同源不双份、AOT 友好保住 M6、XAML 换肤接住"方便改"需求。代价：压缩后 +5-8MB（总体积估 26-32MB，仍小于旧版 40+）。WinForms 保留为 M0 不合格时回退宿主
- **MF 而非 ffmpeg**：+0MB vs +80MB，Win10 系统级保障
- **GIF 导出砍掉（2026-08-27 用户决策）**：只做 PNG/MP4，gif.js 移植（neuquant）不做，M4 范围随之缩小
- **M4 帧源 = CPU 光栅（2026-08-27）**：导出（shot/MP4）固定走已验证的 CPU 离屏管线，同机逐字节确定、
  实现已在手；原计划"GPU 离屏回读喂编码"降级为优化项（headless GRContext 未验证，且导出是离线批处理，
  确定性的权重高于帧率）。覆盖 2026-08-26"导出同策略 GPU 优先"决策的导出侧
  **→ 同日修订**：用户质疑字节级确定性非硬需求并要求试 GPU；headless D3D12 落地
  （GpuRaster），同机两次 L1=0、比 CPU 快 6.6x。最终格局：**GPU 默认 + CPU 自动兜底
  （TryCreate 失败回退）+ `--cpu` 强制**（e2e 基线用），硬编零回读仍为后续优化项
- **GPU 优先 + CPU 回退，导出同策略（2026-08-26 用户决策）**：实时播放与导出均 GPU 优先（导出 = 离屏 GPU 光栅 + 每帧回读，与预览同后端所见即所得；旧网页播放器本就从 GPU canvas 出帧，这是现任行为）；RDP/无驱动/黑名单自动降级 CPU，`--cpu` 全局强制。确定性分级：同机两次一致两后端都保；跨机器逐字节一致仅 CPU（且只有 e2e 基线需要）
- **金标准 vendor 入仓**：GoldenTest 不再依赖 F:\ 绝对路径，仓库自包含可回归
