using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowViewer.Core.Caching;
using FlowViewer.Core.Layout;

namespace FlowViewer;

internal sealed record ReadingState(int Index, double Fraction, string? ProtectedPassword);

internal sealed class LocalState
{
    private readonly string _directory;
    private readonly object _gate = new();

    public LocalState()
    {
        _directory = Environment.GetEnvironmentVariable("FLOWVIEWER_DATA") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowViewer");
        Indexes = new SizeIndexStore(Path.Combine(_directory, "sizes"));
    }

    public SizeIndexStore Indexes { get; }

    public ReadingState? Read(ArchiveIdentity identity)
    {
        try
        {
            using var stream = File.OpenRead(StatePath(identity));
            return JsonSerializer.Deserialize<ReadingState>(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public string? GetPassword(ReadingState? state)
    {
        if (string.IsNullOrEmpty(state?.ProtectedPassword))
            return null;
        try
        {
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(state.ProtectedPassword), null,
                DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            Log("无法读取已保存的密码", error);
            return null;
        }
    }

    public void Save(ArchiveIdentity identity, ScrollAnchor position, string? password)
    {
        try
        {
            string? encrypted = null;
            if (password is not null)
            {
                byte[] data = Encoding.UTF8.GetBytes(password);
                try
                {
                    encrypted = Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
                }
                catch (CryptographicException error) { Log("无法保存压缩包密码", error); }
                finally { CryptographicOperations.ZeroMemory(data); }
            }

            string file = StatePath(identity);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Create(temporary))
                    JsonSerializer.Serialize(stream, new ReadingState(position.Index, position.Fraction, encrypted));
                File.Move(temporary, file, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log("无法保存阅读进度", error);
        }
    }

    public void Log(string message, Exception error)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                string file = Path.Combine(_directory, "FlowViewer.log");
                if (new FileInfo(file) is { Exists: true, Length: > 2 * 1024 * 1024 })
                    File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}{Environment.NewLine}{error}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private string StatePath(ArchiveIdentity identity) => Path.Combine(_directory, "reading", identity.Key + ".json");
}
