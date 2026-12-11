# WPF 压缩包图片流式浏览器：开发路线

本文档供 codex 按里程碑逐步实现。每个里程碑都有**目标、任务、验收标准**，完成并验收后再进入下一个。

## 一、项目目标与硬约束

- 打开 ZIP / RAR（仅非固实）压缩包，包可达数 GB，密码已知（用户输入，输入过的密码自动保存）。
- 以自上而下的流式布局浏览包内图片（JPG / PNG / WebP，按需扩展）。
- **内存上限由视口决定，而不是压缩包大小**：不整体解压，不落盘临时文件。
- 滚动流畅，快速拖动滚动条不卡顿，不抖动。
- 目标平台：Windows 10/11，.NET 8，WPF。

## 二、技术选型

| 模块 | 选择 | 说明 |
| --- | --- | --- |
| 运行时 | .NET 8 + WPF | 单项目起步，后续按需拆分类库 |
| 压缩库 | 7z.dll（经 SharpSevenZip 或 P/Invoke 封装） | 同时支持 ZIP 和 RAR/RAR5、加密。M0 实测后确定具体封装，接口不变 |
| 解码 | 先用 WPF/WIC：`BitmapImage` + `DecodePixelWidth` | JPEG 解码时即缩小。PNG/WebP 的问题留到 M6 用 SkiaSharp 补充 |
| 渲染 | 自定义虚拟化控件，`OnRender` 只绘制可见项 | 不使用 ItemsControl，避免布局和虚拟化开销 |
| 缓存 | 按像素字节计量的 LRU | 默认上限 1GB |
| 测试 | xUnit | 布局、缓存、调度器必须有单元测试 |

## 三、解决方案结构

```
FlowViewer/
  src/
    App/                    WPF 应用：窗口、对话框、ViewModel
    Core/                   无 UI 依赖的核心逻辑
      Archive/              IArchiveReader、ZipReader、RarReader、EntryIndex
      Layout/               LayoutModel（前缀和）、ScrollAnchor
      Decoding/             IImageDecoder、WicDecoder、SizeProbe
      Caching/              PixelBudgetLruCache、SizeIndexStore
      Scheduling/           DecodeScheduler、优先级与取消
    Rendering/              VirtualizedImageViewport 控件
  tests/
    Core.Tests/
  docs/ROADMAP.md
```

**依赖方向**：App → Rendering → Core。Core 不引用 WPF 类型（解码结果用 `byte[]` + 宽高，在 UI 线程边界再转成 `BitmapSource`，或使用已 `Freeze` 的 `BitmapSource`）。

## 四、核心接口（先定接口，再写实现）

```csharp
public interface IArchiveReader : IDisposable
{
    IReadOnlyList<ArchiveEntry> Entries { get; }   // 已过滤、已自然排序
    Stream OpenEntry(ArchiveEntry entry);          // 线程内使用，不跨线程共享
}

public interface IArchiveReaderFactory
{
    // 密码需在列目录前传入（RAR 头部加密时必需）
    IArchiveReader Open(string path, string? password);
}

public interface IImageDecoder
{
    DecodedImage Decode(Stream data, int targetWidth, CancellationToken ct);
    ImageSize ProbeSize(Stream data);              // 只读头部
}
```

每个工作线程通过 factory 打开**自己的** `IArchiveReader`，不共享句柄。

## 五、里程碑

### M0：工程骨架与可行性验证

**目标**：用数据验证关键假设，再决定后续参数。

**任务**

1. 建立解决方案、项目结构、xUnit 测试项目。
2. 写一个命令行或隐藏的调试窗口，测量以下三项，并把结果写入 `docs/BENCHMARK.md`：
   - 打开一个几 GB 的加密 ZIP 和加密 RAR，列目录耗时。
   - 随机读取单个条目（取出压缩字节）的延迟。
   - 一张约 4000×6000 的 JPEG 缩放解码的耗时和内存峰值。
3. 确定 7z.dll 的封装方式（SharpSevenZip 或 P/Invoke）。

**验收**：`BENCHMARK.md` 有真实数字；确认能在 7z.dll 中读到"是否固实"的属性。

### M1：ArchiveReader 与 EntryIndex

**目标**：能稳定打开压缩包并给出有序的图片条目列表。

**任务**

1. 实现 `IArchiveReaderFactory`，ZIP 和 RAR 共用同一套 7z.dll 封装。
2. 密码错误、文件损坏、不是压缩包要分别抛出明确的异常类型。
3. 检测到固实 RAR 时抛出 `SolidArchiveNotSupportedException`，界面提示"不支持固实 RAR"。
4. 条目过滤：只保留 `.jpg .jpeg .png .webp .bmp .gif`，排除目录及 `__MACOSX/`、`Thumbs.db`、以 `._` 开头的条目。
5. 自然排序（使用 `StrCmpLogicalW` 封装）。
6. 中文文件名：ZIP 无 UTF-8 标记时探测 GBK，并允许手动切换编码。
7. 列目录放在后台线程，UI 显示进度。

