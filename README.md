# FlowViewer

FlowViewer 是一个 Windows 10/11 x64 图片浏览器，可以从 ZIP、ZIP AES 和非固实 RAR/RAR5 压缩包中按需读取图片。

## 使用

打开 `artifacts/FlowViewer-win-x64/FlowViewer.exe`。移动应用时请一起复制整个发布目录，`7z.dll` 需要与 EXE 放在同一目录。

- 从「文件」菜单打开压缩包，按 **Ctrl+O**，或把文件拖到窗口。也可以把压缩包路径作为命令行参数。
- 使用鼠标滚轮、滚动条、方向键、Page Up / Page Down、Home / End 浏览。按 **Ctrl+G** 或点击右上角序号框，可以跳到指定图片。
- ZIP 中文文件名显示错误时，可从「文件 → ZIP 文件名编码」选择 GBK、UTF-8 或 CP437。
- 验证成功的密码使用 Windows DPAPI 保护，和阅读位置一起保存在当前账户。尺寸索引可以从「文件」菜单清理。
- 支持 JPG、PNG、WebP、BMP 和 GIF。多帧图片显示第一帧。单个图片条目的内存读取上限是 64 MiB，其他图片可以继续浏览。

应用数据位于 `%LocalAppData%/FlowViewer`。阅读进度和加密密码在 `reading`，尺寸索引在 `sizes`，诊断日志在 `FlowViewer.log`。

## 编译、测试、发布

在 Windows 上安装 .NET 8 SDK 或兼容的较新 SDK，在解决方案根目录执行。

```powershell
dotnet build FlowViewer.sln -c Release
dotnet test tests/Core.Tests -c Release
dotnet run --project FlowViewer -- "C:\Images\example.zip"
dotnet publish FlowViewer -p:PublishProfile=WindowsX64
```

现有的 `FlowViewer/` 项目承载 WPF 窗口。无 WPF 依赖的压缩包读取、布局、缓存和调度逻辑位于 `src/Core`。虚拟化控件和 WIC / WebP 解码位于 `src/Rendering`。

[开发路线](WPF%20压缩包图片流式浏览器：开发路线.md) · [基准和复现方法](docs/BENCHMARK.md)
