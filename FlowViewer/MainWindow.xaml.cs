using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FlowViewer.Core.Archive;
using FlowViewer.Core.Caching;
using FlowViewer.Core.Layout;

namespace FlowViewer;

public partial class MainWindow : Window
{
    private readonly LocalState _state = new();
    private readonly SevenZipArchiveReaderFactory _factory = new();
    private readonly CancellationTokenSource _startupStop = new();
    private readonly TaskCompletionSource _startupComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _startupPath;
    private ViewerSession? _session;
    private string? _archiveName;
    private bool _startupStarted;
    private bool _closing;
    private bool _readyToClose;

    public MainWindow(string startupPath)
    {
        _startupPath = startupPath;
        InitializeComponent();
        NoticeText.Text = Path.GetFileName(startupPath);
        Loaded += LoadStartupArchive;
        Viewport.ViewportChanged += range => _session?.Update(range);
    }

    public Task StartupCompletion => _startupComplete.Task;

    private async void LoadStartupArchive(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadStartupArchive;
        _startupStarted = true;
        var token = _startupStop.Token;
        try
        {
            var (identity, saved, cachedSizes) = await Task.Run(() =>
            {
                var identity = ArchiveIdentity.FromPath(_startupPath);
                return (identity, _state.Read(identity), _state.Indexes.Read(identity));
            }, token);
            var selection = await ReadArchive(identity, token);
            token.ThrowIfCancellationRequested();
            if (selection is null)
            {
                ShowNotice("已取消打开", "关闭窗口后可重新选择压缩包。");
                return;
            }
            var (entries, password) = selection.Value;
            ScrollAnchor? position = saved is not null && saved.Index >= 0 && saved.Index < entries.Length &&
                double.IsFinite(saved.Fraction) && saved.Fraction is >= 0 and <= 1
                    ? new ScrollAnchor(saved.Index, 0, saved.Fraction) : null;

            _archiveName = Path.GetFileName(identity.Path);
            _session = new ViewerSession(identity, entries, password, cachedSizes, Viewport, _state.Indexes,
                _factory, RefreshStatus, _state.Log);
            if (entries.Length == 0)
                ShowNotice("压缩包中没有图片", "支持 JPG、PNG、WebP、BMP 和 GIF。");
            else
                ArchiveNotice.Visibility = Visibility.Collapsed;
            Viewport.SetContent(_session.Layout, _session.GetImage, position);
            Viewport.Focus();
            RefreshStatus();
            _state.SaveReadingPosition(identity, Viewport.ReadingPosition);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _state.Log("压缩包打开失败", error);
            ShowNotice("无法打开压缩包", error switch
            {
                ArchiveReadException => error.Message,
                FileNotFoundException or DirectoryNotFoundException => "找不到此文件，请确认路径是否正确。",
                UnauthorizedAccessException => "没有权限读取此文件。",
                DllNotFoundException or BadImageFormatException => "无法加载 7z.dll，请检查发布目录中的原生库。",
                IOException => "无法读取此文件，请确认文件未被其他程序独占。",
                _ => "详细信息已写入日志。"
            });
        }
        finally
        {
            OpenProgress.Visibility = Visibility.Collapsed;
            _startupComplete.TrySetResult();
        }
    }

    private async Task<(ArchiveEntry[] Entries, string? Password)?> ReadArchive(ArchiveIdentity identity,
        CancellationToken token)
    {
        try { return (await ReadCatalog(null), null); }
        catch (ArchivePasswordException) { }

        string[] knownPasswords = await Task.Run(_state.ReadPasswords, token);
        foreach (string candidate in knownPasswords)
        {
            try
            {
                ArchiveEntry[] entries = await ReadCatalog(candidate);
                await Task.Run(() => _state.RememberPassword(candidate), token);
                return (entries, candidate);
            }
            catch (ArchiveReadException error) when (error is ArchivePasswordException or CorruptArchiveException)
            {
                // Legacy encryption can report failed verification as damaged data.
            }
        }

        string message = knownPasswords.Length == 0
            ? "此压缩包需要密码。" : "已尝试密码库中的密码，请输入这个压缩包的密码。";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var dialog = new PasswordDialog(Path.GetFileName(identity.Path), message) { Owner = this };
            if (dialog.ShowDialog() != true)
                return null;
            string password = dialog.EnteredPassword;
            try
            {
                ArchiveEntry[] entries = await ReadCatalog(password);
                await Task.Run(() => _state.RememberPassword(password), token);
                return (entries, password);
            }
            catch (ArchivePasswordException error) { message = error.Message; }
        }

