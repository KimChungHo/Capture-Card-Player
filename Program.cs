using System.Runtime.InteropServices;

namespace CaptureCardPlayer;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string? selfTestDevice = ParseArgument(args, "--self-test-device=", "/self-test-device=");
        if (!string.IsNullOrWhiteSpace(selfTestDevice))
        {
            string? selfTestFormat = ParseArgument(args, "--self-test-format=", "/self-test-format=");
            Environment.ExitCode = DirectShowDeviceSelfTest.Run(selfTestDevice, selfTestFormat);
            return;
        }

        using var screenSaverBlocker = new ScreenSaverBlocker();
        using var previewForm = new PreviewForm(ParseDeviceSelector(args));

        void UpdateScreenSaverBlocker(object? sender, EventArgs e)
        {
            screenSaverBlocker.SetActive(previewForm.Visible && previewForm.WindowState != FormWindowState.Minimized);
        }

        previewForm.VisibleChanged += UpdateScreenSaverBlocker;
        previewForm.Resize += UpdateScreenSaverBlocker;
        Application.Run(previewForm);
    }

    private static string? ParseDeviceSelector(string[] args) =>
        ParseArgument(args, "--device=", "/device=");

    private static string? ParseArgument(string[] args, params string[] prefixes)
    {
        foreach (string arg in args)
        {
            foreach (string prefix in prefixes)
            {
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return arg[prefix.Length..].Trim('"');
                }
            }
        }

        return null;
    }
}

internal static class DirectShowDeviceSelfTest
{
    public static int Run(string deviceSelector, string? formatSelector)
    {
        DiagnosticLog.Write(
            $"Device self-test started: device={deviceSelector}, format={formatSelector ?? "default"}");

        try
        {
            CaptureFormatOption? format = ResolveFormat(deviceSelector, formatSelector);
            using var host = new Form
            {
                ClientSize = new Size(640, 360),
                ShowInTaskbar = false,
            };

            _ = host.Handle;
            using DirectShowPreviewGraph graph = DirectShowPreviewGraph.Start(
                host.Handle,
                host.ClientSize,
                deviceSelector,
                format);
            graph.SetVolumePercent(0);
            Application.DoEvents();
            Thread.Sleep(750);

            DiagnosticLog.Write(
                $"Device self-test passed: device={graph.DeviceName}, format={graph.FormatName}");
            return 0;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Device self-test failed: {ex}");
            return 1;
        }
    }

    private static CaptureFormatOption? ResolveFormat(string deviceSelector, string? formatSelector)
    {
        if (string.IsNullOrWhiteSpace(formatSelector))
        {
            return null;
        }

        IReadOnlyList<CaptureFormatOption> formats =
            DirectShowPreviewGraph.ListVideoCaptureFormats(deviceSelector);
        DiagnosticLog.Write(
            $"Device self-test found {formats.Count} selectable format(s) for {deviceSelector}.");

        CaptureFormatOption? format = formats.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, formatSelector, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.DisplayName, formatSelector, StringComparison.OrdinalIgnoreCase));

        return format ?? throw new InvalidOperationException(
            $"The self-test format was not found for {deviceSelector}: {formatSelector}");
    }
}

internal sealed class ScreenSaverBlocker : IDisposable
{
    private const ExecutionState PreventScreenSaver = ExecutionState.Continuous | ExecutionState.DisplayRequired;

    private bool active;

    public void SetActive(bool shouldBlock)
    {
        if (active == shouldBlock)
        {
            return;
        }

        ExecutionState state = shouldBlock ? PreventScreenSaver : ExecutionState.Continuous;
        if (SetThreadExecutionState(state) == 0)
        {
            string action = shouldBlock ? "disable" : "restore";
            DiagnosticLog.Write($"Failed to {action} screen saver state: {Marshal.GetLastWin32Error()}");
            return;
        }

        active = shouldBlock;
    }

    public void Dispose()
    {
        SetActive(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    [Flags]
    private enum ExecutionState : uint
    {
        Continuous = 0x80000000,
        DisplayRequired = 0x00000002,
    }
}

internal sealed class PreviewForm : Form
{
    private const int WmSysCommand = 0x0112;
    private const int ScScreenSave = 0xF140;
    private const int CursorHideDelayMilliseconds = 3000;
    private const int CursorPollIntervalMilliseconds = 250;

    private string? currentDeviceSelector;
    private CaptureFormatOption? currentFormat;
    private readonly PreviewPanel previewHost = new();
    private readonly Label statusLabel = new();
    private readonly ContextMenuStrip deviceMenu = new();
    private readonly System.Windows.Forms.Timer cursorIdleTimer = new();
    private DirectShowPreviewGraph? graph;
    private long lastMenuOpenedTicks;
    private Point lastCursorPosition;
    private long lastCursorMovedTicks;
    private bool cursorHidden;
    private int volumePercent;

    public PreviewForm(string? deviceSelector)
    {
        AppSettings settings = UserSettings.Load();
        volumePercent = settings.VolumePercent;
        currentDeviceSelector = ResolveStartupDevice(deviceSelector ?? settings.DeviceName);
        currentFormat = ResolveStartupFormat(currentDeviceSelector, settings.FormatKey);
        lastCursorPosition = Cursor.Position;
        lastCursorMovedTicks = Environment.TickCount64;

        KeyPreview = true;
        Text = "CaptureCardPlayer";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath)
            ?? System.Drawing.SystemIcons.Application;
        BackColor = Color.Black;
        ClientSize = new Size(1280, 720);
        MinimumSize = new Size(320, 180);
        StartPosition = FormStartPosition.CenterScreen;

        previewHost.BackColor = Color.Black;
        previewHost.Dock = DockStyle.Fill;
        Controls.Add(previewHost);

        statusLabel.AutoSize = false;
        statusLabel.Dock = DockStyle.Fill;
        statusLabel.BackColor = Color.Black;
        statusLabel.ForeColor = Color.White;
        statusLabel.TextAlign = ContentAlignment.MiddleCenter;
        statusLabel.Font = new Font(Font.FontFamily, 12.0f, FontStyle.Regular);
        statusLabel.Visible = false;
        Controls.Add(statusLabel);
        statusLabel.BringToFront();

        previewHost.Resize += (_, _) =>
        {
            graph?.Resize(previewHost.ClientSize);
            previewHost.Invalidate();
        };
        previewHost.MenuRequested += (_, point) => ShowDeviceMenu(point);
        previewHost.SettingsRequested += (_, _) => ShowDeviceSettings();
        previewHost.WheelRequested += (_, delta) => ChangeVolume(delta);
        previewHost.ShortcutRequested += (_, shortcut) => HandleShortcut(shortcut);
        MouseWheel += (_, e) => ChangeVolume(e.Delta);
        statusLabel.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                ShowDeviceMenu(statusLabel.PointToScreen(e.Location));
            }
        };
        statusLabel.MouseWheel += (_, e) => ChangeVolume(e.Delta);
        statusLabel.DoubleClick += (_, _) => ShowDeviceSettings();

        cursorIdleTimer.Interval = CursorPollIntervalMilliseconds;
        cursorIdleTimer.Tick += (_, _) => UpdateCursorVisibility();
        cursorIdleTimer.Start();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (HandleShortcut(keyData))
        {
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmSysCommand && (m.WParam.ToInt64() & 0xFFF0) == ScScreenSave &&
            Visible && WindowState != FormWindowState.Minimized)
        {
            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        BeginInvoke((MethodInvoker)(() => StartPreview()));
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        cursorIdleTimer.Stop();
        cursorIdleTimer.Dispose();
        ShowCursorIfHidden();
        graph?.Dispose();
        graph = null;
        base.OnFormClosed(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        ShowCursorIfHidden();
        ResetCursorIdleTimer();
        base.OnDeactivate(e);
    }

    private void StartPreview(bool allowFormatFallback = true)
    {
        try
        {
            DiagnosticLog.Write("Starting preview.");
            graph = DirectShowPreviewGraph.Start(
                previewHost.Handle,
                previewHost.ClientSize,
                currentDeviceSelector,
                currentFormat);
            graph.SetVolumePercent(volumePercent);
            statusLabel.Visible = false;
            currentDeviceSelector = graph.DeviceName;
            if (graph.AppliedFormat is not null)
            {
                currentFormat = graph.AppliedFormat;
            }
            else if (currentFormat is { IsDeviceDefault: false })
            {
                currentFormat = CaptureFormatOption.DeviceDefault;
            }

            SaveCurrentSettings();
            UpdateWindowTitle();
            DiagnosticLog.Write($"Preview started: {graph.DeviceName}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write(ex.ToString());
            if (allowFormatFallback && currentFormat is { IsDeviceDefault: false })
            {
                DiagnosticLog.Write("Retrying the selected device with its default format.");
                currentFormat = null;
                SaveCurrentSettings();
                graph?.Dispose();
                graph = null;
                StartPreview(allowFormatFallback: false);
                return;
            }

            statusLabel.Text = $"{ex.Message}{Environment.NewLine}{Environment.NewLine}Log: {DiagnosticLog.Path}";
            statusLabel.Visible = true;
            graph?.Dispose();
            graph = null;
        }
    }

    private void ChangeVolume(int wheelDelta)
    {
        int direction = Math.Sign(wheelDelta);
        if (direction == 0)
        {
            return;
        }

        volumePercent = Math.Clamp(volumePercent + (direction * 5), 0, 150);
        SaveCurrentSettings();
        graph?.SetVolumePercent(volumePercent);
        UpdateWindowTitle();
        DiagnosticLog.Write($"Volume changed: {volumePercent}%.");
    }

    private bool HandleShortcut(Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.C))
        {
            CopyCurrentFrameToClipboard();
            return true;
        }

        if (keyData == (Keys.Control | Keys.E))
        {
            SaveCurrentFrameToPictures();
            return true;
        }

        return false;
    }

    private void CopyCurrentFrameToClipboard()
    {
        try
        {
            using Bitmap frame = CapturePreviewArea();
            Clipboard.SetImage((Bitmap)frame.Clone());
            DiagnosticLog.Write("Current frame copied to clipboard.");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to copy current frame: {ex}");
        }
    }

