# 听书启动缓冲验证记录

## 可复现的共享层对比

以 `023d777208cee6df23eb5db6c1a0638597d0e2ff` 为改造前版本，Intel macOS、.NET 10.0.400，本机离线运行：

```sh
python3 scripts/measure-tts-startup.py --baseline-ref 023d777 --runs 3 --output /tmp/tts-buffer-results.json
```

脚本从 Git 提取改造前的共享服务和队列源码，同一个模拟播放器分别运行改造前与当前版本，每次使用全新缓存。模拟 10 个彼此不同的音频片段，合成延迟依序为 350、1600、650、1400 毫秒，后续均为 900 毫秒；最多两个合成请求并发，每段模拟播放 800 毫秒。计时从调用共享服务开始，到播放器调用开始为首音时间；句间时间是上一段播放任务完成至下一段播放器调用之间的间隔。下表为各 3 次结果的中位数，单位毫秒：

| 指标 | 改造前 | 改造后 |
| --- | ---: | ---: |
| 首音 | 458.2 | 1705.4 |
| 第 1→2 段间隔 | 432.7 | 4.0 |
| 第 2→3 段间隔 | 19.4 | 0.8 |
| 第 3→4 段间隔 | 1.0 | 0.5 |

本例中等待第二段使首音增加约 1.25 秒，同时第 1→2 段等待缩短约 429 毫秒；这体现了启动与连续播放之间的取舍，不表示启动耗时已经缩短。若第二段迟迟未完成，首段就绪后额外最多等待 2 秒再开始播放；任意网络环境都无法保证零间隔。使用已有 `tts-settings.json` 的 `PrefetchCount` 控制预取（0–4，默认 2，0 为关闭）；Fish Audio 开启时会提前排队最多 8 个后续播放段，其他引擎仍按配置数量预取。当前没有单独的界面控件。已完成的磁盘缓存按声音和参数隔离保留，暂停、停止、跳转和换声音取消在途预取并清除播放器预装载。

## iOS 模拟器

Intel iPhone 17、iOS 26.5，Debug 构建，使用隔离书库内的合成测试内容，不使用真实服务或凭据。Debug 专用离线引擎遵循上述延迟与并发设置，输出无前后静音的 800 毫秒 PCM 音调，通过实际 `IOSTtsAudioPlayer`/`AVAudioPlayer` 播放。每次先清除测试内容对应的缓存和阅读进度，再用 XCTest 点击听书；测试脚本读取本机无内容的日志，并验证恰好 10 次播放开始。此前首次测试使用了旧缓存或只剩一段，已排除，不纳入下面的结果。

XCTest 在发出点击动作前记录时间，到 `Play()` 成功为止共 **2583 毫秒**；其中从原生桥接接收听书命令到播放开始为 **1983.4 毫秒**。句间时间从 AVAudioPlayer 完成回调到下一次 `Play()` 成功，因此这是应用内时间点，包含 XCTest 点击调度开销，且不是对扬声器波形静音的声学测量。以下是移除时间戳后的日志，不包含书名、正文、凭据或设备标识：

```text
fixture=synthetic-delay tone-duration-ms=800 concurrency=2
start segment=1 click-ms=1983.4 gap-ms=0.0
start segment=2 click-ms=2825.5 gap-ms=19.3
start segment=3 click-ms=3657.4 gap-ms=10.1
start segment=4 click-ms=4489.5 gap-ms=9.9
start segment=5 click-ms=5321.4 gap-ms=9.9
start segment=6 click-ms=6153.4 gap-ms=10.0
start segment=7 click-ms=6985.5 gap-ms=9.9
start segment=8 click-ms=7817.4 gap-ms=10.2
start segment=9 click-ms=8660.1 gap-ms=20.6
start segment=10 click-ms=9492.1 gap-ms=10.1
tap-to-first-audio-ms=2583
```

复现时，在专用模拟器中通过 `tests/Libzora.Tts.Benchmarks/make-simulator-fixture.py` 生成测试 EPUB，再通过 `Libzora.SimulatorLibraryTool` 将其导入当前地区的隔离书库；确保该测试书没有阅读进度和 TTS 缓存。使用 `tests/Libzora.Mobile.iOS.UITests/run-tests.py --simulator <模拟器 ID> --suite NativeFishAudioTests --only testOfflineStartupBufferTiming --results <新结果目录>` 执行，脚本把计时日志写入结果目录并核对 10 段。

该结果验证离线模拟延迟下的原生播放链路，不代表真实 Fish Audio 网络、429 或真机音频硬件的时延。模拟器使用的合成音频和计时代码均仅在 Debug 且显式传入 `--libzora-test-tts-buffer` 时启用。

## 回归与构建

- `dotnet test tests/Libzora.Tests/Libzora.Tests.csproj -nodeReuse:false`：2201 项通过。覆盖启动缓冲、0–4 段预取、失败降级、取消、快速恢复、切章、换声音和缓存优先。
- `dotnet test tests/Libzora.Mobile.Tests/Libzora.Mobile.Tests.csproj -nodeReuse:false`：287 项通过。
- `dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj --filter 'FullyQualifiedName~ReaderTts' -nodeReuse:false`：10 项通过。
- `dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj -nodeReuse:false`：0 错误。
- `dotnet build src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj -c Debug -r iossimulator-x64 -nodeReuse:false -p:UseSharedCompilation=false`：0 错误。
- iPhone 17 / iOS 26.5 模拟器 XCTest：通过，日志断言 10 段。未运行真机或真实 Fish Audio 服务。
