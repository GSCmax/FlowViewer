# FlowViewer

FlowViewer 是一个 Windows 10/11 x64 图片浏览器，可以从 ZIP、ZIP AES 和非固实 RAR/RAR5 压缩包中按需读取图片。

## 使用

打开 `artifacts/FlowViewer-win-x64/FlowViewer.exe`。移动应用时请一起复制整个发布目录，`7z.dll` 需要与 EXE 放在同一目录。

`artifacts/FlowViewer-win-x64-framework-dependent.zip` 是轻量发布版。解压整个 ZIP 后运行 `FlowViewer.exe`，目标电脑需安装 [.NET 8 桌面运行时（Windows x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)。

- 启动时选择一个压缩包，或把压缩包路径作为命令行参数。每个窗口浏览一个压缩包。
- 图片按原比例铺满窗口内容区的宽度并连续排列。使用滚轮、右侧滚动条、方向键、Page Up / Page Down、Home / End 浏览。按 **Ctrl+G** 可跳到指定图片。
- 打开加密压缩包时，自动尝试密码库中的密码。全部尝试失败后会提示输入。成功验证的密码使用 Windows DPAPI 加密保存，可在其他 ZIP 或 RAR 中复用。
- 支持 JPG、PNG、WebP、BMP 和 GIF。多帧图片显示第一帧。单个图片条目的内存读取上限是 64 MiB，其他图片可以继续浏览。

应用数据位于 `%LocalAppData%/FlowViewer`。共享密码库为 `passwords.dat`，阅读进度在 `reading`，尺寸索引在 `sizes`，诊断日志为 `FlowViewer.log`。首次需要密码库时会自动导入旧版按压缩包保存的密码。

## 编译、测试、发布

在 Windows 上安装 .NET 8 SDK 或兼容的较新 SDK，在解决方案根目录执行。

```powershell
dotnet build FlowViewer.sln -c Release
dotnet test tests/Core.Tests -c Release
dotnet run --project FlowViewer -- "C:\Images\example.zip"
dotnet publish FlowViewer -p:PublishProfile=WindowsX64
dotnet publish FlowViewer -p:PublishProfile=WindowsX64FrameworkDependent
```

现有的 `FlowViewer/` 项目承载 WPF 窗口。无 WPF 依赖的压缩包读取、布局、缓存和调度逻辑位于 `src/Core`。虚拟化控件和 WIC / WebP 解码位于 `src/Rendering`。

[开发路线](WPF%20压缩包图片流式浏览器：开发路线.md) · [基准和复现方法](docs/BENCHMARK.md)