    private void SaveCurrentFrameToPictures()
    {
        try
        {
            using Bitmap frame = CapturePreviewArea();
            string picturesPath = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrWhiteSpace(picturesPath))
            {
                picturesPath = AppContext.BaseDirectory;
            }

            Directory.CreateDirectory(picturesPath);

            string fileName = $"CaptureCardPlayer_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
            string filePath = Path.Combine(picturesPath, fileName);
            frame.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
            DiagnosticLog.Write($"Current frame saved: {filePath}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to save current frame: {ex}");
        }
    }

    private Bitmap CapturePreviewArea()
    {
        DirectShowPreviewGraph? currentGraph = graph;
        if (currentGraph is not null)
        {
            try
            {
                return currentGraph.CaptureCurrentFrame();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Renderer frame capture failed. Falling back to screen capture: {ex}");
            }
        }

        Rectangle captureArea = currentGraph?.VideoBounds ?? new Rectangle(Point.Empty, previewHost.ClientSize);
        if (captureArea.Width <= 0 || captureArea.Height <= 0)
        {
            captureArea = new Rectangle(Point.Empty, previewHost.ClientSize);
        }

        Rectangle bounds = new(previewHost.PointToScreen(captureArea.Location), captureArea.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new InvalidOperationException("Preview area is empty.");
        }

        var bitmap = new Bitmap(bounds.Width, bounds.Height);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

        Size targetSize = currentGraph?.CaptureSize ?? Size.Empty;
        if (targetSize.Width <= 0 || targetSize.Height <= 0 || targetSize == bitmap.Size)
        {
            return bitmap;
        }

        var resized = new Bitmap(targetSize.Width, targetSize.Height);
        using (Graphics resizedGraphics = Graphics.FromImage(resized))
        {
            resizedGraphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            resizedGraphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            resizedGraphics.DrawImage(bitmap, new Rectangle(Point.Empty, targetSize));
        }

        bitmap.Dispose();
        return resized;
    }

    private void UpdateWindowTitle()
    {
        string deviceName = graph?.DeviceName ?? "No Device";
        string formatName = graph?.FormatName ?? (currentFormat?.DisplayName ?? CaptureFormatOption.DeviceDefault.DisplayName);
        Text = $"CaptureCardPlayer - {deviceName} - {formatName} - {volumePercent}%";
    }

    private void RestartPreview(string? selector, CaptureFormatOption? format = null)
    {
        currentDeviceSelector = selector;
        currentFormat = format;
        SaveCurrentSettings();
        graph?.Dispose();
        graph = null;
        StartPreview();
    }

    private void SaveCurrentSettings()
    {
        UserSettings.Save(new AppSettings(
            volumePercent,
            currentDeviceSelector,
            currentFormat is { IsDeviceDefault: false } ? currentFormat.Key : null));
    }

    private static string? ResolveStartupDevice(string? preferredDeviceName)
    {
        try
        {
            IReadOnlyList<string> devices = DirectShowPreviewGraph.ListVideoCaptureDeviceNames();
            if (devices.Count == 0)
            {
                return preferredDeviceName;
            }

            if (!string.IsNullOrWhiteSpace(preferredDeviceName))
            {
                foreach (string deviceName in devices)
                {
                    if (string.Equals(deviceName, preferredDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        return deviceName;
                    }
                }
            }

            return devices[0];
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to resolve startup device: {ex}");
            return preferredDeviceName;
        }
    }

    private static CaptureFormatOption? ResolveStartupFormat(string? deviceName, string? preferredFormatKey)
    {
        if (string.IsNullOrWhiteSpace(deviceName) || string.IsNullOrWhiteSpace(preferredFormatKey))
        {
            return null;
        }

        try
        {
            foreach (CaptureFormatOption format in DirectShowPreviewGraph.ListVideoCaptureFormats(deviceName))
            {
                if (string.Equals(format.Key, preferredFormatKey, StringComparison.OrdinalIgnoreCase))
                {
                    return format;
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to resolve startup format: {ex}");
        }

        return null;
    }

    private void ShowDeviceSettings()
    {
        try
        {
            ShowCursorIfHidden();
            ResetCursorIdleTimer();
            using var dialog = new DeviceSettingsDialog(currentDeviceSelector ?? graph?.DeviceName, currentFormat);
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                RestartPreview(dialog.SelectedDeviceName, dialog.SelectedFormat);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to show device settings: {ex}");
        }
    }

    private void ShowDeviceMenu(Point screenPoint)
    {
        ShowCursorIfHidden();
        ResetCursorIdleTimer();
        deviceMenu.Items.Clear();

        try
        {
            IReadOnlyList<string> devices = DirectShowPreviewGraph.ListVideoCaptureDeviceNames();
            if (devices.Count == 0)
            {
                deviceMenu.Items.Add(new ToolStripMenuItem("No video capture devices") { Enabled = false });
            }

            for (int i = 0; i < devices.Count; i++)
            {
                string deviceName = devices[i];
                var item = new ToolStripMenuItem(deviceName)
                {
                    Checked = string.Equals(graph?.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase),
                    Tag = deviceName,
                };
                item.Click += (_, _) => RestartPreview((string)item.Tag);
                deviceMenu.Items.Add(item);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to build device menu: {ex}");
            deviceMenu.Items.Add(new ToolStripMenuItem("Failed to read devices") { Enabled = false });
        }

        if (deviceMenu.Items.Count > 0)
        {
            deviceMenu.Items.Add(new ToolStripSeparator());
        }

        var refresh = new ToolStripMenuItem("Refresh");
        refresh.Click += (_, _) => ShowDeviceMenu(screenPoint);
        deviceMenu.Items.Add(refresh);

        long nowTicks = Environment.TickCount64;
        if (nowTicks - lastMenuOpenedTicks < 250)
        {
            return;
        }

        lastMenuOpenedTicks = nowTicks;
        deviceMenu.Show(previewHost, previewHost.PointToClient(screenPoint));
    }

    private void UpdateCursorVisibility()
    {
        long nowTicks = Environment.TickCount64;
        Point currentPosition = Cursor.Position;

        if (currentPosition != lastCursorPosition)
        {
            lastCursorPosition = currentPosition;
            lastCursorMovedTicks = nowTicks;
            ShowCursorIfHidden();
        }

        if (!Bounds.Contains(currentPosition) || Form.ActiveForm != this || deviceMenu.Visible)
        {
            ShowCursorIfHidden();
            lastCursorMovedTicks = nowTicks;
            return;
        }

        if (nowTicks - lastCursorMovedTicks >= CursorHideDelayMilliseconds)
        {
            HideCursorIfVisible();
        }
    }

    private void ResetCursorIdleTimer()
    {
        lastCursorPosition = Cursor.Position;
        lastCursorMovedTicks = Environment.TickCount64;
    }

    private void HideCursorIfVisible()
    {
        if (cursorHidden)
        {
            return;
        }

        Cursor.Hide();
        cursorHidden = true;
    }

    private void ShowCursorIfHidden()
    {
        if (!cursorHidden)
        {
            return;
        }

        Cursor.Show();
        cursorHidden = false;
    }
}

internal sealed class PreviewPanel : Panel
{
    private const int WmContextMenu = 0x007B;
    private const int WmKeyDown = 0x0100;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmMouseWheel = 0x020A;

    public event EventHandler<Point>? MenuRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler<int>? WheelRequested;
    public event EventHandler<Keys>? ShortcutRequested;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmContextMenu)
        {
            Point point = GetContextMenuPoint(m.LParam);
            MenuRequested?.Invoke(this, point);
            return;
        }

        if (m.Msg == WmLButtonDblClk)
        {
            SettingsRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (m.Msg == WmMouseWheel)
        {
            int delta = unchecked((short)(((long)m.WParam >> 16) & 0xFFFF));
            WheelRequested?.Invoke(this, delta);
            return;
        }

        if (m.Msg == WmKeyDown)
        {
            Keys shortcut = (Keys)(int)m.WParam | ModifierKeys;
            if (shortcut is (Keys.Control | Keys.C) or (Keys.Control | Keys.E))
            {
                ShortcutRequested?.Invoke(this, shortcut);
                return;
            }
        }

        base.WndProc(ref m);
    }

    private Point GetContextMenuPoint(IntPtr lParam)
    {
        long raw = lParam.ToInt64();
        if (raw == -1)
        {
            return PointToScreen(new Point(Width / 2, Height / 2));
        }

        int x = unchecked((short)(raw & 0xFFFF));
        int y = unchecked((short)((raw >> 16) & 0xFFFF));
        return new Point(x, y);
    }
}

internal sealed class DeviceSettingsDialog : Form
{
    private readonly ComboBox deviceCombo = new();
    private readonly ComboBox formatCombo = new();
    private readonly Button okButton = new();
    private readonly Button cancelButton = new();
    private bool loading;

    public DeviceSettingsDialog(string? currentDeviceName, CaptureFormatOption? currentFormat)
    {
        Text = "Device Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(620, 180);

        var deviceLabel = new Label
        {
            AutoSize = true,
            Location = new Point(20, 25),
            Text = "Device",
        };

        deviceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        deviceCombo.Location = new Point(95, 20);
        deviceCombo.Size = new Size(485, 28);
        deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!loading)
            {
                LoadFormats(null);
            }
        };

        var formatLabel = new Label
        {
            AutoSize = true,
            Location = new Point(20, 70),
            Text = "Format",
        };

        formatCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        formatCombo.Location = new Point(95, 65);
        formatCombo.Size = new Size(485, 28);

        okButton.Text = "OK";
        okButton.DialogResult = DialogResult.OK;
        okButton.Location = new Point(410, 125);
        okButton.Size = new Size(80, 28);

        cancelButton.Text = "Cancel";
        cancelButton.DialogResult = DialogResult.Cancel;
        cancelButton.Location = new Point(500, 125);
        cancelButton.Size = new Size(80, 28);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        Controls.Add(deviceLabel);
        Controls.Add(deviceCombo);
        Controls.Add(formatLabel);
        Controls.Add(formatCombo);
        Controls.Add(okButton);
        Controls.Add(cancelButton);

        LoadDevices(currentDeviceName, currentFormat);
    }

    public string? SelectedDeviceName => deviceCombo.SelectedItem as string;

    public CaptureFormatOption? SelectedFormat => formatCombo.SelectedItem as CaptureFormatOption;

    private void LoadDevices(string? currentDeviceName, CaptureFormatOption? currentFormat)
    {
        loading = true;
        try
        {
            deviceCombo.Items.Clear();
            foreach (string deviceName in DirectShowPreviewGraph.ListVideoCaptureDeviceNames())
            {
                deviceCombo.Items.Add(deviceName);
            }

            if (deviceCombo.Items.Count == 0)
            {
                okButton.Enabled = false;
                return;
            }

            int selectedIndex = 0;
            if (!string.IsNullOrWhiteSpace(currentDeviceName))
            {
                for (int i = 0; i < deviceCombo.Items.Count; i++)
                {
                    if (string.Equals(deviceCombo.Items[i] as string, currentDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIndex = i;
                        break;
                    }
                }
            }

            deviceCombo.SelectedIndex = selectedIndex;
        }
        finally
        {
            loading = false;
        }

        LoadFormats(currentFormat);
    }

    private void LoadFormats(CaptureFormatOption? currentFormat)
    {
        formatCombo.Items.Clear();
        formatCombo.Items.Add(CaptureFormatOption.DeviceDefault);

        string? selectedDevice = SelectedDeviceName;
        if (!string.IsNullOrWhiteSpace(selectedDevice))
        {
            try
            {
                foreach (CaptureFormatOption format in DirectShowPreviewGraph.ListVideoCaptureFormats(selectedDevice))
                {
                    formatCombo.Items.Add(format);
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Failed to load video formats: {ex}");
            }
        }

        int selectedIndex = 0;
        if (currentFormat is not null && !currentFormat.IsDeviceDefault)
        {
            for (int i = 1; i < formatCombo.Items.Count; i++)
            {
                if (formatCombo.Items[i] is CaptureFormatOption item && item.Key == currentFormat.Key)
                {
                    selectedIndex = i;
                    break;
                }
            }
        }

        formatCombo.SelectedIndex = selectedIndex;
    }
}

internal sealed record CaptureFormatOption(
    string Key,
    string DisplayName,
    int Width,
    int Height,
    double FramesPerSecond,
    string Subtype)
{
    public static CaptureFormatOption DeviceDefault { get; } = new(
        "default",
        "Device default",
        0,
        0,
        0,
        string.Empty);

    public bool IsDeviceDefault => Key == DeviceDefault.Key;

    public Size Size => Width > 0 && Height > 0 ? new Size(Width, Height) : Size.Empty;

    public override string ToString() => DisplayName;
}

internal sealed class DirectShowPreviewGraph : IDisposable
{
    private const int OaTrue = -1;
    private const int OaFalse = 0;
    private const int WsChild = 0x40000000;
    private const int WsClipSiblings = 0x04000000;
    private const int HrSuccess = 0;
    private const int HrFalse = 1;
    private const uint ClsctxInprocServer = 0x1;

    private IGraphBuilder? graphBuilder;
    private ICaptureGraphBuilder2? captureBuilder;
    private IBaseFilter? sourceFilter;
    private IBaseFilter? audioSourceFilter;
    private IBaseFilter? sampleGrabberFilter;
    private IBaseFilter? rendererFilter;
    private ISampleGrabber? sampleGrabber;
    private IMediaControl? mediaControl;
    private IVideoWindow? videoWindow;
    private IBasicAudio? basicAudio;
    private IBasicVideo? basicVideo;
    private VideoSampleFormat? sampleGrabberFormat;

    private DirectShowPreviewGraph(string deviceName)
    {
        DeviceName = deviceName;
    }

    public string DeviceName { get; private set; }

    public string FormatName { get; private set; } = CaptureFormatOption.DeviceDefault.DisplayName;

    public CaptureFormatOption? AppliedFormat { get; private set; }

    public Size CaptureSize { get; private set; }

    public Rectangle VideoBounds { get; private set; } = Rectangle.Empty;

    public static IReadOnlyList<string> ListVideoCaptureDeviceNames()
    {
        Application.OleRequired();
        return VideoCaptureDevices.ListNames();
    }

    public static IReadOnlyList<CaptureFormatOption> ListVideoCaptureFormats(string deviceSelector)
    {
        Application.OleRequired();

        IGraphBuilder? temporaryGraph = null;
        ICaptureGraphBuilder2? temporaryCaptureBuilder = null;
        IBaseFilter? temporarySourceFilter = null;

        try
        {
            temporaryGraph = CreateComObject<IGraphBuilder>(DirectShowGuids.FilterGraph);
            temporaryCaptureBuilder = CreateComObject<ICaptureGraphBuilder2>(DirectShowGuids.CaptureGraphBuilder2);
            CheckHr(temporaryCaptureBuilder.SetFiltergraph(temporaryGraph), "Failed to initialize format enumeration graph.");

            temporarySourceFilter = VideoCaptureDevices.Bind(deviceSelector, out string deviceName);
            var filterGraph = (IFilterGraph)temporaryGraph;
            CheckHr(filterGraph.AddFilter(temporarySourceFilter, deviceName), "Failed to add device for format enumeration.");

            using ComReleaser<IAMStreamConfig> streamConfig = FindVideoStreamConfig(
                temporaryCaptureBuilder,
                temporarySourceFilter);
            return EnumerateVideoFormats(streamConfig.Value);
        }
        finally
        {
            ReleaseComObject(temporarySourceFilter);
            ReleaseComObject(temporaryCaptureBuilder);
            ReleaseComObject(temporaryGraph);
        }
    }

    public static DirectShowPreviewGraph Start(
        IntPtr owner,
        Size size,
        string? deviceSelector,
        CaptureFormatOption? format)
    {
        Application.OleRequired();

        var preview = new DirectShowPreviewGraph(deviceSelector ?? "Video Capture Device");
        try
        {
            preview.Build(owner, size, deviceSelector, format);
            return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    public void Resize(Size size)
    {
        if (videoWindow is null)
        {
            return;
        }

        VideoBounds = CalculateVideoBounds(size, CaptureSize);
        _ = videoWindow.SetWindowPosition(VideoBounds.X, VideoBounds.Y, VideoBounds.Width, VideoBounds.Height);
    }

    public void Dispose()
    {
        try
        {
            _ = mediaControl?.Stop();
            if (videoWindow is not null)
            {
                _ = videoWindow.put_Visible(OaFalse);
                _ = videoWindow.put_Owner(IntPtr.Zero);
            }
        }
        finally
        {
            // These interfaces are aliases of graphBuilder's COM identity.
            // Final-releasing any alias disconnects every RCW for the graph.
            videoWindow = null;
            basicAudio = null;
            basicVideo = null;
            mediaControl = null;
            sampleGrabber = null;

            ReleaseComObject(rendererFilter);
            ReleaseComObject(sampleGrabberFilter);
            ReleaseComObject(audioSourceFilter);
            ReleaseComObject(sourceFilter);
            ReleaseComObject(captureBuilder);
            ReleaseComObject(graphBuilder);

            rendererFilter = null;
            sampleGrabberFilter = null;
            sampleGrabberFormat = null;
            audioSourceFilter = null;
            sourceFilter = null;
            captureBuilder = null;
            graphBuilder = null;
        }
    }

    private void Build(IntPtr owner, Size size, string? deviceSelector, CaptureFormatOption? format)
    {
        DiagnosticLog.Write("Creating FilterGraph.");
        graphBuilder = CreateComObject<IGraphBuilder>(DirectShowGuids.FilterGraph);
        DiagnosticLog.Write("Creating CaptureGraphBuilder2.");
        captureBuilder = CreateComObject<ICaptureGraphBuilder2>(DirectShowGuids.CaptureGraphBuilder2);

        CheckHr(captureBuilder.SetFiltergraph(graphBuilder), "Failed to initialize the DirectShow graph.");

        DiagnosticLog.Write("Binding video capture device.");
        sourceFilter = VideoCaptureDevices.Bind(deviceSelector, out string deviceName);
        DeviceName = deviceName;
        DiagnosticLog.Write($"Selected device: {deviceName}");

        var filterGraph = (IFilterGraph)graphBuilder;
        CheckHr(filterGraph.AddFilter(sourceFilter, deviceName), "Failed to add the capture device to the graph.");

        if (format is not null && !format.IsDeviceDefault)
        {
            if (ApplyVideoFormat(format))
            {
                AppliedFormat = format;
                CaptureSize = format.Size;
                FormatName = format.DisplayName;
            }
        }
        else if (IsObsVirtualCamera(deviceName))
        {
            CaptureFormatOption? obsFormat = TryApplyObsVirtualCameraFormat();
            if (obsFormat is not null)
            {
                CaptureSize = obsFormat.Size;
                FormatName = obsFormat.DisplayName;
            }
        }

        DiagnosticLog.Write("Creating VideoRenderer.");
        rendererFilter = CreateComObject<IBaseFilter>(DirectShowGuids.VideoRenderer);
        CheckHr(filterGraph.AddFilter(rendererFilter, "Video Renderer"), "Failed to add the video renderer.");

        if (CanUseFrameGrabber(format))
        {
            TryCreateFrameGrabber(filterGraph);
        }
        else
        {
            DiagnosticLog.Write("Skipping frame grabber for this device or video format.");
        }

        int hr = RenderVideoStream(sampleGrabberFilter);
        if (hr < 0 && sampleGrabberFilter is not null)
        {
            DiagnosticLog.Write($"Video stream render with frame grabber failed: 0x{hr:X8}. Retrying without frame grabber.");
            hr = RenderVideoStreamWithoutFrameGrabber(filterGraph);
        }

        CheckHr(hr, "Failed to render the video capture stream.");
        sampleGrabberFormat = TryReadFrameGrabberFormat();
        if (sampleGrabberFilter is not null && sampleGrabberFormat is null)
        {
            DiagnosticLog.Write(
                "Frame grabber was not connected. Retrying the video stream without it.");
            hr = RenderVideoStreamWithoutFrameGrabber(filterGraph);
            CheckHr(hr, "Failed to render the video capture stream without the frame grabber.");
        }

        if (CaptureSize.IsEmpty)
        {
            CaptureSize = sampleGrabberFormat?.Size ?? Size.Empty;
            if (CaptureSize.IsEmpty)
            {
                CaptureFormatOption? currentVideoFormat = GetCurrentVideoFormat();
                CaptureSize = currentVideoFormat?.Size ?? Size.Empty;
                FormatName = currentVideoFormat?.DisplayName ?? CaptureFormatOption.DeviceDefault.DisplayName;
            }
        }

        RenderAudioStream();

        DiagnosticLog.Write("Attaching video window.");
        mediaControl = (IMediaControl)graphBuilder;
        videoWindow = (IVideoWindow)graphBuilder;
        basicAudio = graphBuilder as IBasicAudio;
        basicVideo = graphBuilder as IBasicVideo;

        CheckHr(videoWindow.put_Owner(owner), "Failed to attach the video output window.");
        CheckHr(videoWindow.put_WindowStyle(WsChild | WsClipSiblings), "Failed to configure the video output window.");
        _ = videoWindow.put_MessageDrain(owner);
        Resize(size);
        CheckHr(videoWindow.put_Visible(OaTrue), "Failed to show the video output window.");

        DiagnosticLog.Write("Running graph.");
        CheckHr(mediaControl.Run(), "Failed to start the video capture device.");
    }

    private static bool IsObsVirtualCamera(string deviceName) =>
        deviceName.Contains("OBS Virtual Camera", StringComparison.OrdinalIgnoreCase);

    private CaptureFormatOption? TryApplyObsVirtualCameraFormat()
    {
        try
        {
            using ComReleaser<IAMStreamConfig> streamConfig =
                FindVideoStreamConfig(captureBuilder!, sourceFilter!);
            int hr = streamConfig.Value.GetFormat(out IntPtr mediaTypePointer);
            if (hr < 0 || mediaTypePointer == IntPtr.Zero)
            {
                DiagnosticLog.Write($"Failed to read OBS virtual camera format: 0x{hr:X8}");
                return null;
            }

            try
            {
                AMMediaType mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePointer);
                if (mediaType.FormatType != DirectShowGuids.FormatVideoInfo ||
                    mediaType.FormatPointer == IntPtr.Zero)
                {
                    DiagnosticLog.Write(
                        "OBS virtual camera has no initialized media type. " +
                        "Using a 1920x1080 60fps YUY2 fallback.");
                    ReleaseMediaType(mediaTypePointer);
                    mediaTypePointer = IntPtr.Zero;
                    mediaTypePointer = CreateYuy2MediaType(1920, 1080, 10_000_000L / 60);
                    mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePointer);
                }

                VideoInfoHeader videoInfo =
                    Marshal.PtrToStructure<VideoInfoHeader>(mediaType.FormatPointer);
                int width = Math.Abs(videoInfo.BitmapInfoHeader.Width);
                int height = Math.Abs(videoInfo.BitmapInfoHeader.Height);
                if (width <= 0 || height <= 0)
                {
                    DiagnosticLog.Write("OBS virtual camera returned an invalid video size.");
                    return null;
                }

                int imageSize = checked(width * height * 2);
                videoInfo.BitmapInfoHeader.Planes = 1;
                videoInfo.BitmapInfoHeader.BitCount = 16;
                videoInfo.BitmapInfoHeader.Compression = FourCc("YUY2");
                videoInfo.BitmapInfoHeader.SizeImage = imageSize;
                videoInfo.BitRate = videoInfo.AverageTimePerFrame > 0
                    ? checked((int)Math.Min(
                        int.MaxValue,
                        imageSize * 8L * 10_000_000L / videoInfo.AverageTimePerFrame))
                    : 0;

                mediaType.SubType = DirectShowGuids.MediaSubtypeYuy2;
                mediaType.FixedSizeSamples = true;
                mediaType.TemporalCompression = false;
                mediaType.SampleSize = imageSize;
                Marshal.StructureToPtr(videoInfo, mediaType.FormatPointer, false);
                Marshal.StructureToPtr(mediaType, mediaTypePointer, false);

                CheckHr(
                    streamConfig.Value.SetFormat(mediaTypePointer),
                    "Failed to select the OBS virtual camera YUY2 format.");

                CaptureFormatOption? applied = TryCreateFormatOption(-1, mediaTypePointer);
                DiagnosticLog.Write(
                    $"OBS virtual camera format selected: {applied?.DisplayName ?? "YUY2"}");
                return applied;
            }
            finally
            {
                ReleaseMediaType(mediaTypePointer);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to select an OBS-compatible video format: {ex}");
            return null;
        }
    }

    private static IntPtr CreateYuy2MediaType(int width, int height, long averageTimePerFrame)
    {
        int imageSize = checked(width * height * 2);
        var videoInfo = new VideoInfoHeader
        {
            Source = new NativeRect { Right = width, Bottom = height },
            Target = new NativeRect { Right = width, Bottom = height },
            BitRate = averageTimePerFrame > 0
                ? checked((int)Math.Min(
                    int.MaxValue,
                    imageSize * 8L * 10_000_000L / averageTimePerFrame))
                : 0,
            AverageTimePerFrame = averageTimePerFrame,
            BitmapInfoHeader = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = height,
                Planes = 1,
                BitCount = 16,
                Compression = FourCc("YUY2"),
                SizeImage = imageSize,
            },
        };

        IntPtr formatPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<VideoInfoHeader>());
        IntPtr mediaTypePointer = IntPtr.Zero;
        bool ownershipTransferred = false;
        try
        {
            Marshal.StructureToPtr(videoInfo, formatPointer, false);
            var mediaType = new AMMediaType
            {
                MajorType = DirectShowGuids.MediaTypeVideo,
                SubType = DirectShowGuids.MediaSubtypeYuy2,
                FixedSizeSamples = true,
                TemporalCompression = false,
                SampleSize = imageSize,
                FormatType = DirectShowGuids.FormatVideoInfo,
                FormatSize = Marshal.SizeOf<VideoInfoHeader>(),
                FormatPointer = formatPointer,
            };

            mediaTypePointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
            Marshal.StructureToPtr(mediaType, mediaTypePointer, false);
            ownershipTransferred = true;
            return mediaTypePointer;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                if (formatPointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(formatPointer);
                }

                if (mediaTypePointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(mediaTypePointer);
                }
            }
        }
    }

    private bool CanUseFrameGrabber(CaptureFormatOption? format)
    {
        if (format?.Subtype is "P010" or "NV12")
        {
            return false;
        }

        try
        {
            using ComReleaser<IAMStreamConfig> streamConfig =
                FindVideoStreamConfig(captureBuilder!, sourceFilter!);
            int hr = streamConfig.Value.GetNumberOfCapabilities(out int count, out int capabilitySize);
            return hr >= 0 && count > 0 && capabilitySize > 0;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Frame grabber compatibility check failed: {ex.Message}");
            return false;
        }
    }

    private void TryCreateFrameGrabber(IFilterGraph filterGraph)
    {
        try
        {
            DiagnosticLog.Write("Creating SampleGrabber.");
            sampleGrabberFilter = CreateComObject<IBaseFilter>(DirectShowGuids.SampleGrabber);
            sampleGrabber = (ISampleGrabber)sampleGrabberFilter;

            var mediaType = new AMMediaType
            {
                MajorType = DirectShowGuids.MediaTypeVideo,
                SubType = DirectShowGuids.MediaSubtypeRgb24,
                FormatType = DirectShowGuids.FormatVideoInfo,
            };

            CheckHr(sampleGrabber.SetMediaType(ref mediaType), "Failed to configure frame grabber media type.");
            CheckHr(sampleGrabber.SetBufferSamples(true), "Failed to enable frame grabber buffering.");
            CheckHr(sampleGrabber.SetOneShot(false), "Failed to configure continuous frame grabbing.");
            CheckHr(filterGraph.AddFilter(sampleGrabberFilter, "Frame Grabber"), "Failed to add frame grabber.");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Frame grabber is unavailable: {ex}");
            RemoveFrameGrabber(filterGraph);
        }
    }

    private int RenderVideoStream(IBaseFilter? intermediateFilter)
    {
        int hr = RenderStream(
            DirectShowGuids.PinCategoryPreview,
            DirectShowGuids.MediaTypeVideo,
            sourceFilter!,
            intermediateFilter,
            rendererFilter);
        DiagnosticLog.Write($"Video preview-pin render result: 0x{hr:X8}");
        if (hr >= 0)
        {
            return hr;
        }

        hr = RenderStream(
            DirectShowGuids.PinCategoryCapture,
            DirectShowGuids.MediaTypeVideo,
            sourceFilter!,
            intermediateFilter,
            rendererFilter);
        DiagnosticLog.Write($"Video capture-pin render result: 0x{hr:X8}");
        if (hr >= 0)
        {
            return hr;
        }

        // Virtual cameras do not always expose PIN_CATEGORY_PREVIEW or
        // PIN_CATEGORY_CAPTURE. A null category lets DirectShow use the
        // first compatible video output pin.
        hr = RenderStream(
            null,
            null,
            sourceFilter!,
            intermediateFilter,
            rendererFilter);
        DiagnosticLog.Write($"Video uncategorized-pin render result: 0x{hr:X8}");
        return hr;
    }

    private void RemoveFrameGrabber(IFilterGraph filterGraph)
    {
        sampleGrabberFormat = null;
        sampleGrabber = null;

        IBaseFilter? filterToRemove = sampleGrabberFilter;
        sampleGrabberFilter = null;
        if (filterToRemove is not null)
        {
            int removeHr = filterGraph.RemoveFilter(filterToRemove);
            if (removeHr < 0)
            {
                DiagnosticLog.Write($"Failed to remove frame grabber after render failure: 0x{removeHr:X8}");
            }

            // sampleGrabber and sampleGrabberFilter are two interfaces on the
            // same COM object. Release the owning filter RCW only once.
            ReleaseComObject(filterToRemove);
        }
    }

    private int RenderVideoStreamWithoutFrameGrabber(IFilterGraph filterGraph)
    {
        RemoveFrameGrabber(filterGraph);
        return RenderVideoStream(null);
    }

    private VideoSampleFormat? TryReadFrameGrabberFormat()
    {
        if (sampleGrabber is null)
        {
            return null;
        }

        IntPtr mediaTypePointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        try
        {
            Marshal.StructureToPtr(default(AMMediaType), mediaTypePointer, false);
            int hr = sampleGrabber.GetConnectedMediaType(mediaTypePointer);
            if (hr < 0)
            {
                DiagnosticLog.Write($"Failed to read frame grabber media type: 0x{hr:X8}");
                return null;
            }

            AMMediaType mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePointer);
            return VideoSampleFormat.TryCreate(mediaType);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to parse frame grabber media type: {ex}");
            return null;
        }
        finally
        {
            ReleaseMediaType(mediaTypePointer);
        }
    }

    public void SetVolumePercent(int percent)
    {
        int clampedPercent = Math.Clamp(percent, 0, 150);
        if (basicAudio is null)
        {
            return;
        }

        int directShowVolume = ConvertToDirectShowVolume(clampedPercent);
        int hr = basicAudio.put_Volume(directShowVolume);
        if (hr < 0 && clampedPercent > 100)
        {
            hr = basicAudio.put_Volume(0);
        }

        if (hr < 0)
        {
            DiagnosticLog.Write($"Failed to set volume {clampedPercent}%: 0x{hr:X8}");
        }
    }

    public Bitmap CaptureCurrentFrame()
    {
        try
        {
            return CaptureCurrentFrameFromSampleGrabber();
        }
        catch (Exception ex) when (basicVideo is not null)
        {
            DiagnosticLog.Write($"Frame grabber capture failed. Falling back to video renderer capture: {ex}");
            return CaptureCurrentFrameFromRenderer();
        }
    }

    private Bitmap CaptureCurrentFrameFromSampleGrabber()
    {
        if (sampleGrabber is null || sampleGrabberFormat is null)
        {
            throw new InvalidOperationException("The frame grabber is not available.");
        }

        int bufferSize = 0;
        int hr = sampleGrabber.GetCurrentBuffer(ref bufferSize, IntPtr.Zero);
        if (bufferSize <= 0)
        {
            CheckHr(hr, "Failed to query the current frame buffer size.");
        }

        if (bufferSize <= 0)
        {
            throw new InvalidOperationException("The frame grabber returned an empty frame.");
        }

        IntPtr buffer = Marshal.AllocCoTaskMem(bufferSize);
        try
        {
            hr = sampleGrabber.GetCurrentBuffer(ref bufferSize, buffer);
            CheckHr(hr, "Failed to copy the current frame buffer.");
            return CreateBitmapFromSampleBuffer(buffer, bufferSize, sampleGrabberFormat);
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    private static Bitmap CreateBitmapFromSampleBuffer(IntPtr buffer, int bufferSize, VideoSampleFormat format)
    {
        int expectedSize = format.Stride * format.Height;
        if (bufferSize < expectedSize)
        {
            throw new InvalidOperationException("The captured frame buffer is smaller than the connected video format.");
        }

        System.Drawing.Imaging.PixelFormat pixelFormat = format.BitCount == 32
            ? System.Drawing.Imaging.PixelFormat.Format32bppRgb
            : System.Drawing.Imaging.PixelFormat.Format24bppRgb;

        var bitmap = new Bitmap(format.Width, format.Height, pixelFormat);
        System.Drawing.Imaging.BitmapData bitmapData = bitmap.LockBits(
            new Rectangle(0, 0, format.Width, format.Height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly,
            pixelFormat);

        try
        {
            int rowBytes = format.Width * (format.BitCount / 8);
            byte[] row = new byte[rowBytes];

            for (int y = 0; y < format.Height; y++)
            {
                int sourceY = format.IsBottomUp ? format.Height - 1 - y : y;
                IntPtr sourceRow = IntPtr.Add(buffer, sourceY * format.Stride);
                IntPtr targetRow = IntPtr.Add(bitmapData.Scan0, y * bitmapData.Stride);

                Marshal.Copy(sourceRow, row, 0, rowBytes);
                Marshal.Copy(row, 0, targetRow, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }

        return bitmap;
    }

    private Bitmap CaptureCurrentFrameFromRenderer()
    {
        if (basicVideo is null)
        {
            throw new InvalidOperationException("The video renderer does not expose frame capture.");
        }

        int bufferSize = 0;
        int hr = basicVideo.GetCurrentImage(ref bufferSize, IntPtr.Zero);
        if (bufferSize <= 0)
        {
            CheckHr(hr, "Failed to query the current video frame size.");
        }

        if (bufferSize <= 0)
        {
            throw new InvalidOperationException("The video renderer returned an empty frame.");
        }

        IntPtr buffer = Marshal.AllocCoTaskMem(bufferSize);
        try
        {
            hr = basicVideo.GetCurrentImage(ref bufferSize, buffer);
            CheckHr(hr, "Failed to capture the current video frame.");
            return CreateBitmapFromDib(buffer, bufferSize);
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    private static Bitmap CreateBitmapFromDib(IntPtr dibPointer, int dibSize)
    {
        int pixelOffset = CalculateDibPixelOffset(dibPointer, dibSize);
        byte[] dibBytes = new byte[dibSize];
        Marshal.Copy(dibPointer, dibBytes, 0, dibSize);

        using var stream = new MemoryStream(14 + dibSize);
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write((byte)'B');
            writer.Write((byte)'M');
            writer.Write(14 + dibSize);
            writer.Write((short)0);
            writer.Write((short)0);
            writer.Write(14 + pixelOffset);
            writer.Write(dibBytes);
        }

        stream.Position = 0;
        using var bitmap = new Bitmap(stream);
        return new Bitmap(bitmap);
    }

    private static int CalculateDibPixelOffset(IntPtr dibPointer, int dibSize)
    {
        if (dibSize < Marshal.SizeOf<BitmapInfoHeader>())
        {
            throw new InvalidOperationException("The captured frame is not a valid DIB image.");
        }

        int headerSize = Marshal.ReadInt32(dibPointer);
        if (headerSize <= 0 || headerSize > dibSize)
        {
            throw new InvalidOperationException("The captured frame has an invalid bitmap header.");
        }

        short bitCount = Marshal.ReadInt16(dibPointer, 14);
        int compression = Marshal.ReadInt32(dibPointer, 16);
        int colorsUsed = Marshal.ReadInt32(dibPointer, 32);
        int colorTableEntries = colorsUsed > 0
            ? colorsUsed
            : bitCount is > 0 and <= 8
                ? 1 << bitCount
                : 0;

        long pixelOffset = headerSize + (colorTableEntries * 4L);
        if (compression == 3 && headerSize == Marshal.SizeOf<BitmapInfoHeader>() && bitCount is 16 or 32)
        {
            pixelOffset += 12;
        }

        if (pixelOffset <= 0 || pixelOffset > dibSize)
        {
            throw new InvalidOperationException("The captured frame has an invalid bitmap payload.");
        }

        return (int)pixelOffset;
    }

    private void RenderAudioStream()
    {
        DiagnosticLog.Write("Rendering audio capture stream from video device.");
        int hr = RenderAudioFromFilter(sourceFilter!);
        if (hr >= 0)
        {
            DiagnosticLog.Write("Audio capture stream rendered from video device.");
            return;
        }

        DiagnosticLog.Write($"Audio stream render from video device failed: 0x{hr:X8}");

        if (!VideoCaptureDevices.TryBindMatchingAudioDevice(DeviceName, out audioSourceFilter, out string? audioDeviceName))
        {
            DiagnosticLog.Write("No matching separate audio capture device was found.");
            return;
        }

        DiagnosticLog.Write($"Rendering matching separate audio device: {audioDeviceName}");
        var filterGraph = (IFilterGraph)graphBuilder!;
        hr = filterGraph.AddFilter(audioSourceFilter!, audioDeviceName!);
        if (hr < 0)
        {
            DiagnosticLog.Write($"Failed to add separate audio device: 0x{hr:X8}");
            return;
        }

        hr = RenderAudioFromFilter(audioSourceFilter!);
        if (hr >= 0)
        {
            DiagnosticLog.Write("Audio capture stream rendered from separate audio device.");
            return;
        }

        DiagnosticLog.Write($"Separate audio stream render failed: 0x{hr:X8}");
    }

    private static Rectangle CalculateVideoBounds(Size containerSize, Size sourceSize)
    {
        int containerWidth = Math.Max(1, containerSize.Width);
        int containerHeight = Math.Max(1, containerSize.Height);

        if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
        {
            return new Rectangle(0, 0, containerWidth, containerHeight);
        }

        double sourceAspect = sourceSize.Width / (double)sourceSize.Height;
        double containerAspect = containerWidth / (double)containerHeight;

        int width;
        int height;
        if (containerAspect > sourceAspect)
        {
            height = containerHeight;
            width = Math.Max(1, (int)Math.Round(height * sourceAspect));
        }
        else
        {
            width = containerWidth;
            height = Math.Max(1, (int)Math.Round(width / sourceAspect));
        }

        width = Math.Min(width, containerWidth);
        height = Math.Min(height, containerHeight);

        int x = (containerWidth - width) / 2;
        int y = (containerHeight - height) / 2;
        return new Rectangle(x, y, width, height);
    }

    private int RenderAudioFromFilter(IBaseFilter filter)
    {
        int hr = RenderStream(
            DirectShowGuids.PinCategoryCapture,
            DirectShowGuids.MediaTypeAudio,
            filter,
            null,
            null);
        if (hr >= 0)
        {
            return hr;
        }

        hr = RenderStream(
            DirectShowGuids.PinCategoryPreview,
            DirectShowGuids.MediaTypeAudio,
            filter,
            null,
            null);
        if (hr >= 0)
        {
            return hr;
        }

        return RenderStream(
            null,
            DirectShowGuids.MediaTypeAudio,
            filter,
            null,
            null);
    }

    private int RenderStream(
        Guid? category,
        Guid? mediaType,
        object source,
        IBaseFilter? compressor,
        IBaseFilter? renderer)
    {
        IntPtr categoryPointer = IntPtr.Zero;
        IntPtr mediaTypePointer = IntPtr.Zero;
        try
        {
            if (category.HasValue)
            {
                categoryPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<Guid>());
                Marshal.StructureToPtr(category.Value, categoryPointer, false);
            }

            if (mediaType.HasValue)
            {
                mediaTypePointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<Guid>());
                Marshal.StructureToPtr(mediaType.Value, mediaTypePointer, false);
            }

            return captureBuilder!.RenderStream(
                categoryPointer,
                mediaTypePointer,
                source,
                compressor,
                renderer);
        }
        finally
        {
            if (categoryPointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(categoryPointer);
            }

            if (mediaTypePointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(mediaTypePointer);
            }
        }
    }

    private bool ApplyVideoFormat(CaptureFormatOption format)
    {
        try
        {
            using ComReleaser<IAMStreamConfig> streamConfig = FindVideoStreamConfig(captureBuilder!, sourceFilter!);
            int hr = streamConfig.Value.GetNumberOfCapabilities(out int count, out int capabilitySize);
            if (hr < 0 || count <= 0 || capabilitySize <= 0)
            {
                DiagnosticLog.Write($"Failed to read video format capability count: 0x{hr:X8}");
                return false;
            }

            IntPtr capabilities = Marshal.AllocCoTaskMem(capabilitySize);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    hr = streamConfig.Value.GetStreamCaps(i, out IntPtr mediaTypePointer, capabilities);
                    if (hr < 0 || mediaTypePointer == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        CaptureFormatOption? candidate = TryCreateFormatOption(i, mediaTypePointer);
                        if (candidate?.Key != format.Key)
                        {
                            continue;
                        }

                        CheckHr(streamConfig.Value.SetFormat(mediaTypePointer), $"Failed to set video format {format.DisplayName}.");
                        DiagnosticLog.Write($"Video format applied: {format.DisplayName}");
                        return true;
                    }
                    finally
                    {
                        ReleaseMediaType(mediaTypePointer);
                    }
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(capabilities);
            }

            DiagnosticLog.Write($"Selected video format was not found: {format.DisplayName}");
            return false;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to apply video format: {ex}");
            return false;
        }
    }

    private CaptureFormatOption? GetCurrentVideoFormat()
    {
        try
        {
            using ComReleaser<IAMStreamConfig> streamConfig = FindVideoStreamConfig(captureBuilder!, sourceFilter!);
            int hr = streamConfig.Value.GetFormat(out IntPtr mediaTypePointer);
            if (hr < 0 || mediaTypePointer == IntPtr.Zero)
            {
                DiagnosticLog.Write($"Failed to read current video format: 0x{hr:X8}");
                return null;
            }

            try
            {
                return TryCreateFormatOption(-1, mediaTypePointer);
            }
            finally
            {
                ReleaseMediaType(mediaTypePointer);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to read current video size: {ex}");
            return null;
        }
    }

    private static ComReleaser<IAMStreamConfig> FindVideoStreamConfig(
        ICaptureGraphBuilder2 builder,
        IBaseFilter source)
    {
        Guid interfaceId = typeof(IAMStreamConfig).GUID;
        int hr = FindInterface(
            builder,
            DirectShowGuids.PinCategoryCapture,
            DirectShowGuids.MediaTypeVideo,
            source,
            ref interfaceId,
            out IntPtr streamConfigPointer);

        if (hr < 0 || streamConfigPointer == IntPtr.Zero)
        {
            hr = FindInterface(
                builder,
                DirectShowGuids.PinCategoryPreview,
                DirectShowGuids.MediaTypeVideo,
                source,
                ref interfaceId,
                out streamConfigPointer);
        }

        if (hr < 0 || streamConfigPointer == IntPtr.Zero)
        {
            hr = FindInterface(
                builder,
                null,
                DirectShowGuids.MediaTypeVideo,
                source,
                ref interfaceId,
                out streamConfigPointer);
        }

        CheckHr(hr, "Failed to find video stream configuration.");

        try
        {
            return new ComReleaser<IAMStreamConfig>((IAMStreamConfig)Marshal.GetObjectForIUnknown(streamConfigPointer));
        }
        finally
        {
            Marshal.Release(streamConfigPointer);
        }
    }

    private static int FindInterface(
        ICaptureGraphBuilder2 builder,
        Guid? category,
        Guid mediaType,
        IBaseFilter source,
        ref Guid interfaceId,
        out IntPtr value)
    {
        IntPtr categoryPointer = IntPtr.Zero;
        IntPtr mediaTypePointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<Guid>());
        try
        {
            if (category.HasValue)
            {
                categoryPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<Guid>());
                Marshal.StructureToPtr(category.Value, categoryPointer, false);
            }

            Marshal.StructureToPtr(mediaType, mediaTypePointer, false);
            return builder.FindInterface(
                categoryPointer,
                mediaTypePointer,
                source,
                ref interfaceId,
                out value);
        }
        finally
        {
            if (categoryPointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(categoryPointer);
            }

            Marshal.FreeCoTaskMem(mediaTypePointer);
        }
    }

    private static IReadOnlyList<CaptureFormatOption> EnumerateVideoFormats(IAMStreamConfig streamConfig)
    {
        int hr = streamConfig.GetNumberOfCapabilities(out int count, out int capabilitySize);
        CheckHr(hr, "Failed to get video format capability count.");

        var formats = new List<CaptureFormatOption>();
        var seen = new HashSet<string>();
        IntPtr capabilities = Marshal.AllocCoTaskMem(capabilitySize);

        try
        {
            for (int i = 0; i < count; i++)
            {
                hr = streamConfig.GetStreamCaps(i, out IntPtr mediaTypePointer, capabilities);
                if (hr < 0 || mediaTypePointer == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    CaptureFormatOption? format = TryCreateFormatOption(i, mediaTypePointer);
                    if (format is not null && seen.Add(format.Key))
                    {
                        formats.Add(format);
                    }
                }
                finally
                {
                    ReleaseMediaType(mediaTypePointer);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(capabilities);
        }

        return formats
            .Where(format => format.Subtype is not ("P010" or "NV12"))
            .OrderBy(format => format.Width)
            .ThenBy(format => format.Height)
            .ThenBy(format => format.Subtype)
            .ThenBy(format => format.FramesPerSecond)
            .ToArray();
    }

    private static CaptureFormatOption? TryCreateFormatOption(int index, IntPtr mediaTypePointer)
    {
        AMMediaType mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePointer);
        if (mediaType.FormatPointer == IntPtr.Zero)
        {
            return null;
        }

        BitmapInfoHeader bitmapHeader;
        long averageTimePerFrame;
        if (mediaType.FormatType == DirectShowGuids.FormatVideoInfo)
        {
            VideoInfoHeader videoInfo = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.FormatPointer);
            bitmapHeader = videoInfo.BitmapInfoHeader;
            averageTimePerFrame = videoInfo.AverageTimePerFrame;
        }
        else if (mediaType.FormatType == DirectShowGuids.FormatVideoInfo2)
        {
            VideoInfoHeader2 videoInfo = Marshal.PtrToStructure<VideoInfoHeader2>(mediaType.FormatPointer);
            bitmapHeader = videoInfo.BitmapInfoHeader;
            averageTimePerFrame = videoInfo.AverageTimePerFrame;
        }
        else
        {
            return null;
        }

        int width = Math.Abs(bitmapHeader.Width);
        int height = Math.Abs(bitmapHeader.Height);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        double fps = averageTimePerFrame > 0 ? 10000000.0 / averageTimePerFrame : 0;
        string subtype = GetVideoSubtypeName(mediaType.SubType, bitmapHeader.Compression);
        string fpsText = fps > 0 ? fps.ToString("0.###") : "unknown";
        string key = $"{subtype}:{width}:{height}:{averageTimePerFrame}:{mediaType.SubType}";
        string displayName = $"{subtype} {width}x{height} {fpsText}";

        return new CaptureFormatOption(key, displayName, width, height, fps, subtype);
    }

    private static string GetVideoSubtypeName(Guid subtype, int compression)
    {
        if (DirectShowGuids.VideoSubtypeNames.TryGetValue(subtype, out string? name))
        {
            return name;
        }

        string fourCc = FourCcToString(compression);
        return !string.IsNullOrWhiteSpace(fourCc) ? fourCc : subtype.ToString();
    }

    private static string FourCcToString(int compression)
    {
        char c1 = (char)(compression & 0xFF);
        char c2 = (char)((compression >> 8) & 0xFF);
        char c3 = (char)((compression >> 16) & 0xFF);
        char c4 = (char)((compression >> 24) & 0xFF);

        char[] chars = [c1, c2, c3, c4];
        return chars.All(static c => c >= 32 && c <= 126) ? new string(chars) : string.Empty;
    }

    private static int FourCc(string value)
    {
        if (value.Length != 4)
        {
            throw new ArgumentException("A FourCC value must contain exactly four characters.", nameof(value));
        }

        return value[0] |
            (value[1] << 8) |
            (value[2] << 16) |
            (value[3] << 24);
    }

    private static void ReleaseMediaType(IntPtr mediaTypePointer)
    {
        if (mediaTypePointer == IntPtr.Zero)
        {
            return;
        }

        AMMediaType mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePointer);
        if (mediaType.FormatSize != 0 && mediaType.FormatPointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(mediaType.FormatPointer);
        }

        if (mediaType.UnknownPointer != IntPtr.Zero)
        {
            Marshal.Release(mediaType.UnknownPointer);
        }

        Marshal.FreeCoTaskMem(mediaTypePointer);
    }

    private static int ConvertToDirectShowVolume(int percent)
    {
        if (percent <= 0)
        {
            return -10000;
        }

        double linear = percent / 100.0;
        double decibels = 20.0 * Math.Log10(linear);
        int hundredthsOfDb = (int)Math.Round(decibels * 100.0);
        return Math.Clamp(hundredthsOfDb, -10000, 1000);
    }

    private static T CreateComObject<T>(Guid classId)
    {
        Guid interfaceId = typeof(T).GUID;
        int hr = CoCreateInstance(ref classId, IntPtr.Zero, ClsctxInprocServer, ref interfaceId, out IntPtr instance);
        CheckHr(hr, $"Failed to create COM object {classId}.");

        try
        {
            return (T)Marshal.GetObjectForIUnknown(instance);
        }
        finally
        {
            Marshal.Release(instance);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int CoCreateInstance(
        ref Guid classId,
        IntPtr outer,
        uint context,
        ref Guid interfaceId,
        out IntPtr instance);

    private static void CheckHr(int hr, string message)
    {
        if (hr >= 0)
        {
            return;
        }

        Exception exception = Marshal.GetExceptionForHR(hr) ?? new COMException(message, hr);
        throw new InvalidOperationException($"{message}{Environment.NewLine}{exception.Message}", exception);
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Ignoring COM release failure: {ex}");
        }
    }

    private static class VideoCaptureDevices
    {
        public static IReadOnlyList<string> ListNames()
        {
            ICreateDevEnum? createDevEnum = null;
            INativeEnumMoniker? enumMoniker = null;
            var monikers = new List<INativeMoniker>();
            var names = new List<string>();

            try
            {
                createDevEnum = CreateComObject<ICreateDevEnum>(DirectShowGuids.CreateDevEnum);
                Guid category = DirectShowGuids.VideoInputDeviceCategory;
                int hr = createDevEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
                if (hr == HrFalse || enumMoniker is null)
                {
                    return names;
                }

                CheckHr(hr, "Failed to enumerate video capture devices.");

                while (enumMoniker.Next(1, out INativeMoniker current, IntPtr.Zero) == HrSuccess)
                {
                    monikers.Add(current);
                    names.Add(GetFriendlyName(current, releasePropertyBag: true) ?? $"Video Capture Device {names.Count}");
                }

                return names;
            }
            finally
            {
                foreach (INativeMoniker moniker in monikers)
                {
                    ReleaseComObject(moniker);
                }

                ReleaseComObject(enumMoniker);
                ReleaseComObject(createDevEnum);
            }
        }

        public static bool TryBindMatchingAudioDevice(
            string videoDeviceName,
            out IBaseFilter? audioFilter,
            out string? audioDeviceName)
        {
            audioFilter = null;
            audioDeviceName = null;

            ICreateDevEnum? createDevEnum = null;
            INativeEnumMoniker? enumMoniker = null;
            var monikers = new List<INativeMoniker>();

            try
            {
                createDevEnum = CreateComObject<ICreateDevEnum>(DirectShowGuids.CreateDevEnum);
                Guid category = DirectShowGuids.AudioInputDeviceCategory;
                int hr = createDevEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
                if (hr == HrFalse || enumMoniker is null)
                {
                    return false;
                }

                CheckHr(hr, "Failed to enumerate audio capture devices.");

                var candidates = new List<(int Index, string Name, int Score)>();
                while (enumMoniker.Next(1, out INativeMoniker current, IntPtr.Zero) == HrSuccess)
                {
                    int index = monikers.Count;
                    monikers.Add(current);

                    string name = GetFriendlyName(current) ?? $"Audio Capture Device {index}";
                    int score = ScoreAudioDeviceMatch(videoDeviceName, name);
                    DiagnosticLog.Write($"Audio device candidate {index}: {name}, score {score}.");
                    if (score > 0)
                    {
                        candidates.Add((index, name, score));
                    }
                }

                if (candidates.Count == 0)
                {
                    return false;
                }

                (int selectedIndex, string selectedName, _) = candidates
                    .OrderByDescending(candidate => candidate.Score)
                    .ThenBy(candidate => candidate.Index)
                    .First();

                INativeMoniker selected = monikers[selectedIndex];
                Guid baseFilterId = typeof(IBaseFilter).GUID;
                CheckHr(
                    selected.BindToObject(IntPtr.Zero, IntPtr.Zero, ref baseFilterId, out IntPtr sourcePointer),
                    $"Failed to bind {selectedName} to IBaseFilter.");

                try
                {
                    audioFilter = (IBaseFilter)Marshal.GetObjectForIUnknown(sourcePointer);
                    audioDeviceName = selectedName;
                    return true;
                }
                finally
                {
                    Marshal.Release(sourcePointer);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                DiagnosticLog.Write($"Failed to bind matching audio device: {ex}");
                return false;
            }
            finally
            {
                foreach (INativeMoniker moniker in monikers)
                {
                    ReleaseComObject(moniker);
                }

                ReleaseComObject(enumMoniker);
                ReleaseComObject(createDevEnum);
            }
        }

        private static int ScoreAudioDeviceMatch(string videoDeviceName, string audioDeviceName)
        {
            string video = videoDeviceName.ToLowerInvariant();
            string audio = audioDeviceName.ToLowerInvariant();

            if (video == audio)
            {
                return 1000;
            }

            if (video.Contains(audio, StringComparison.OrdinalIgnoreCase) ||
                audio.Contains(video, StringComparison.OrdinalIgnoreCase))
            {
                return 500;
            }

            int score = 0;
            foreach (string token in GetDistinctiveTokens(video))
            {
                if (audio.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += token.Length >= 6 ? 50 : 25;
                }
            }

            return score;
        }

        private static IEnumerable<string> GetDistinctiveTokens(string value)
        {
            string[] commonWords =
            [
                "audio",
                "broadcaster",
                "camera",
                "capture",
                "device",
                "directshow",
                "input",
                "microphone",
                "virtual",
                "video",
            ];

            foreach (string token in value.Split([' ', '-', '_', '(', ')', '[', ']', '.', ':'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length < 4 || commonWords.Contains(token))
                {
                    continue;
                }

                yield return token;
            }
        }

        public static IBaseFilter Bind(string? selector, out string deviceName)
        {
            ICreateDevEnum? createDevEnum = null;
            INativeEnumMoniker? enumMoniker = null;
            var monikers = new List<INativeMoniker>();

            try
            {
                DiagnosticLog.Write("Creating System Device Enumerator.");
                createDevEnum = CreateComObject<ICreateDevEnum>(DirectShowGuids.CreateDevEnum);
                Guid category = DirectShowGuids.VideoInputDeviceCategory;
                DiagnosticLog.Write("Calling CreateClassEnumerator.");
                int hr = createDevEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
                if (hr == HrFalse || enumMoniker is null)
                {
                    throw new InvalidOperationException("No video capture device was found.");
                }

                CheckHr(hr, "Failed to enumerate video capture devices.");

                DiagnosticLog.Write("Reading monikers.");
                while (enumMoniker.Next(1, out INativeMoniker current, IntPtr.Zero) == HrSuccess)
                {
                    DiagnosticLog.Write("Found video capture moniker.");
                    monikers.Add(current);
                }

                if (monikers.Count == 0)
                {
                    throw new InvalidOperationException("No video capture device was found.");
                }

                DiagnosticLog.Write($"Selecting from {monikers.Count} video capture device(s).");
                List<string> failures = new();
                foreach (int selectedIndex in BuildCandidateOrder(monikers, selector))
                {
                    INativeMoniker selected = monikers[selectedIndex];
                    string candidateName = GetFriendlyName(selected) ?? $"Video Capture Device {selectedIndex}";
                    DiagnosticLog.Write($"Trying device {selectedIndex}: {candidateName}.");

                    try
                    {
                        Guid baseFilterId = typeof(IBaseFilter).GUID;
                        DiagnosticLog.Write("Binding selected moniker to IBaseFilter.");
                        CheckHr(
                            selected.BindToObject(IntPtr.Zero, IntPtr.Zero, ref baseFilterId, out IntPtr sourcePointer),
                            $"Failed to bind {candidateName} to IBaseFilter.");
                        DiagnosticLog.Write("Selected moniker bound to IBaseFilter.");

                        try
                        {
                            object sourceObject = Marshal.GetObjectForIUnknown(sourcePointer);
                            deviceName = candidateName;
                            return (IBaseFilter)sourceObject;
                        }
                        finally
                        {
                            Marshal.Release(sourcePointer);
                        }
                    }
                    catch (Exception ex) when (ex is COMException or InvalidComObjectException)
                    {
                        string failure = $"{candidateName}: {ex.Message}";
                        failures.Add(failure);
                        DiagnosticLog.Write($"Device bind failed: {failure}");
                    }
                }

                throw new InvalidOperationException(
                    "No usable video capture device was found." +
                    Environment.NewLine +
                    string.Join(Environment.NewLine, failures));
            }
            finally
            {
                foreach (INativeMoniker moniker in monikers)
                {
                    ReleaseComObject(moniker);
                }

                ReleaseComObject(enumMoniker);
                ReleaseComObject(createDevEnum);
            }
        }

        private static IEnumerable<int> BuildCandidateOrder(IReadOnlyList<INativeMoniker> monikers, string? selector)
        {
            if (string.IsNullOrWhiteSpace(selector))
            {
                for (int i = 0; i < monikers.Count; i++)
                {
                    yield return i;
                }

                yield break;
            }

            if (int.TryParse(selector, out int index) && index >= 0 && index < monikers.Count)
            {
                yield return index;
                yield break;
            }

            var yielded = new HashSet<int>();

            for (int i = 0; i < monikers.Count; i++)
            {
                string? name = GetFriendlyName(monikers[i]);
                if (string.Equals(name, selector, StringComparison.OrdinalIgnoreCase))
                {
                    yielded.Add(i);
                    yield return i;
                }
            }

            for (int i = 0; i < monikers.Count; i++)
            {
                if (yielded.Contains(i))
                {
                    continue;
                }

                string? name = GetFriendlyName(monikers[i]);
                if (name?.Contains(selector, StringComparison.OrdinalIgnoreCase) == true)
                {
                    yielded.Add(i);
                    yield return i;
                }
            }
        }

        private static string? GetFriendlyName(INativeMoniker moniker, bool releasePropertyBag = false)
        {
            object? bagObject = null;
            try
            {
                Guid propertyBagId = typeof(IPropertyBag).GUID;
                int hr = moniker.BindToStorage(IntPtr.Zero, IntPtr.Zero, ref propertyBagId, out IntPtr bagPointer);
                if (hr < 0)
                {
                    DiagnosticLog.Write($"BindToStorage failed: 0x{hr:X8}");
                    return null;
                }

                try
                {
                    bagObject = Marshal.GetObjectForIUnknown(bagPointer);
                }
                finally
                {
                    Marshal.Release(bagPointer);
                }

                var propertyBag = (IPropertyBag)bagObject;
                int readHr = propertyBag.Read("FriendlyName", out object value, IntPtr.Zero);
                return readHr >= 0 ? value as string : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (releasePropertyBag)
                {
                    ReleaseComObject(bagObject);
                }
                else
                {
                    // Some DirectShow monikers expose IPropertyBag on the same COM identity.
                    // FinalReleaseComObject here can disconnect the moniker RCW before BindToObject.
                }
            }
        }
    }
}

internal static class DirectShowGuids
{
    public static readonly Guid VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    public static readonly Guid AudioInputDeviceCategory = new("33D9A762-90C8-11D0-BD43-00A0C911CE86");
    public static readonly Guid PinCategoryPreview = new("FB6C4282-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid PinCategoryCapture = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    public static readonly Guid FormatVideoInfo = new("05589F80-C356-11CE-BF01-00AA0055595A");
    public static readonly Guid FormatVideoInfo2 = new("F72A76A0-EB0A-11D0-ACE4-0000C0CC16BA");
    public static readonly Guid FilterGraph = new("E436EBB3-524F-11CE-9F53-0020AF0BA770");
    public static readonly Guid CaptureGraphBuilder2 = new("BF87B6E1-8C27-11D0-B3F0-00AA003761C5");
    public static readonly Guid CreateDevEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    public static readonly Guid VideoRenderer = new("70E102B0-5556-11CE-97C0-00AA0055595A");
    public static readonly Guid SampleGrabber = new("C1F400A0-3F08-11D3-9F0B-006008039E37");
    public static readonly Guid MediaSubtypeYuy2 = new("32595559-0000-0010-8000-00AA00389B71");
    public static readonly Guid MediaSubtypeRgb24 = new("E436EB7D-524F-11CE-9F53-0020AF0BA770");
    public static readonly Guid MediaSubtypeRgb32 = new("E436EB7E-524F-11CE-9F53-0020AF0BA770");

    public static IReadOnlyDictionary<Guid, string> VideoSubtypeNames { get; } = new Dictionary<Guid, string>
    {
        [new("30313050-0000-0010-8000-00AA00389B71")] = "P010",
        [new("3231564E-0000-0010-8000-00AA00389B71")] = "NV12",
        [new("32595559-0000-0010-8000-00AA00389B71")] = "YUY2",
        [new("34363248-0000-0010-8000-00AA00389B71")] = "H264",
        [new("47504A4D-0000-0010-8000-00AA00389B71")] = "MJPG",
        [new("56555949-0000-0010-8000-00AA00389B71")] = "IYUV",
        [new("59565955-0000-0010-8000-00AA00389B71")] = "UYVY",
        [new("E436EB7D-524F-11CE-9F53-0020AF0BA770")] = "RGB24",
        [new("E436EB7E-524F-11CE-9F53-0020AF0BA770")] = "RGB32",
    };
}

internal sealed class ComReleaser<T> : IDisposable
    where T : class
{
    public ComReleaser(T value)
    {
        Value = value;
    }

    public T Value { get; }

    public void Dispose()
    {
        if (Marshal.IsComObject(Value))
        {
            Marshal.FinalReleaseComObject(Value);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct AMMediaType
{
    public Guid MajorType;
    public Guid SubType;
    [MarshalAs(UnmanagedType.Bool)]
    public bool FixedSizeSamples;
    [MarshalAs(UnmanagedType.Bool)]
    public bool TemporalCompression;
    public int SampleSize;
    public Guid FormatType;
    public IntPtr UnknownPointer;
    public int FormatSize;
    public IntPtr FormatPointer;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BitmapInfoHeader
{
    public int Size;
    public int Width;
    public int Height;
    public short Planes;
    public short BitCount;
    public int Compression;
    public int SizeImage;
    public int XPelsPerMeter;
    public int YPelsPerMeter;
    public int ClrUsed;
    public int ClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VideoInfoHeader
{
    public NativeRect Source;
    public NativeRect Target;
    public int BitRate;
    public int BitErrorRate;
    public long AverageTimePerFrame;
    public BitmapInfoHeader BitmapInfoHeader;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VideoInfoHeader2
{
    public NativeRect Source;
    public NativeRect Target;
    public int BitRate;
    public int BitErrorRate;
    public long AverageTimePerFrame;
    public int InterlaceFlags;
    public int CopyProtectFlags;
    public int PictAspectRatioX;
    public int PictAspectRatioY;
    public int ControlFlags;
    public int Reserved2;
    public BitmapInfoHeader BitmapInfoHeader;
}

internal sealed record VideoSampleFormat(
    int Width,
    int Height,
    int BitCount,
    int Stride,
    bool IsBottomUp)
{
    public Size Size => new(Width, Height);

    public static VideoSampleFormat? TryCreate(AMMediaType mediaType)
    {
        if (mediaType.FormatPointer == IntPtr.Zero)
        {
            return null;
        }

        BitmapInfoHeader bitmapHeader;
        if (mediaType.FormatType == DirectShowGuids.FormatVideoInfo)
        {
            VideoInfoHeader videoInfo = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.FormatPointer);
            bitmapHeader = videoInfo.BitmapInfoHeader;
        }
        else if (mediaType.FormatType == DirectShowGuids.FormatVideoInfo2)
        {
            VideoInfoHeader2 videoInfo = Marshal.PtrToStructure<VideoInfoHeader2>(mediaType.FormatPointer);
            bitmapHeader = videoInfo.BitmapInfoHeader;
        }
        else
        {
            return null;
        }

        int width = Math.Abs(bitmapHeader.Width);
        int height = Math.Abs(bitmapHeader.Height);
        int bitCount = bitmapHeader.BitCount;
        if (width <= 0 || height <= 0 || bitCount is not (24 or 32))
        {
            return null;
        }

        if (mediaType.SubType != DirectShowGuids.MediaSubtypeRgb24 &&
            mediaType.SubType != DirectShowGuids.MediaSubtypeRgb32)
        {
            return null;
        }

        int stride = ((width * bitCount + 31) / 32) * 4;
        return new VideoSampleFormat(width, height, bitCount, stride, bitmapHeader.Height > 0);
    }
}

internal static class DiagnosticLog
{
    public static string Path { get; } = System.IO.Path.Combine(
        AppContext.BaseDirectory,
        "CaptureCardPlayer.log");

    public static void Write(string message)
    {
        try
        {
            File.AppendAllText(
                Path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never stop preview startup or cleanup.
        }
    }
}

internal sealed record AppSettings(
    int VolumePercent,
    string? DeviceName,
    string? FormatKey);

internal static class UserSettings
{
    private const int DefaultVolumePercent = 100;

    private static string SettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CaptureCardPlayer",
        "settings.txt");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings(DefaultVolumePercent, null, null);
            }

            string text = File.ReadAllText(SettingsPath).Trim();
            if (int.TryParse(text, out int legacyVolumePercent))
            {
                return new AppSettings(Math.Clamp(legacyVolumePercent, 0, 150), null, null);
            }

            Dictionary<string, string> values = text
                .Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Split('=', 2))
                .Where(static parts => parts.Length == 2)
                .ToDictionary(
                    static parts => parts[0].Trim(),
                    static parts => parts[1].Trim(),
                    StringComparer.OrdinalIgnoreCase);

            int volumePercent = DefaultVolumePercent;
            if (values.TryGetValue("volume", out string? volumeText) && int.TryParse(volumeText, out int parsedVolume))
            {
                volumePercent = Math.Clamp(parsedVolume, 0, 150);
            }

            values.TryGetValue("device", out string? deviceName);
            values.TryGetValue("formatKey", out string? formatKey);

            return new AppSettings(
                volumePercent,
                string.IsNullOrWhiteSpace(deviceName) ? null : deviceName,
                string.IsNullOrWhiteSpace(formatKey) ? null : formatKey);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to load settings: {ex}");
            return new AppSettings(DefaultVolumePercent, null, null);
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string[] lines =
            [
                $"volume={Math.Clamp(settings.VolumePercent, 0, 150)}",
                $"device={settings.DeviceName ?? string.Empty}",
                $"formatKey={settings.FormatKey ?? string.Empty}",
            ];
            File.WriteAllLines(SettingsPath, lines);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Failed to save settings: {ex}");
        }
    }
}

[ComImport]
[Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphBuilder;

[ComImport]
[Guid("56A8689F-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFilterGraph
{
    [PreserveSig]
    int AddFilter(IBaseFilter filter, [MarshalAs(UnmanagedType.LPWStr)] string name);

    [PreserveSig]
    int RemoveFilter(IBaseFilter filter);

    [PreserveSig]
    int EnumFilters(out IntPtr filters);

    [PreserveSig]
    int FindFilterByName([MarshalAs(UnmanagedType.LPWStr)] string name, out IBaseFilter filter);

    [PreserveSig]
    int ConnectDirect(IntPtr outputPin, IntPtr inputPin, IntPtr mediaType);

    [PreserveSig]
    int Reconnect(IntPtr pin);

    [PreserveSig]
    int Disconnect(IntPtr pin);

    [PreserveSig]
    int SetDefaultSyncSource();
}

[ComImport]
[Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IBaseFilter;

[ComImport]
[Guid("6B652FFF-11FE-4FCE-92AD-0266B5D7C78F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISampleGrabber
{
    [PreserveSig]
    int SetOneShot([MarshalAs(UnmanagedType.Bool)] bool oneShot);

    [PreserveSig]
    int SetMediaType(ref AMMediaType mediaType);

    [PreserveSig]
    int GetConnectedMediaType(IntPtr mediaType);

    [PreserveSig]
    int SetBufferSamples([MarshalAs(UnmanagedType.Bool)] bool bufferThem);

    [PreserveSig]
    int GetCurrentBuffer(ref int bufferSize, IntPtr buffer);

    [PreserveSig]
    int GetCurrentSample(out IntPtr sample);

    [PreserveSig]
    int SetCallback(IntPtr callback, int callbackMethod);
}

[ComImport]
[Guid("C6E13340-30AC-11D0-A18C-00A0C9118956")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAMStreamConfig
{
    [PreserveSig]
    int SetFormat(IntPtr mediaType);

    [PreserveSig]
    int GetFormat(out IntPtr mediaType);

    [PreserveSig]
    int GetNumberOfCapabilities(out int count, out int size);

    [PreserveSig]
    int GetStreamCaps(int index, out IntPtr mediaType, IntPtr streamConfigCaps);
}

[ComImport]
[Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IMediaControl
{
    [PreserveSig]
    int Run();

    [PreserveSig]
    int Pause();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int GetState(int timeoutMs, out int filterState);

    [PreserveSig]
    int RenderFile([MarshalAs(UnmanagedType.BStr)] string fileName);

    [PreserveSig]
    int AddSourceFilter([MarshalAs(UnmanagedType.BStr)] string fileName, out object filterInfo);

    [PreserveSig]
    int get_FilterCollection(out object collection);

    [PreserveSig]
    int get_RegFilterCollection(out object collection);

    [PreserveSig]
    int StopWhenReady();
}

[ComImport]
[Guid("56A868B3-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IBasicAudio
{
    [PreserveSig]
    int put_Volume(int volume);

    [PreserveSig]
    int get_Volume(out int volume);

    [PreserveSig]
    int put_Balance(int balance);

    [PreserveSig]
    int get_Balance(out int balance);
}

[ComImport]
[Guid("56A868B5-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IBasicVideo
{
    [PreserveSig]
    int get_AvgTimePerFrame(out double avgTimePerFrame);

    [PreserveSig]
    int get_BitRate(out int bitRate);

    [PreserveSig]
    int get_BitErrorRate(out int bitErrorRate);

    [PreserveSig]
    int get_VideoWidth(out int videoWidth);

    [PreserveSig]
    int get_VideoHeight(out int videoHeight);

    [PreserveSig]
    int put_SourceLeft(int sourceLeft);

    [PreserveSig]
    int get_SourceLeft(out int sourceLeft);

    [PreserveSig]
    int put_SourceWidth(int sourceWidth);

    [PreserveSig]
    int get_SourceWidth(out int sourceWidth);

    [PreserveSig]
    int put_SourceTop(int sourceTop);

    [PreserveSig]
    int get_SourceTop(out int sourceTop);

    [PreserveSig]
    int put_SourceHeight(int sourceHeight);

    [PreserveSig]
    int get_SourceHeight(out int sourceHeight);

    [PreserveSig]
    int put_DestinationLeft(int destinationLeft);

    [PreserveSig]
    int get_DestinationLeft(out int destinationLeft);

    [PreserveSig]
    int put_DestinationWidth(int destinationWidth);

    [PreserveSig]
    int get_DestinationWidth(out int destinationWidth);

    [PreserveSig]
    int put_DestinationTop(int destinationTop);

    [PreserveSig]
    int get_DestinationTop(out int destinationTop);

    [PreserveSig]
    int put_DestinationHeight(int destinationHeight);

    [PreserveSig]
    int get_DestinationHeight(out int destinationHeight);

    [PreserveSig]
    int SetSourcePosition(int left, int top, int width, int height);

    [PreserveSig]
    int GetSourcePosition(out int left, out int top, out int width, out int height);

    [PreserveSig]
    int SetDefaultSourcePosition();

    [PreserveSig]
    int SetDestinationPosition(int left, int top, int width, int height);

    [PreserveSig]
    int GetDestinationPosition(out int left, out int top, out int width, out int height);

    [PreserveSig]
    int SetDefaultDestinationPosition();

    [PreserveSig]
    int GetVideoSize(out int width, out int height);

    [PreserveSig]
    int GetVideoPaletteEntries(int startIndex, int entries, out int entriesReturned, IntPtr palette);

    [PreserveSig]
    int GetCurrentImage(ref int bufferSize, IntPtr dibImage);

    [PreserveSig]
    int IsUsingDefaultSource();

    [PreserveSig]
    int IsUsingDefaultDestination();
}

[ComImport]
[Guid("56A868B4-0AD4-11CE-B03A-0020AF0BA770")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IVideoWindow
{
    [PreserveSig]
    int put_Caption([MarshalAs(UnmanagedType.BStr)] string caption);

    [PreserveSig]
    int get_Caption([MarshalAs(UnmanagedType.BStr)] out string caption);

    [PreserveSig]
    int put_WindowStyle(int windowStyle);

    [PreserveSig]
    int get_WindowStyle(out int windowStyle);

    [PreserveSig]
    int put_WindowStyleEx(int windowStyleEx);

    [PreserveSig]
    int get_WindowStyleEx(out int windowStyleEx);

    [PreserveSig]
    int put_AutoShow(int autoShow);

    [PreserveSig]
    int get_AutoShow(out int autoShow);

    [PreserveSig]
    int put_WindowState(int windowState);

    [PreserveSig]
    int get_WindowState(out int windowState);

    [PreserveSig]
    int put_BackgroundPalette(int backgroundPalette);

    [PreserveSig]
    int get_BackgroundPalette(out int backgroundPalette);

    [PreserveSig]
    int put_Visible(int visible);

    [PreserveSig]
    int get_Visible(out int visible);

    [PreserveSig]
    int put_Left(int left);

    [PreserveSig]
    int get_Left(out int left);

    [PreserveSig]
    int put_Width(int width);

    [PreserveSig]
    int get_Width(out int width);

    [PreserveSig]
    int put_Top(int top);

    [PreserveSig]
    int get_Top(out int top);

    [PreserveSig]
    int put_Height(int height);

    [PreserveSig]
    int get_Height(out int height);

    [PreserveSig]
    int put_Owner(IntPtr owner);

    [PreserveSig]
    int get_Owner(out IntPtr owner);

    [PreserveSig]
    int put_MessageDrain(IntPtr drain);

    [PreserveSig]
    int get_MessageDrain(out IntPtr drain);

    [PreserveSig]
    int get_BorderColor(out int color);

    [PreserveSig]
    int put_BorderColor(int color);

    [PreserveSig]
    int get_FullScreenMode(out int fullScreenMode);

    [PreserveSig]
    int put_FullScreenMode(int fullScreenMode);

    [PreserveSig]
    int SetWindowForeground(int focus);

    [PreserveSig]
    int NotifyOwnerMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [PreserveSig]
    int SetWindowPosition(int left, int top, int width, int height);

    [PreserveSig]
    int GetWindowPosition(out int left, out int top, out int width, out int height);

    [PreserveSig]
    int GetMinIdealImageSize(out int width, out int height);

    [PreserveSig]
    int GetMaxIdealImageSize(out int width, out int height);

    [PreserveSig]
    int GetRestorePosition(out int left, out int top, out int width, out int height);

    [PreserveSig]
    int HideCursor(int hideCursor);

    [PreserveSig]
    int IsCursorHidden(out int cursorHidden);
}

[ComImport]
[Guid("93E5A4E0-2D50-11D2-ABFA-00A0C9C6E38D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICaptureGraphBuilder2
{
    [PreserveSig]
    int SetFiltergraph(IGraphBuilder graphBuilder);

    [PreserveSig]
    int GetFiltergraph(out IGraphBuilder graphBuilder);

    [PreserveSig]
    int SetOutputFileName(
        ref Guid type,
        [MarshalAs(UnmanagedType.LPWStr)] string fileName,
        out IBaseFilter filter,
        out IntPtr sink);

    [PreserveSig]
    int FindInterface(IntPtr category, IntPtr type, IBaseFilter filter, ref Guid interfaceId, out IntPtr value);

    [PreserveSig]
    int RenderStream(
        IntPtr category,
        IntPtr type,
        [MarshalAs(UnmanagedType.IUnknown)] object source,
        IBaseFilter? compressor,
        IBaseFilter? renderer);

    [PreserveSig]
    int ControlStream(
        ref Guid category,
        ref Guid type,
        IBaseFilter filter,
        long start,
        long stop,
        short startCookie,
        short stopCookie);

    [PreserveSig]
    int AllocCapFile([MarshalAs(UnmanagedType.LPWStr)] string fileName, long size);

    [PreserveSig]
    int CopyCaptureFile(
        [MarshalAs(UnmanagedType.LPWStr)] string oldFileName,
        [MarshalAs(UnmanagedType.LPWStr)] string newFileName,
        int allowEscAbort,
        IntPtr callback);

    [PreserveSig]
    int FindPin(
        IBaseFilter source,
        int pinDirection,
        ref Guid category,
        ref Guid type,
        [MarshalAs(UnmanagedType.Bool)] bool unconnected,
        int index,
        out IntPtr pin);
}

[ComImport]
[Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICreateDevEnum
{
    [PreserveSig]
    int CreateClassEnumerator(ref Guid type, out INativeEnumMoniker? enumMoniker, int flags);
}

[ComImport]
[Guid("00000102-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeEnumMoniker
{
    [PreserveSig]
    int Next(int count, out INativeMoniker moniker, IntPtr fetched);

    [PreserveSig]
    int Skip(int count);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out INativeEnumMoniker enumMoniker);
}

[ComImport]
[Guid("0000000F-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeMoniker
{
    [PreserveSig]
    int GetClassID(out Guid classId);

    [PreserveSig]
    int IsDirty();

    [PreserveSig]
    int Load(IntPtr stream);

    [PreserveSig]
    int Save(IntPtr stream, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);

    [PreserveSig]
    int GetSizeMax(out long size);

    [PreserveSig]
    int BindToObject(IntPtr bindContext, IntPtr monikerToLeft, ref Guid interfaceId, out IntPtr result);

    [PreserveSig]
    int BindToStorage(IntPtr bindContext, IntPtr monikerToLeft, ref Guid interfaceId, out IntPtr result);
}

[ComImport]
[Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyBag
{
    [PreserveSig]
    int Read(
        [MarshalAs(UnmanagedType.LPWStr)] string propertyName,
        [MarshalAs(UnmanagedType.Struct)] out object value,
        IntPtr errorLog);

    [PreserveSig]
    int Write(
        [MarshalAs(UnmanagedType.LPWStr)] string propertyName,
        [MarshalAs(UnmanagedType.Struct)] ref object value);
}
