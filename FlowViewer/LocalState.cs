using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowViewer.Core.Caching;
using FlowViewer.Core.Layout;

namespace FlowViewer;

internal sealed record ReadingState(int Index, double Fraction);

internal sealed class LocalState
{
    private sealed record LegacyReadingState(int Index, double Fraction, string? ProtectedPassword);

    private readonly string _directory;
    private readonly string _lockName;
    private readonly object _logGate = new();

    public LocalState()
    {
        _directory = Path.GetFullPath(Environment.GetEnvironmentVariable("FLOWVIEWER_DATA") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowViewer"));
        _lockName = @"Local\FlowViewer.State." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_directory.ToUpperInvariant())));
        Indexes = new SizeIndexStore(Path.Combine(_directory, "sizes"));
    }

    public SizeIndexStore Indexes { get; }
    private string ReadingDirectory => Path.Combine(_directory, "reading");
    private string PasswordFile => Path.Combine(_directory, "passwords.dat");

    public ReadingState? Read(ArchiveIdentity identity)
    {
        try { return ReadJson<ReadingState>(StatePath(identity)); }
        catch (Exception error) when (IsStorageError(error)) { return null; }
    }

    public void SaveReadingPosition(ArchiveIdentity identity, ScrollAnchor position)
    {
        try
        {
            using var mutex = LockState();
            WriteAtomically(StatePath(identity), stream =>
                JsonSerializer.Serialize(stream, new ReadingState(position.Index, position.Fraction)));
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Log("无法保存阅读进度", error);
        }
    }

    public string[] ReadPasswords()
    {
        try
        {
            using var mutex = LockState();
            return ReadOrMigratePasswords();
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Log("无法读取密码库", error);
            return [];
        }
    }

    public void RememberPassword(string password)
    {
        try
        {
            using var mutex = LockState();
            string[] known = ReadOrMigratePasswords();
            if (known.Length == 0 || known[0] != password)
                WritePasswords(known.Where(candidate => candidate != password).Prepend(password).ToArray());
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Log("无法保存压缩包密码", error);
        }
    }

    private string[] ReadOrMigratePasswords()
    {
        if (File.Exists(PasswordFile))
        {
            byte[] encrypted = File.ReadAllBytes(PasswordFile);
            byte[] clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<string[]>(clear)?
                    .Where(candidate => candidate is not null).Distinct(StringComparer.Ordinal).ToArray() ?? [];
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }

        if (!Directory.Exists(ReadingDirectory))
            return [];

        var imported = new List<(string File, ReadingState Reading, string Password)>();
        foreach (FileInfo file in new DirectoryInfo(ReadingDirectory).EnumerateFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            try
            {
                if (ReadJson<LegacyReadingState>(file.FullName) is not { ProtectedPassword: { Length: > 0 } encoded } state)
                    continue;

                byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encoded), null, DataProtectionScope.CurrentUser);
                try
                {
                    imported.Add((file.FullName, new ReadingState(state.Index, state.Fraction), Encoding.UTF8.GetString(clear)));
                }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            catch (Exception error) when (IsStorageError(error))
            {
                Log("无法读取旧版密码记录", error);
            }
        }

        string[] passwords = imported.Select(record => record.Password).Distinct(StringComparer.Ordinal).ToArray();
        if (passwords.Length == 0)
            return passwords;

        WritePasswords(passwords);
        foreach (var (file, reading, _) in imported)
        {
            try { WriteAtomically(file, stream => JsonSerializer.Serialize(stream, reading)); }
            catch (Exception error) when (IsStorageError(error))
            {
                Log("无法更新旧版阅读记录", error);
            }
        }
        return passwords;
    }

    private void WritePasswords(string[] passwords)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(passwords);
        try
        {
            byte[] encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
            WriteAtomically(PasswordFile, stream => stream.Write(encrypted));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private StateLock LockState() => new(_lockName);

    private sealed class StateLock : IDisposable
    {
        private readonly Mutex _mutex;

        public StateLock(string name)
        {
            _mutex = new Mutex(false, name);
            try
            {
                if (!_mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("本地存储正忙。");
            }
            catch (AbandonedMutexException)
            {
                // Ownership was granted after another FlowViewer process exited.
            }
            catch
            {
                _mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }

    private static T? ReadJson<T>(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream);
    }

    private static void WriteAtomically(string file, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
                write(stream);
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException or TimeoutException;

    public void Log(string message, Exception error)
    {
        lock (_logGate)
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

    private string StatePath(ArchiveIdentity identity) => Path.Combine(ReadingDirectory, identity.Key + ".json");
}
