using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

    public static void Run(string archivePath, string previewPath, string? password = null)
    {
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/FlowViewer;component/Theme.xaml", UriKind.Relative)
        });
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow { Left = -12000, Top = -12000, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual };
        app.MainWindow = window;
        window.Show();
        Exception? failure = null;
        _ = window.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (password is null)
                    await RunWindow(window, archivePath, previewPath);
                else
                    await CheckPassword(window, archivePath, password);
            }
            catch (Exception error)
            {
                failure = error;
                Console.Error.WriteLine(error);
            }
            finally
            {
                window.Closed += (_, _) => app.Shutdown();
                window.Close();
            }
        });
        app.Run();
        if (failure is not null)
            throw new InvalidOperationException("WPF benchmark failed.", failure);
    }

    private static async Task CheckPassword(MainWindow window, string path, string password)
    {
        int prompts = 0;
        var handled = new HashSet<PasswordDialog>();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        timer.Tick += (_, _) =>
        {
            foreach (var dialog in Application.Current.Windows.OfType<PasswordDialog>().ToArray())
            {
                if (!handled.Add(dialog))
                    continue;
                ((PasswordBox)dialog.FindName("Password")).Password = prompts++ == 0 ? "incorrect-test-password" : password;
                FindAccept(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        };
        timer.Start();
        try
        {
            await window.OpenArchiveAsync(path).WaitAsync(TimeSpan.FromSeconds(20));
            Require(prompts == 2 && window.Title.Contains(Path.GetFileName(path)), "Password retry did not open the archive.");
            var status = (TextBlock)window.FindName("LoadingStatus");
            await WaitForIdle(status);
            ApplicationCommands.Close.Execute(null, window);
            await window.OpenArchiveAsync(path).WaitAsync(TimeSpan.FromSeconds(20));
            Require(prompts == 2 && window.Title.Contains(Path.GetFileName(path)), "Stored password was not reused.");
            string storage = Environment.GetEnvironmentVariable("FLOWVIEWER_DATA")!;
            string state = File.ReadAllText(Directory.EnumerateFiles(Path.Combine(storage, "reading"), "*.json").Single());
            Require(state.Contains("ProtectedPassword") && !state.Contains(password), "Password is visible in the saved state.");
            Console.WriteLine("Encrypted archive UI: rejected a wrong password, accepted retry, and reused a DPAPI-protected password.");
        }
        finally { timer.Stop(); }
    }

    private static Button FindAccept(PasswordDialog dialog)
    {
        var contents = (StackPanel)dialog.Content;
        return contents.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(button => button.IsDefault);
    }

    private static async Task RunWindow(MainWindow window, string file, string preview)
    {
        var viewport = (VirtualizedImageViewport)window.FindName("Viewport");
        var status = (TextBlock)window.FindName("LoadingStatus");
        var position = (TextBlock)window.FindName("PositionStatus");
        var progress = (ProgressBar)window.FindName("OpenProgress");
        var message = (TextBlock)window.FindName("MessageText");
        var scrollBar = viewport.Children.OfType<ScrollBar>().Single();
        var process = Process.GetCurrentProcess();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture(window, Path.ChangeExtension(preview, ".empty.png"));

        // Placeholder-only drag verifies virtualization independently of archive and codec activity.
        var layout = new LayoutModel(50_000, 1, 16);
        var random = new Random(232);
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

        process.Refresh();
        long baseline = process.WorkingSet64;
        long started = Stopwatch.GetTimestamp();
        Task open = window.OpenArchiveAsync(file);
        Require(progress.Visibility == Visibility.Visible, "Catalog progress is missing.");
        await open;
        Console.WriteLine($"Open through UI: {Path.GetFileName(file)}, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms, {position.Text}.");
        Require(viewport.Range.First >= 0 && File.Exists(file) && window.Title.Contains(Path.GetFileName(file)),
            $"Archive did not open: {message.Text}");

        int total = int.Parse(position.Text.Split('/')[1].Trim(), System.Globalization.NumberStyles.AllowThousands);
        started = Stopwatch.GetTimestamp();
        await WaitForIdle(status);
        Console.WriteLine($"First viewport ready after catalog: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
        Capture(window, preview);

        int steps = total > 1000 ? 100 : total;
        int pause = total > 1000 ? 30 : 75;
        var cache = (TextBlock)window.FindName("CacheStatus");
        long visitedPeak = baseline;
        for (int i = 0; i < steps; i++)
        {
            int index = total > 1000 ? random.Next(total) : i;
            viewport.JumpTo(index);
            await Task.Delay(pause);
            process.Refresh();
            visitedPeak = Math.Max(visitedPeak, process.WorkingSet64);
        }
        viewport.JumpTo(total / 2 - 1);
        await WaitForIdle(status);
        Require(status.Text.Contains("读取失败"), "An invalid picture did not show a failed state.");
        viewport.JumpTo(Math.Max(1, total / 5));
        await WaitForIdle(status);
        int bookmarksIndex = viewport.ReadingPosition.Index;
        Console.WriteLine($"Browsing: {steps} positions, {cache.Text}, sampled WS peak {MiB(visitedPeak):F1} MiB.");
        ApplicationCommands.Close.Execute(null, window);
        await Task.Delay(600);
        Collect();
        process.Refresh();
        Console.WriteLine($"WS baseline {MiB(baseline):F1} MiB, after close and diagnostic GC {MiB(process.WorkingSet64):F1} MiB.");

        for (int cycle = 0; cycle < 3; cycle++)
        {
            started = Stopwatch.GetTimestamp();
            await window.OpenArchiveAsync(file);
            Require(viewport.ReadingPosition.Index == bookmarksIndex, "Bookmark was not restored.");
            await WaitForIdle(status);
            Console.WriteLine($"Reopen #{cycle + 1}, ready {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
            ApplicationCommands.Close.Execute(null, window);
            await Task.Delay(350);
        }
        Collect();
        process.Refresh();
        Console.WriteLine($"WS after three more open/close cycles and diagnostic GC {MiB(process.WorkingSet64):F1} MiB.");
    }

    private static async Task WaitForIdle(TextBlock status)
    {
        long start = Stopwatch.GetTimestamp();
        while (status.Text.Contains("正在加载"))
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