        Task<ArchiveEntry[]> ReadCatalog(string? password) => Task.Run(() =>
        {
            using var reader = _factory.Open(identity.Path, password, cancellationToken: token);
            return reader.Entries.ToArray();
        }, token);
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_readyToClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _startupStop.Cancel();
        Loaded -= LoadStartupArchive;
        try
        {
            if (_startupStarted)
                await StartupCompletion;
            else
                _startupComplete.TrySetResult();
            if (_session is { } session)
            {
                _state.SaveReadingPosition(session.Identity, Viewport.ReadingPosition);
                session.Dispose();
                _session = null;
                Viewport.SetContent(null, null);
                await session.Completion;
            }
        }
        catch (Exception error) { _state.Log("后台任务退出失败", error); }
        finally { _startupStop.Dispose(); }
        // Avoid calling Close from within the Closing event's stack.
        await Dispatcher.Yield();
        _readyToClose = true;
        Close();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control && _session is { Entries.Length: > 0 })
        {
            JumpLabel.Text = $"跳转到图片 · 共 {_session.Entries.Length:N0} 张";
            JumpError.Visibility = Visibility.Collapsed;
            JumpPanel.Visibility = Visibility.Visible;
            PageNumber.Text = (Viewport.Range.First + 1).ToString(CultureInfo.CurrentCulture);
            PageNumber.Focus();
            PageNumber.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && JumpPanel.IsVisible)
        {
            HideJumpPanel();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void JumpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Jump();
            e.Handled = true;
        }
    }

    private void JumpClick(object sender, RoutedEventArgs e) => Jump();

    private void Jump()
    {
        if (_session is not { } session)
            return;
        if (!int.TryParse(PageNumber.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int index) ||
            index < 1 || index > session.Entries.Length)
        {
            JumpError.Text = $"请输入 1 至 {session.Entries.Length:N0} 的图片序号。";
            JumpError.Visibility = Visibility.Visible;
            PageNumber.Focus();
            PageNumber.SelectAll();
            return;
        }
        HideJumpPanel();
        Viewport.JumpTo(index - 1);
    }

    private void HideJumpPanel()
    {
        JumpPanel.Visibility = Visibility.Collapsed;
        Viewport.Focus();
    }

    private void RefreshStatus()
    {
        if (_session is not { } session)
            return;
        var range = Viewport.Range;
        Title = session.Entries.Length == 0 ? $"{_archiveName} · FlowViewer" :
            $"{_archiveName} · {range.First + 1:N0} / {session.Entries.Length:N0}";
        string status = session switch
        {
            { Entries.Length: 0 } => "没有可浏览的图片",
            _ when session.IsLoading(range) => range.Fast ? "正在加载预览…" : "正在加载图片…",
            { FailedCount: > 0 } => $"{session.FailedCount:N0} 张图片读取失败",
            _ => "就绪"
        };
        AutomationProperties.SetHelpText(Viewport, status);
    }

    private void ShowNotice(string title, string message)
    {
        NoticeTitle.Text = title;
        NoticeText.Text = message;
        ArchiveNotice.Visibility = Visibility.Visible;
        OpenProgress.Visibility = Visibility.Collapsed;
    }

    private void WindowSourceInitialized(object? sender, EventArgs e) => UseDarkTitleBar(this);

    internal static void UseDarkTitleBar(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        int dark = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
