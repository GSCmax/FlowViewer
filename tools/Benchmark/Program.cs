using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlowViewer.Core.Archive;
using FlowViewer.Rendering;

return RunOnSta(args);

static int RunOnSta(string[] args)
{
    int exitCode = 0;
    var thread = new Thread(() =>
    {
        try { Run(args); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            exitCode = 1;
        }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    return exitCode;
}

static void Run(string[] args)
{
    if (args is ["generate-stress", var fixture, var mode])
    {
        UiBenchmark.Generate(fixture, mode == "large");
        return;
    }
    if (args is ["ui", var testArchive, var preview])
    {
        UiBenchmark.Run(testArchive, preview);
        return;
    }
    if (args is ["encrypted-ui", var encryptedArchive, var sharedArchive, var legacyArchive])
    {
        string password = Environment.GetEnvironmentVariable("FLOWVIEWER_BENCH_PASSWORD")
            ?? throw new InvalidOperationException("Set FLOWVIEWER_BENCH_PASSWORD for the encrypted fixture.");
        string legacyPassword = Environment.GetEnvironmentVariable("FLOWVIEWER_BENCH_LEGACY_PASSWORD")
            ?? throw new InvalidOperationException("Set FLOWVIEWER_BENCH_LEGACY_PASSWORD for the legacy fixture.");
        UiBenchmark.RunPasswords(encryptedArchive, sharedArchive, legacyArchive, password, legacyPassword);
        return;
    }
    if (args is ["webp"] or ["webp", _])
    {
        UiBenchmark.CheckWebp(args.Length > 1 ? args[1] : null);
        return;
    }

    if (args is ["generate", var directory])
    {
        Directory.CreateDirectory(directory);
        var random = new Random(584);
        var pixels = new byte[4000 * 6000 * 3];
        random.NextBytes(pixels);
        var image = BitmapSource.Create(4000, 6000, 96, 96, PixelFormats.Bgr24, null, pixels, 12000);
        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var file = File.Create(Path.Combine(directory, "page-1.jpg")))
            encoder.Save(file);
        File.Copy(Path.Combine(directory, "page-1.jpg"), Path.Combine(directory, "page-2.jpg"), true);
        return;
    }

    if (args is ["generate-png", var pngPath])
    {
        var pixels = new byte[4000 * 6000 * 3];
        for (int row = 0; row < 6000; row++)
        {
            for (int column = 0; column < 4000; column++)
            {
                int offset = (row * 4000 + column) * 3;
                pixels[offset] = (byte)row;
                pixels[offset + 1] = (byte)column;
                pixels[offset + 2] = (byte)(row ^ column);
            }
        }
        var image = BitmapSource.Create(4000, 6000, 96, 96, PixelFormats.Bgr24, null, pixels, 12000);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(pngPath);
        encoder.Save(file);
        return;
    }

    if (args is ["jpeg" or "decode", var imagePath])
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long baseline = process.WorkingSet64;
        using var data = File.OpenRead(imagePath);
        var watch = Stopwatch.StartNew();
        BitmapSource result = new WicDecoder().Decode(data, 1280, default);
        watch.Stop();
        process.Refresh();
        Console.WriteLine($"{Path.GetExtension(imagePath)}: {result.PixelWidth}x{result.PixelHeight}; {watch.Elapsed.TotalMilliseconds:F2} ms; " +
            $"WS before {baseline / 1048576d:F1} MiB; process peak WS {process.PeakWorkingSet64 / 1048576d:F1} MiB");
        GC.KeepAlive(result);
        return;
    }

    if (args is ["archive", var archive, ..])
    {
        var factory = new SevenZipArchiveReaderFactory();
        using var process = Process.GetCurrentProcess();
        string? password = Environment.GetEnvironmentVariable("FLOWVIEWER_BENCH_PASSWORD");
        var watch = Stopwatch.StartNew();
        using var reader = factory.Open(archive, password);
        watch.Stop();
        Console.WriteLine($"{Path.GetFileName(archive)}: {new FileInfo(archive).Length / 1073741824d:F3} GiB; " +
            $"{reader.Entries.Count} images; catalog + password check {watch.Elapsed.TotalMilliseconds:F2} ms");
        if (reader.Entries.Count == 0)
            return;
        using var worker = factory.OpenWorker(archive, password, default);
        var rng = new Random(319);
        for (int i = 0; i < 5; i++)
        {
            ArchiveEntry entry = reader.Entries[rng.Next(reader.Entries.Count)];
            watch.Restart();
            using var data = worker.OpenEntry(entry);
            watch.Stop();
            Console.WriteLine($"  {entry.Name}: {data.Length / 1048576d:F2} MiB; {watch.Elapsed.TotalMilliseconds:F2} ms");
        }
        process.Refresh();
        Console.WriteLine($"Peak WS: {process.PeakWorkingSet64 / 1048576d:F1} MiB");
        return;
    }

    Console.WriteLine("Usage: generate <directory> | generate-png <file> | decode <file> | archive <file> | generate-stress <file> <large|memory> | ui <file> <preview.png> | encrypted-ui <first> <shared> <legacy> | webp [fixture.zip]");
    Console.WriteLine("Supply the synthetic fixture password with FLOWVIEWER_BENCH_PASSWORD.");
}

