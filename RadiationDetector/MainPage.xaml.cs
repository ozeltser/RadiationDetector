using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using System.Globalization;

namespace RadiationDetector;

public sealed partial class MainPage : Page
{
    private PortSettings settings = PortSettings.Load();
    private string PortInfo => $"{settings.Port}    •    {settings.Baud} bps";
    private ContentDialog? clockDialog;
    private bool editing;
    private CancellationTokenSource? connection;
    private Task worker = Task.CompletedTask;
    private long samples, sum;
    private int peak;
    private int? freeBytes;
    private bool showPercent;

    public MainPage() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (connection == null) Start();
    }

    private void Start()
    {
        var source = new CancellationTokenSource();
        connection = source;
        ActionLabel.Text = "Disconnect";
        AutomationProperties.SetName(Connection, ActionLabel.Text);
        ResetDisplay("Connecting", "Waiting for a reading…");
        var dispatcher = DispatcherQueue;
        void Dispatch(Action change) => dispatcher.TryEnqueue(() =>
        {
            if (connection == source) change();
        });

        Task<bool> AskClock(DateTime device, DateTime pc)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
            {
                if (connection != source || editing || clockDialog != null)
                {
                    answer.TrySetResult(false);
                    return;
                }
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
                    Title = "Set the detector clock?",
                    Content = $"Detector on {settings.Port}    {device:yyyy-MM-dd HH:mm:ss}\n" +
                              $"Computer    {pc:yyyy-MM-dd HH:mm:ss}\n\n" +
                              "Set the detector to the computer’s local time now? Logging continues either way.",
                    PrimaryButtonText = "Set clock", CloseButtonText = "Keep device time",
                    DefaultButton = ContentDialogButton.Close
                };
                clockDialog = dialog;
                try
                {
                    var result = await dialog.ShowAsync();
                    answer.TrySetResult(connection == source && result == ContentDialogResult.Primary);
                }
                finally { answer.TrySetResult(false); clockDialog = null; }
            })) answer.TrySetResult(false);
            return answer.Task;
        }

        worker = Task.Run(() => Gmc300.Monitor(settings,
            (version, reading) => Dispatch(() => Display(version, reading)),
            reason => Dispatch(() =>
            {
                clockDialog?.Hide();
                ResetDisplay("Retrying", "Waiting for a connection…", reason);
            }),
            (memory, sync, clock) => Dispatch(() =>
            {
                freeBytes = memory;
                UpdateMemoryDisplay();
                SyncText.Text = sync;
                ClockText.Text = clock;
                if (sync == "Log unavailable") SyncText.Foreground = (Brush)Resources["Gold"];
            }),
            AskClock, source.Token));
    }

    private void ToggleMemoryUnits(object sender, RoutedEventArgs e)
    {
        showPercent = !showPercent;
        UpdateMemoryDisplay();
    }

    private void UpdateMemoryDisplay()
    {
        MemoryButton.IsEnabled = freeBytes.HasValue;
        MemoryText.Text = freeBytes is not int bytes ? "Memory unavailable"
            : showPercent ? $"≈ {100.0 * bytes / History.Capacity:F1}% free"
            : $"≈ {bytes / 1024.0:F1} / {History.Capacity / 1024} KiB free";
        AutomationProperties.SetName(MemoryButton, MemoryText.Text);
    }

    private async void EditSettings(object sender, RoutedEventArgs e)
    {
        if (editing || clockDialog != null) return;
        editing = true;
        try
        {
            var ports = System.IO.Ports.SerialPort.GetPortNames().Append(settings.Port).Distinct().Order().ToArray();
            var port = new ComboBox { Header = "COM port", IsEditable = true, Width = 300,
                ItemsSource = ports, SelectedItem = settings.Port, Text = settings.Port };
            var baud = new ComboBox { Header = "Baud rate (bps)", Width = 300,
                ItemsSource = PortSettings.Rates, SelectedItem = settings.Baud };
            var warning = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
                Title = "Connection settings", PrimaryButtonText = "Save and connect", CloseButtonText = "Cancel",
                Content = new StackPanel { Spacing = 12, Children = { port, baud, warning } }
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                var next = new PortSettings(port.Text.Trim().ToUpperInvariant(), (int)baud.SelectedItem);
                if (!next.Valid)
                {
                    warning.Text = "Enter a COM port such as COM7.";
                    args.Cancel = true;
                    return;
                }
                try { next.Save(); settings = next; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warning.Text = "Cannot save connection settings.";
                    args.Cancel = true;
                }
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            Stop();
            Connection.IsEnabled = false;
            await worker;
            Start();
            Connection.IsEnabled = true;
        }
        finally { editing = false; }
    }

    private async void ExportLog(object sender, RoutedEventArgs e)
    {
        Export.IsEnabled = false;
        try
        {
            string file = await Task.Run(DataLog.Export);
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(file)!);
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch (Exception ex)
        {
            Error.Visibility = Visibility.Visible;
            Error.Text = $"CSV export failed. {ex.Message}";
        }
        finally { Export.IsEnabled = true; }
    }

    internal void Stop()
    {
        if (connection is not { } source) return;
        connection = null;
        source.Cancel();
        _ = worker.ContinueWith(_ => source.Dispose(), TaskScheduler.Default);
    }

    private async void ToggleConnection(object sender, RoutedEventArgs e)
    {
        if (connection == null)
        {
            Start();
            return;
        }

        Stop();
        ResetDisplay("Offline", "Connect to see live readings.");
        Connection.IsEnabled = false;
        ActionLabel.Text = "Disconnecting…";
        await worker;
        ActionLabel.Text = "Connect";
        AutomationProperties.SetName(Connection, ActionLabel.Text);
        Connection.IsEnabled = true;
    }

    private void ResetDisplay(string status, string message, string? reason = null)
    {
        samples = sum = peak = 0;
        Status.Text = status;
        Status.Foreground = StatusDot.Fill = (Brush)Resources["Muted"];
        Badge.Background = new SolidColorBrush(Color.FromArgb(255, 36, 50, 67));
        DeviceInfo.Text = PortInfo;
        Error.Text = reason ?? "";
        Error.Visibility = reason == null ? Visibility.Collapsed : Visibility.Visible;
        freeBytes = null;
        UpdateMemoryDisplay();
        SyncText.Text = ClockText.Text = "";
        SyncText.Foreground = (Brush)Resources["Muted"];
        if (Metric.SelectedIndex == 2) Metric.SelectedIndex = 0;
        DoseOption.IsEnabled = false;
        ToolTipService.SetToolTip(DosePanel, null);
        Cpm.Text = Cps.Text = Dose.Text = Timestamp.Text = Duration.Text = "—";
        Average.Text = Peak.Text = "— CPM";
        Empty.Text = message;
        Empty.Visibility = Visibility.Visible;
        Trend.Clear();
    }

    private void Display(string version, Reading reading)
    {
        if (samples == 0)
        {
            Status.Text = "Live";
            Status.Foreground = StatusDot.Fill = (Brush)Resources["Mint"];
            Badge.Background = new SolidColorBrush(Color.FromArgb(255, 21, 55, 52));
            DeviceInfo.Text = $"{PortInfo}    •    Firmware {version}";
            Error.Visibility = Empty.Visibility = Visibility.Collapsed;
            DoseOption.IsEnabled = reading.Calibration != null;
            ToolTipService.SetToolTip(DosePanel, reading.Calibration?.ToString() ?? "Device calibration unavailable");
            if (reading.Calibration == null)
            {
                Error.Text = "Device calibration unavailable. Showing counts only.";
                Error.Visibility = Visibility.Visible;
            }
        }

        samples++;
        sum += reading.Cpm;
        peak = Math.Max(peak, reading.Cpm);
        var culture = CultureInfo.CurrentCulture;
        Cpm.Text = reading.Cpm.ToString(culture);
        Cps.Text = reading.Cps.ToString(culture);
        Dose.Text = reading.DoseRate?.ToString("0.000#", culture) ?? "—";
        Average.Text = $"{(double)sum / samples:F1} CPM";
        Peak.Text = $"{peak} CPM";
        Timestamp.Text = reading.Time.ToString("HH:mm:ss", culture);
        Duration.Text = $"{(int)reading.Elapsed.TotalHours:00}:{reading.Elapsed.Minutes:00}:{reading.Elapsed.Seconds:00}";
        Trend.Add(reading);
    }

    private void ChangeChart(object sender, SelectionChangedEventArgs e) => UpdateChart();

    private void ChangeRange(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => UpdateChart();

    private void UpdateChart()
    {
        if (Trend == null || Range.SelectedItem == null) return;
        int minutes = Range.Items.IndexOf(Range.SelectedItem) switch { 1 => 5, 2 => 15, _ => 1 };
        Trend.Configure((ChartMetric)Metric.SelectedIndex, minutes);
    }
}
