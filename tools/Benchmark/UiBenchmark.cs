using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlowViewer;
using FlowViewer.Core.Decoding;
using FlowViewer.Core.Layout;
using FlowViewer.Rendering;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

internal static class UiBenchmark
{
    public static void Generate(string path, bool large)
    {
        using var sparse = new SparseArchiveStream(path, large);
        using var archive = new ZipArchive(sparse, ZipArchiveMode.Create);
        if (large)
        {
            var zeros = new byte[1024 * 1024];
            using var padding = archive.CreateEntry("padding.bin", CompressionLevel.NoCompression).Open();
            for (int block = 0; block < 10 * 1024; block++)
                padding.Write(zeros);
        }

        var samples = new List<byte[]>();
        var random = new Random(3704);
        for (int sample = 0; sample < 20; sample++)
        {
            int width = large ? random.Next(80, 240) : 1800;
            int height = large ? random.Next(90, 340) : 2700;
            byte[] pixels = new byte[width * height * 3];
            for (int row = 0; row < height; row++)
            {
                for (int column = 0; column < width; column++)
                {
                    int start = (row * width + column) * 3;
                    pixels[start] = (byte)(row + sample * 37);
                    pixels[start + 1] = (byte)(column + sample * 11);
                    pixels[start + 2] = (byte)(column / 2 + row / 3);
                }
            }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
            BitmapEncoder encoder = large ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 74 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var bytes = new MemoryStream();
            encoder.Save(bytes);
            samples.Add(bytes.ToArray());
        }

        int entries = large ? 50_000 : 200;
        for (int i = 1; i <= entries; i++)
        {
            string extension = large ? "png" : "jpg";
            using var entry = archive.CreateEntry($"page-{i}.{extension}", CompressionLevel.NoCompression).Open();
            if (i == entries / 2)
                entry.Write("invalid picture"u8);
            else
                entry.Write(samples[i % samples.Count]);
        }
    }

    public static void CheckWebp(string? archivePath)
    {
        using var image = new SKBitmap(1600, 2400);
        image.Erase(SKColors.CornflowerBlue);
        using var bytes = image.Encode(SKEncodedImageFormat.Webp, 85);
        using var stream = bytes.AsStream();
        BitmapSource result = new WicDecoder().Decode(stream, 450, CancellationToken.None);
        Require(result.PixelWidth == 450 && result.PixelHeight == 675, "Unexpected WebP dimensions.");
        Console.WriteLine("WebP: successfully decoded 1600x2400 to 450x675.");
        if (archivePath is not null)
        {
            using var output = File.Create(archivePath);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            using var entry = archive.CreateEntry("page-1.webp").Open();
            stream.Position = 0;
            stream.CopyTo(entry);
        }
    }

    public static void Run(string archivePath, string previewPath) =>
        RunApplication(() => RunWindow(archivePath, previewPath));

    public static void RunPasswords(string firstArchive, string sharedArchive, string legacyArchive,
        string newPassword, string legacyPassword) =>
        RunApplication(() => CheckPasswords(firstArchive, sharedArchive, legacyArchive, newPassword, legacyPassword));

