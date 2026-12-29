# 横排性能基准

从仓库根目录运行独立控制台项目。使用仓库固定的 .NET SDK 和随附的京华老宋字体。项目未加入解决方案和 CI，无新增 NuGet 包。

```sh
dotnet workload restore Libzora.sln
dotnet build -c Release tests/Libzora.Layout.Benchmarks
DOTNET_TieredCompilation=0 dotnet tests/Libzora.Layout.Benchmarks/bin/Release/net10.0/Libzora.Layout.Benchmarks.dll
```

每次运行在临时目录生成长中文、数字和科学单位混排、带内嵌 CSS 和 PNG 的 XHTML 三组章节，退出时清理。视口为 390 × 844，字号 18，行高 1.65。每组输出 UTF-16 长度、全章页数、第一页结束偏移和首屏图片数，便于核对两次运行的工作量。

- `load` 每次新建加载器并读取、解析章节，文件系统缓存已预热。
- `first` 对已解析的整章调用 `Compose(stopAfterTextOffset: 1)`，在第一页结束后停止。检查只返回一页且文本结束偏移与完整排版一致。
- `full` 使用同一份解析结果从头排完整章。`first` 和 `full` 都不含加载和绘制。
- `repaint` 将同一首页重复绘制到 Skia CPU 画布，复用已解码插图。每批 60 帧，按单帧报告。

每项先预热两批，再独立取九批耗时与当前线程托管分配的中位数。`B/op` 不含 Skia 和 HarfBuzz 的原生内存。结果不包含应用启动、UI 调度、屏幕呈现或真机开销。对比时保持相同机器、运行时、字体与构建参数，交替运行两个版本多次。后台构建可能显著影响耗时，基准不对性能设置通过阈值。
