using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using FlowViewer.Core.Archive;
using FlowViewer.Core.Caching;
using FlowViewer.Core.Layout;
using Microsoft.Win32;

namespace FlowViewer;

public partial class MainWindow : Window
{
    private readonly LocalState _state = new();
    private readonly SevenZipArchiveReaderFactory _factory = new();
    private readonly List<Task> _retiring = [];
    private ViewerSession? _session;
    private CancellationTokenSource? _opening;
    private string? _currentPassword;
    private ZipNameEncoding _currentEncoding;
    private bool _closing;
    private bool _readyToClose;

    public MainWindow()
    {
        InitializeComponent();
        Viewport.ViewportChanged += range => _session?.Update(range);
    }

    public async Task OpenArchiveAsync(string path, ZipNameEncoding encoding = ZipNameEncoding.Automatic)
    {
        if (_closing)
            return;
        _opening?.Cancel();
        using var request = new CancellationTokenSource();
        _opening = request;
        var token = request.Token;
        MessageBanner.Visibility = Visibility.Collapsed;
        OpenProgress.Visibility = Visibility.Visible;
        LoadingStatus.Text = "正在读取压缩包目录…";
        try
        {
            var (identity, saved, cachedSizes) = await Task.Run(() =>
            {
                var identity = ArchiveIdentity.FromPath(path);
                return (identity, _state.Read(identity), _state.Indexes.Read(identity));
            }, token);
            string? password = _session?.Identity == identity ? _currentPassword : _state.GetPassword(saved);
            bool triedPassword = password is not null;
            ArchiveEntry[] entries;
            while (true)
            {
                try
                {
                    entries = await Task.Run(() =>
                    {
                        using var reader = _factory.Open(identity.Path, password, encoding, token);
                        return reader.Entries.ToArray();
                    }, token);
                    break;
                }
                catch (ArchivePasswordException error)
                {
                    token.ThrowIfCancellationRequested();
                    password = AskPassword(Path.GetFileName(path), triedPassword ? error.Message : "此压缩包需要密码。");
                    if (password is null)
                        return;
                    triedPassword = true;
                }
            }
            token.ThrowIfCancellationRequested();
            ScrollAnchor? position = _session?.Identity == identity ? Viewport.ReadingPosition :
                saved is not null && saved.Index >= 0 && saved.Index < entries.Length &&
                double.IsFinite(saved.Fraction) && saved.Fraction is >= 0 and <= 1
                    ? new ScrollAnchor(saved.Index, 0, saved.Fraction) : null;

            RetireSession();
            _session = new ViewerSession(identity, entries, password, cachedSizes, Viewport, _state.Indexes,
                _factory, RefreshStatus, _state.Log);
            _currentPassword = password;
            _currentEncoding = encoding;
            UpdateEncodingMenu();
            ArchiveTitle.Text = Path.GetFileName(identity.Path);
            ArchiveTitle.ToolTip = identity.Path;
            Title = $"{ArchiveTitle.Text} · FlowViewer";
            PageNumber.Clear();
            PageNumber.IsEnabled = JumpButton.IsEnabled = entries.Length > 0;
            NavigationTools.Visibility = entries.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyHeading.Text = "压缩包中没有图片";
            EmptyDescription.Text = "支持 JPG、PNG、WebP、BMP 和 GIF。";
            Viewport.SetContent(_session.Layout, _session.GetImage, position);
            Viewport.Focus();
            _state.Save(identity, Viewport.ReadingPosition, password);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                _state.Log("压缩包打开失败", error);
                ShowMessage(error switch
                {
                    ArchiveReadException => error.Message,
                    FileNotFoundException or DirectoryNotFoundException => "找不到此文件，请确认路径是否正确。",
                    UnauthorizedAccessException => "没有权限读取此文件。",
                    DllNotFoundException or BadImageFormatException => "无法加载 7z.dll，请检查发布目录中的原生库。",
                    IOException => "无法读取此文件，请确认文件未被其他程序独占。",
                    _ => "打开压缩包失败。详细信息已写入日志。"
                });
            }
        }
        finally
        {
            if (ReferenceEquals(_opening, request))
            {
                _opening = null;
                OpenProgress.Visibility = Visibility.Collapsed;
                RefreshStatus();
                UpdateEncodingMenu();
            }
        }
    }

    private string? AskPassword(string archiveName, string message)
    {
        var dialog = new PasswordDialog(archiveName, message) { Owner = this };
        return dialog.ShowDialog() == true ? dialog.EnteredPassword : null;
    }

    private async void OpenExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "压缩包 (*.zip;*.rar)|*.zip;*.rar|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            await OpenArchiveAsync(dialog.FileName);
    }

    private void CloseExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        _opening?.Cancel();
        RetireSession();
        Viewport.SetContent(null, null);
        Title = "FlowViewer";
        ArchiveTitle.Text = "";
        ArchiveTitle.ToolTip = null;
        PageNumber.Clear();
        PageNumber.IsEnabled = JumpButton.IsEnabled = false;
        NavigationTools.Visibility = Visibility.Collapsed;
        EmptyHeading.Text = "打开图片压缩包";
        EmptyDescription.Text = "将 ZIP 或 RAR 拖到窗口，或选择一个文件。";
        EmptyState.Visibility = Visibility.Visible;
        MessageBanner.Visibility = Visibility.Collapsed;
        UpdateEncodingMenu();
        RefreshStatus();
    }

    private void RetireSession()
    {
        _retiring.RemoveAll(task => task.IsCompletedSuccessfully);
        if (_session is null)
            return;
        _state.Save(_session.Identity, Viewport.ReadingPosition, _currentPassword);
        _session.Dispose();
        _retiring.Add(_session.Completion);
        _session = null;
        _currentPassword = null;
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_readyToClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        _opening?.Cancel();
        RetireSession();
        Viewport.SetContent(null, null);
        try { await Task.WhenAll(_retiring); }
        catch (Exception error) { _state.Log("后台任务退出失败", error); }
        // Leave the current Closing event even when there were no workers.
        await System.Windows.Threading.Dispatcher.Yield();
        _readyToClose = true;
        Close();
    }

    private void WindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DropPath(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void WindowDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DropPath(e) is { } path)
            await OpenArchiveAsync(path);
    }

    private static string? DropPath(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return null;
        return paths.FirstOrDefault(path => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".rar");
    }

    private void FileButtonClick(object sender, RoutedEventArgs e)
    {
        if (FileButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = FileButton;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private async void EncodingClick(object sender, RoutedEventArgs e)
    {
        if (_session is not null && sender is MenuItem { Tag: string tag } &&
            Enum.TryParse(tag, out ZipNameEncoding encoding) && _currentEncoding != encoding)
            await OpenArchiveAsync(_session.Identity.Path, encoding);
        UpdateEncodingMenu();
    }

    private void UpdateEncodingMenu()
    {
        EncodingMenu.IsEnabled = _session is { } session &&
            Path.GetExtension(session.Identity.Path).Equals(".zip", StringComparison.OrdinalIgnoreCase);
        foreach (MenuItem item in EncodingMenu.Items)
            item.IsChecked = item.Tag as string == _currentEncoding.ToString();
    }

    private async void ClearIndexesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(_state.Indexes.Clear);
            ShowMessage("已清理尺寸索引。浏览时会重新生成索引。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _state.Log("无法清理尺寸索引", error);
            ShowMessage("无法清理尺寸索引。");
        }
    }

    private void JumpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Jump();
            e.Handled = true;
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control && PageNumber.IsEnabled)
        {
            PageNumber.Focus();
            PageNumber.SelectAll();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void JumpClick(object sender, RoutedEventArgs e) => Jump();

    private void Jump()
    {
        if (_session is not { } session)
            return;
        if (!int.TryParse(PageNumber.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int index) ||
            index < 1 || index > session.Entries.Length)
        {
            ShowMessage($"请输入 1 至 {session.Entries.Length:N0} 的图片序号。");
            PageNumber.Focus();
            PageNumber.SelectAll();
            return;
        }
        MessageBanner.Visibility = Visibility.Collapsed;
        Viewport.JumpTo(index - 1);
    }

    private void RefreshStatus()
    {
        var range = Viewport.Range;
        PositionStatus.Text = $"{range.First + 1:N0} / {_session?.Entries.Length ?? 0:N0}";
        CacheStatus.Text = $"图片缓存  {(_session?.CacheBytes ?? 0) / 1048576.0:N0} MiB";
        if (_opening is not null)
        {
            LoadingStatus.Text = "正在读取压缩包目录…";
            return;
        }
        LoadingStatus.Text = _session switch
        {
            null => "就绪",
            { Entries.Length: 0 } => "没有可浏览的图片",
            _ when _session.IsLoading(range) => range.Fast ? "正在加载预览…" : "正在加载图片…",
            { FailedCount: > 0 } => $"{_session.FailedCount:N0} 张图片读取失败",
            _ when range.Fast => "滚动预览",
            _ => "就绪"
        };
    }

    private void ShowMessage(string message)
    {
        MessageText.Text = message;
        MessageBanner.Visibility = Visibility.Visible;
    }

    private void DismissMessageClick(object sender, RoutedEventArgs e) => MessageBanner.Visibility = Visibility.Collapsed;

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
