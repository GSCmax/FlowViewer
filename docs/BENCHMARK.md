# FlowViewer 性能基准

测试环境为 Windows 10 22H2 x64、.NET 8.0.34、Intel Xeon E3-1231 v3（8 个逻辑处理器）。Release 模式运行。磁盘缓存未清空，结果代表本机这些合成样本的实测值。

## M0

原生接口联通后的首轮数据。ZIP AES-256 和加密头 RAR5 均使用存储模式，包含一个 2.25 GiB 的填充条目和三张 19.00 MiB 的 JPEG。列目录包含对一个加密条目的密码校验。随机读取在独立的 worker 句柄上运行，记录单条目解压到内存的时间。

| 压缩包 | 大小 | 列目录和密码校验 | 随机读取中位数（5 次） | 读取范围 |
| --- | ---: | ---: | ---: | ---: |
| AES ZIP | 2.306 GiB | 93.25 ms | 67.96 ms | 61.25–134.41 ms |
| 加密头 RAR5 | 2.306 GiB | 65.51 ms | 26.91 ms | 24.84–106.23 ms |

WIC 将 4000 × 6000 JPEG 解码到 1280 × 1920，耗时 376.27 ms。解码前工作集 26.6 MiB，进程峰值工作集 48.6 MiB，差值约 22.0 MiB。进程峰值包含 CLR 和 WPF 的启动开销。

通过 7-Zip SDK 的 `IInArchive::GetArchiveProperty(kpidSolid)` 验证固实标记。非固实 RAR 正常列目录和抽取，固实 RAR 返回明确错误。因此使用直接调用 7z.dll 的封装，支持读取进度、逐条目取消和有界前缀读取。  
[RAR 格式处理器源码](https://github.com/ip7z/7zip/blob/26.03/CPP/7zip/Archive/Rar/Rar5Handler.cpp) · [7-Zip SDK 接口](https://github.com/ip7z/7zip/blob/26.03/CPP/7zip/Archive/IArchive.h)

## M7

用 M0 的同一组加密样本复测。AES ZIP 列目录和密码校验耗时 91.21 ms，随机读取中位数 54.09 ms。加密头 RAR5 分别为 59.21 ms 和 23.22 ms。单次读数受磁盘缓存、WPF 初始化和进程调度影响。

| 图片和目标尺寸 | 解码耗时 | 解码前工作集 | 进程峰值工作集 |
| --- | ---: | ---: | ---: |
| JPEG 4000 × 6000 → 1280 × 1920 | 370.98 ms | 26.9 MiB | 48.8 MiB |
| PNG 4000 × 6000 → 1280 × 1920 | 266.52 ms | 26.9 MiB | 48.5 MiB |

大 PNG 样本继续使用 WIC。WebP 由 SkiaSharp 解码，1600 × 2400 样本成功缩放到 450 × 675。

| 界面测试 | 结果 |
| --- | --- |
| 5 万占位项，300 个拖动位置 | 处理中位数 0.99–1.30 ms，p95 1.56–2.00 ms。程序同时检查定位、停止滚动后的状态和上一项高度变化时的锚定。 |
| 10.038 GiB 稀疏 ZIP64，5 万 PNG 条目 | 首次目录加载和布局 419.0 ms，首屏随后 27.4 ms 就绪。随机跳转 100 次，采样峰值工作集 298.7 MiB。重开至首屏就绪约 458–616 ms，阅读位置正确恢复。最终保存 49,999 张有效图片的尺寸。 |
| 200 张 1800 × 2700 JPEG（含一个损坏条目） | 顺序跳转 200 次，已用图片缓存 1,019 MiB，采样峰值工作集 1,167.3 MiB。关闭后执行诊断 GC，工作集为 139.2 MiB。再开关三次后为 142.3 MiB。 |
| 加密 RAR5 界面 | 错误密码会重新提示。首次成功读取后写入 DPAPI 保护的密码，重新打开时自动使用。 |

拖动延迟计量从设置滚动条位置到 WPF 分发器的渲染优先级，未测显卡呈现时间。稀疏 ZIP64 验证大文件寻址和大量条目，内存样本验证持续浏览时的缓存淘汰。上述数字来自单机合成样本。

普通 RAR4 和带加密头的旧版 RAR 均通过列目录和 JPEG 条目抽取检查。[普通 RAR4 样本](https://github.com/adamhathcock/sharpcompress/blob/master/tests/TestArchives/Archives/Rar4.rar) · [加密头 RAR 样本](https://github.com/adamhathcock/sharpcompress/blob/master/tests/TestArchives/Archives/Rar.encrypted_filesAndHeader.rar)

Windows x64 自包含发布版使用命令行打开含 WebP 的 ZIP，通过模块列表确认加载了随包的 7z.dll 和打包的 SkiaSharp 原生库。WebP 尺寸索引正确，应用未记录解码错误。

满幅界面改版后，重新验证了视口和实际图面覆盖整个窗口内容区、200 张图片连续浏览、损坏图片占位和关闭后书签恢复。密码回归测试先用 RAR 验证新密码，再以同一密码自动打开另一份 AES ZIP，最后用迁移来的第二个密码打开旧版 RAR。

## 复现

先构建并生成 JPEG。下面的 `7z.exe`、`rar.exe` 分别来自官方 7-Zip 和 WinRAR。使用合成测试密码。

```powershell
dotnet build tools/Benchmark -c Release
$bench = (Resolve-Path tools/Benchmark/bin/Release/net8.0-windows/FlowViewer.Benchmark.exe).Path
& $bench generate .build/fixtures
Push-Location .build/fixtures
try {
    Copy-Item page-1.jpg page-10.jpg
    $padding = [IO.File]::Create((Join-Path $PWD 'padding.bin'))
    try { $padding.SetLength(2304MB) } finally { $padding.Dispose() }
    7z.exe a -tzip -mx=0 -pflow-test '-mem=AES256' large-aes.zip padding.bin 'page-*.jpg'
    rar.exe a -m0 -s- -hpflow-test large-rar.rar padding.bin 'page-*.jpg'
    $env:FLOWVIEWER_BENCH_PASSWORD = 'flow-test'
    & $bench archive large-aes.zip
    & $bench archive large-rar.rar
    & $bench jpeg page-1.jpg
    & $bench generate-png large-page.png
    & $bench decode large-page.png
} finally {
    Pop-Location
}

# 测试数据保存在工作区，避免修改平时使用的应用数据。
$env:FLOWVIEWER_DATA = "$PWD/.build/bench-state"
& $bench generate-stress .build/fixtures/large-zip64.zip large
& $bench generate-stress .build/fixtures/memory.zip memory
& $bench ui .build/fixtures/large-zip64.zip .build/fixtures/large-preview.png
& $bench ui .build/fixtures/memory.zip .build/fixtures/memory-preview.png
& $bench webp
```

大型 ZIP64 样本需要支持稀疏文件的 Windows 文件系统。界面测试包括首次打开、缩略预览停止后的恢复、连续跳转、单张坏图、书签恢复，以及关闭和重开。工作集表示进程的驻留内存，图片缓存为解码后像素字节计数。两者计量口径不同。