    private static void RunApplication(Func<Task> benchmark)
    {
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/FlowViewer;component/Theme.xaml", UriKind.Relative)
        });
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Exception? failure = null;
        _ = app.Dispatcher.InvokeAsync(async () =>
        {
            try { await benchmark(); }
            catch (Exception error)
            {
                failure = error;
                Console.Error.WriteLine(error);
            }
            finally { app.Shutdown(); }
        });
        app.Run();
        if (failure is not null)
            throw new InvalidOperationException("WPF benchmark failed.", failure);
    }

    private static MainWindow StartViewer(string file)
    {
        var window = new MainWindow(file) { Left = -12000, Top = -12000, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual };
        window.Show();
        return window;
    }

    private static Task CloseViewer(Window window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        return closed.Task;
    }

    private static async Task CheckPasswords(string firstArchive, string sharedArchive, string legacyArchive,
        string newPassword, string legacyPassword)
    {
        string storage = Environment.GetEnvironmentVariable("FLOWVIEWER_DATA")
            ?? throw new InvalidOperationException("Use an isolated FLOWVIEWER_DATA directory for the test.");
        if (Directory.Exists(storage))
            throw new InvalidOperationException("Use a fresh FLOWVIEWER_DATA directory for the password test.");
        string reading = Path.Combine(storage, "reading");
        Directory.CreateDirectory(reading);
        string oldRecord = Path.Combine(reading, "legacy-history.json");
        string protectedLegacy = Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(legacyPassword), null, DataProtectionScope.CurrentUser));
        File.WriteAllText(oldRecord, JsonSerializer.Serialize(new { Index = 3, Fraction = 0.2, ProtectedPassword = protectedLegacy }));

        int prompts = 0;
        var handled = new HashSet<PasswordDialog>();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        timer.Tick += (_, _) =>
        {
            foreach (var dialog in Application.Current.Windows.OfType<PasswordDialog>().ToArray())
            {
                if (!handled.Add(dialog))
                    continue;
                var contents = (StackPanel)dialog.Content;
                int attempt = prompts++;
                if (attempt >= 2)
                {
                    dialog.DialogResult = false;
                    continue;
                }
                contents.Children.OfType<PasswordBox>().Single().Password = attempt == 0 ? "incorrect-test-password" : newPassword;
                var accept = contents.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(button => button.IsDefault);
                accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        };
        timer.Start();
        try
        {
            foreach (var (file, expectedPrompts) in new[] { (firstArchive, 2), (sharedArchive, 2), (legacyArchive, 2) })
            {
                var window = StartViewer(file);
                try
                {
                    await window.StartupCompletion.WaitAsync(TimeSpan.FromSeconds(20));
                    Require(prompts == expectedPrompts && window.Title.Contains(Path.GetFileName(file)), $"Unexpected password result for {file}.");
                    var viewport = (VirtualizedImageViewport)window.FindName("Viewport");
                    await WaitForIdle(viewport);
                    Require(Status(viewport) == "就绪", $"Images failed to load for {file}.");
                }
                finally { await CloseViewer(window); }
            }

            byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(storage, "passwords.dat")), null,
                DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<string[]>(bytes);
            Require(saved?.SequenceEqual([legacyPassword, newPassword]) == true, "Vault did not deduplicate credentials or promote successful ones.");
            foreach (string file in Directory.EnumerateFiles(reading, "*.json"))
                Require(!File.ReadAllText(file).Contains("ProtectedPassword"), "A reading position still contains a password.");
            using var migrated = JsonDocument.Parse(File.ReadAllText(oldRecord));
            Require(migrated.RootElement.GetProperty("Index").GetInt32() == 3 &&
                migrated.RootElement.GetProperty("Fraction").GetDouble() == 0.2, "Migration changed the legacy reading position.");
            Console.WriteLine("Password UI: retried invalid input, reused a password across RAR and ZIP, and migrated a second password without changing reading progress.");
        }
        finally { timer.Stop(); }
    }

    private static async Task RunWindow(string file, string preview)
    {
        var random = new Random(232);
        await CheckPlaceholderScroll(random);

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long baseline = process.WorkingSet64;
        long started = Stopwatch.GetTimestamp();
        var window = StartViewer(file);
        int bookmarksIndex;
        try
        {
            await window.StartupCompletion;
            var viewport = (VirtualizedImageViewport)window.FindName("Viewport");
            var notice = (TextBlock)window.FindName("NoticeText");
            Console.WriteLine($"Open through UI: {window.Title}, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
            Require(viewport.Range.First >= 0 && window.Title.Contains(Path.GetFileName(file)), $"Archive did not open: {notice.Text}");

            int total = int.Parse(window.Title.Split('/')[^1].Trim(), System.Globalization.NumberStyles.AllowThousands);
            started = Stopwatch.GetTimestamp();
            await WaitForIdle(viewport);
            Console.WriteLine($"First viewport ready after catalog: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
            var content = (FrameworkElement)window.Content;
            Require(viewport.RenderSize == content.RenderSize && ((FrameworkElement)viewport.Children[0]).RenderSize == content.RenderSize,
                "The reading surface does not fill the client area.");
            Require(Math.Abs(viewport.Range.PixelWidth - content.ActualWidth * VisualTreeHelper.GetDpi(viewport).DpiScaleX) <= 1,
                "The image width leaves a gutter in the client area.");
            Require(window.InputBindings.Count == 0 && !window.AllowDrop && window.FindName("FileButton") is null,
                "An archive replacement entry point is still present.");
            Capture(window, preview);

            int steps = total > 1000 ? 100 : total;
            int pause = total > 1000 ? 30 : 75;
            long visitedPeak = baseline;
            for (int i = 0; i < steps; i++)
            {
                viewport.JumpTo(total > 1000 ? random.Next(total) : i);
                await Task.Delay(pause);
                process.Refresh();
                visitedPeak = Math.Max(visitedPeak, process.WorkingSet64);
            }
            viewport.JumpTo(total / 2 - 1);
            await WaitForIdle(viewport);
            Require(Status(viewport).Contains("读取失败"), "An invalid picture did not show a failed state.");
            viewport.JumpTo(Math.Max(1, total / 5));
            await WaitForIdle(viewport);
            bookmarksIndex = viewport.ReadingPosition.Index;
            Console.WriteLine($"Browsing: {steps} positions, sampled WS peak {MiB(visitedPeak):F1} MiB.");
        }
        finally { await CloseViewer(window); }

        await Task.Delay(600);
        Collect();
        process.Refresh();
        Console.WriteLine($"WS baseline {MiB(baseline):F1} MiB, after close and diagnostic GC {MiB(process.WorkingSet64):F1} MiB.");
        for (int cycle = 0; cycle < 3; cycle++)
        {
            started = Stopwatch.GetTimestamp();
            window = StartViewer(file);
            try
            {
                await window.StartupCompletion;
                var viewport = (VirtualizedImageViewport)window.FindName("Viewport");
                Require(viewport.ReadingPosition.Index == bookmarksIndex, "Bookmark was not restored.");
                await WaitForIdle(viewport);
                Console.WriteLine($"Reopen #{cycle + 1}, ready {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
            }
            finally { await CloseViewer(window); }
            await Task.Delay(350);
        }
        Collect();
        process.Refresh();
        Console.WriteLine($"WS after three more open/close cycles and diagnostic GC {MiB(process.WorkingSet64):F1} MiB.");
    }

    private static async Task CheckPlaceholderScroll(Random random)
    {
        var viewport = new VirtualizedImageViewport();
        var window = new Window
        {
            Content = viewport, Width = 650, Height = 950, Left = -12000, Top = -12000, ShowInTaskbar = false,
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        window.Show();
        try
        {
            var scrollBar = viewport.Children.OfType<ScrollBar>().Single();
            var layout = new LayoutModel(50_000, 1, 0);
            for (int i = 0; i < layout.Count; i++)
                layout.SetSize(i, new ImageSize(480, random.Next(100, 1000)));
            viewport.SetContent(layout, _ => default);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            scrollBar.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            var times = new double[300];
            for (int i = 0; i < times.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                scrollBar.Value = scrollBar.Maximum * random.NextDouble();
                var expected = layout.FindIndexAt(scrollBar.Value);
                Require(Math.Abs(viewport.Range.First - expected) <= 1 && viewport.Range.Fast, "Scrollbar position drifted.");
                await Dispatcher.Yield(DispatcherPriority.Render);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            scrollBar.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await Task.Delay(220);
            Require(!viewport.Range.Fast, "Fast-scroll state did not settle.");
            int anchor = viewport.ReadingPosition.Index;
            viewport.ApplySizes([(0, new ImageSize(300, 1800))]);
            Require(viewport.ReadingPosition.Index == anchor, "Size update changed the scroll anchor.");
            Array.Sort(times);
            Console.WriteLine($"50,000 placeholder items: {times.Length} drag positions, median {times[150]:F2} ms, p95 {times[284]:F2} ms.");
        }
        finally { window.Close(); }
    }

    private static string Status(VirtualizedImageViewport viewport) => AutomationProperties.GetHelpText(viewport);

    private static async Task WaitForIdle(VirtualizedImageViewport viewport)
    {
        long start = Stopwatch.GetTimestamp();
        while (Status(viewport).Contains("正在加载"))
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 20)
                throw new TimeoutException("The current viewport did not finish loading.");
            await Task.Delay(25);
        }
    }
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static double MiB(long bytes) => bytes / 1048576d;

    private static void Capture(MainWindow window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var target = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96,
            PixelFormats.Pbgra32);
        target.Render(content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }


    private sealed class SparseArchiveStream : Stream
    {
        private readonly FileStream _file;
        private readonly bool _sparse;

        public SparseArchiveStream(string path, bool sparse)
        {
            _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            _sparse = sparse;
            if (sparse && !DeviceIoControl(_file.SafeFileHandle, 0x000900C4, 0, 0, 0, 0, out _, 0))
            {
                _file.Dispose();
                throw new IOException("The stress fixture requires a sparse-file-capable Windows filesystem.");
            }
        }

        public override bool CanRead => _file.CanRead;
        public override bool CanSeek => _file.CanSeek;
        public override bool CanWrite => _file.CanWrite;
        public override long Length => _file.Length;
        public override long Position { get => _file.Position; set => _file.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => _file.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
        public override void SetLength(long value) => _file.SetLength(value);
        public override void Flush() => _file.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_sparse && buffer.Length >= 65536 && Position >= Length && buffer.IndexOfAnyExcept((byte)0) < 0)
                Seek(buffer.Length, SeekOrigin.Current);
            else
                _file.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _file.Dispose();
            base.Dispose(disposing);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize,
            nint output, uint outputSize, out uint transferred, nint overlapped);
    }
}