**验收**：单元测试覆盖排序、过滤、编码；手动测试 ZIP、ZIP（AES）、RAR、RAR 头部加密各一个；10 GB 级包列目录不卡 UI。

### M2：虚拟化布局与滚动

**目标**：在没有真实图片的情况下，把滚动、定位、锚定做对。

**任务**

1. `LayoutModel`：以前缀和数组存每项的累计高度，`FindIndexAt(y)` 用二分查找，更新单项高度的复杂度可接受（必要时换 Fenwick 树）。
2. 未知高度用已知项的平均宽高比估算；尺寸到达后修正。
3. **滚动锚定**：视口上方某项高度变化时，同步调整滚动偏移，视口内内容不跳动。
4. `VirtualizedImageViewport` 控件：自带垂直滚动条、鼠标滚轮、键盘（PgUp/PgDn/Home/End）、拖动滚动条。
5. 视口宽度变化时，所有项高度按宽度重新计算（宽高比不变）。
6. 用假数据（几万个随机宽高比的占位块）测试。

**验收**：5 万项占位块下滚动流畅；快速拖动滚动条后位置正确；高度变化时画面无跳动；LayoutModel 有完整单元测试。

### M3：解码、缓存与显示

**目标**：把真实图片显示出来，并控制内存。

**任务**

1. `WicDecoder`：用 `BitmapImage` 设置 `DecodePixelWidth = 视口宽度 × DPI 缩放`，`CacheOption = OnLoad`，解码后 `Freeze()`，可在后台线程创建。
2. `PixelBudgetLruCache`：容量按像素字节计（宽×高×4），超限淘汰最久未使用项，被淘汰项不得仍在可见区域内。
3. 视口控件根据可见区间请求图片，已有纹理直接绘制，没有就绘制占位。
4. 压缩字节读取使用 `ArrayPool<byte>` 或 `RecyclableMemoryStream`，避免 LOH 碎片。
5. 解码失败的图片显示错误占位，不影响其他项。

**验收**：连续滚动浏览整个几 GB 的包，进程内存稳定在预算附近，无持续增长；缓存单元测试覆盖淘汰逻辑。

### M4：调度器

**目标**：快速滚动时不浪费算力，停下后迅速出图。

**任务**

1. `DecodeScheduler`：优先级队列，优先级为视口内 > 滚动前方 > 滚动后方。
2. 每个请求带 `CancellationToken`；项离开预读范围时取消。
3. 工作线程数默认 `Environment.ProcessorCount - 1`（至少 1），每线程独立的 `IArchiveReader`。
4. 高速滚动时只请求 1/8 尺寸的低清图，停止滚动约 150 ms 后再请求正式尺寸。
5. 预读范围按滚动方向不对称设置（前方多、后方少）。

**验收**：拖动滚动条狂扫时 CPU 不被无用解码占满；停下后视口内图片在可接受时间内变清晰；调度器有单元测试（优先级、取消）。

### M5：尺寸探测与磁盘索引缓存

**目标**：让布局尽早准确，并让二次打开几乎瞬间完成。

**任务**

1. `SizeProbe`：只读每个条目开头一小段，解析 PNG IHDR、WebP 头、JPEG SOF（JPEG 可能需要读几十 KB，遇 EXIF 方向标记要处理旋转）。
2. 后台按"离视口由近到远"的顺序探测尺寸，结果实时更新 `LayoutModel`（走锚定逻辑）。
3. `SizeIndexStore`：以"文件路径 + 大小 + 修改时间"为键，保存条目名与尺寸到 `%LocalAppData%`，限制总大小并可清理。

**验收**：再次打开同一个包，滚动条总长度立即准确；探测过程中画面不跳动。

### M6：产品化

**任务**

1. 打开方式：菜单、拖拽、命令行参数。
2. PNG/WebP 优化：如实测 PNG 大图内存或速度不达标，引入 SkiaSharp 作为备用解码器，实现 `IImageDecoder`。
3. 状态栏：当前序号 / 总数、缓存占用、加载状态。
4. 跳转到第 N 张、书签最近位置（按包记录阅读进度）。
5. 异常处理与日志（写入 `%LocalAppData%`，不弹出堆栈）。
6. 深色主题检查。

**验收**：能当作日常工具使用，无需看日志即可知道失败原因。

### M7：性能收尾与发布

**任务**

1. 按 `BENCHMARK.md` 的方法重跑基准，对比 M0。
2. 调整缓存上限、线程数、预读范围的默认值。
3. 内存泄漏检查：反复打开、关闭多个大包后，内存回落。
4. 发布：自包含单文件发布（`PublishSingleFile`），随包带上 7z.dll 及其许可说明（注意 unRAR 许可限制：只用于解压）。
