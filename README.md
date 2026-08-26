# WuwaSpinePlayer

鸣潮 spine CG 档案播放器 · 纯原生 C# 重写版（原 cg_toolbox：.NET + WebView2 内嵌网页）。

单文件 exe：解包（CUE4Parse）→ 配方（RecipeBuilder）→ Skia 合成渲染（GPU 优先 /
CPU 自动回退）→ 导出 PNG / MP4(Media Foundation) / GIF。无 WebView2、无运行时安装、
无 GPU 硬性要求。跳过 UINiagara 粒子层（9/227 份 CG 缺粒子，其余层正常合成）。

## 状态

- **M0 完成**：spine-csharp 4.1.56 vendor 入仓（@77a5db0）；Avalonia 12.1.1 +
  SkiaSharp 4.151.1 + CUE4Parse 1.2.2 双后端审计 shell；trim+压缩单文件 **28.7MB**
- **M1 完成**：toolbox 移植（Unpacker/RecipeBuilder/TextureExport/Config），
  去 Niagara、新增 LevelSequence 导出；`recipe-test` 227 金标准全绿
- M2-M5：渲染内核 → 合成与 UI → 导出与 shot → 发布（见 docs/rewrite-plan.md）

## 用法（当前）

```
WuwaSpinePlayer.exe                    # 播放器窗口（M0 审计 shell）
WuwaSpinePlayer.exe --cpu              # 强制 CPU 光栅
WuwaSpinePlayer.exe extract [关键字]    # 解包（需 config.json）
WuwaSpinePlayer.exe recipe-test        # 227 金标准对拍
WuwaSpinePlayer.exe version
```

## 构建

.NET 10 SDK（用户目录安装即可）。开发构建：

```
dotnet build src/WuwaSpinePlayer/WuwaSpinePlayer.csproj
```

发布（单文件 trim+压缩，约 29MB）：

```
dotnet publish src/WuwaSpinePlayer/WuwaSpinePlayer.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=true -p:TrimMode=partial \
  -p:DebugType=none -p:DebugSymbols=false -o publish
```

需将 `oo2core_9_win64.dll` 放到 exe 旁（首次解包时自动下载）。

## 布局

```
src/SpineRuntime/        spine-csharp 4.1.56（vendor 源码直编，见 vendor/spine-runtimes/VENDOR_COMMIT.txt）
src/WuwaSpinePlayer/     应用：Avalonia 壳 + Toolbox（解包/配方）+ 渲染/导出
tests/golden/            227 份配方金标准 + prefab_list.txt（recipe-test 基线）
vendor/spine-runtimes/   EsotericSoftware spine-runtimes 稀疏拷贝（spine-csharp + spine-monogame 参考）
docs/rewrite-plan.md     重写方案与决策记录
```
