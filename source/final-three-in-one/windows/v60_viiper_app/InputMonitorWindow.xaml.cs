using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Brush = System.Windows.Media.Brush;

namespace Y700Switch2V60Viiper;

// The monitor only samples the latest parsed state. It never consumes an input
// report from the game queue or requests a fresh Bluetooth/HID transaction.
public partial class InputMonitorWindow : Window
{
    private static readonly (GamepadButtons Mask, string Label)[] Keys =
    [
        (GamepadButtons.L2,"ZL"), (GamepadButtons.L1,"L"), (GamepadButtons.Back,"−"),
        (GamepadButtons.Home,"HOME"), (GamepadButtons.Start,"+"), (GamepadButtons.R1,"R"), (GamepadButtons.R2,"ZR"),
        (GamepadButtons.DPadUp,"↑"), (GamepadButtons.DPadRight,"→"), (GamepadButtons.DPadDown,"↓"),
        (GamepadButtons.DPadLeft,"←"), (GamepadButtons.LeftStick,"L3"), (GamepadButtons.RightStick,"R3"), (GamepadButtons.Capture,"截图"),
        (GamepadButtons.North,"X"), (GamepadButtons.East,"A"), (GamepadButtons.South,"B"), (GamepadButtons.West,"Y"),
        (GamepadButtons.PaddleLeft,"GL"), (GamepadButtons.PaddleRight,"GR"), (GamepadButtons.Aux,"C")
    ];
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly MainViewModel model;
    private readonly (Border Box, TextBlock Text)[] keys = new (Border,TextBlock)[Keys.Length];
    private readonly Brush accent, ink, neutral;
    private GamepadButtons? previous;
    private int tick;
    private bool relay;

    public InputMonitorWindow(MainViewModel model)
    {
        this.model = model;
        InitializeComponent();
        accent = (Brush)FindResource("Accent");
        ink = (Brush)FindResource("Ink");
        neutral = (Brush)FindResource("CanvasBrush");
        for (int i=0;i<Keys.Length;i++)
        {
            var label = new TextBlock { Text = Keys[i].Label, FontWeight = FontWeights.SemiBold, FontSize = 13,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            var box = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(2,6,2,6),
                Margin = new Thickness(3), Child = label };
            ButtonsPanel.Children.Add(box);
            keys[i] = (box,label);
        }
        SourceChoice.ItemsSource = model.Pro2Slots;
        SourceChoice.SelectedIndex = 0;
        timer.Tick += OnTick;
        IsVisibleChanged += (_,_) => UpdateTimer();
        StateChanged += (_,_) => UpdateTimer();
        Closed += (_,_) => { timer.Stop(); timer.Tick -= OnTick; };
        PreviewKeyDown += (_,e) => { if(e.Key==System.Windows.Input.Key.Escape) Close(); };
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        tick = 0;
        if (IsVisible) RefreshReading();
    }
    private void UpdateTimer()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) { timer.Stop(); return; }
        tick = 0;
        RefreshReading();
        timer.Start();
    }
    private void OnTick(object? sender, EventArgs e) => RefreshReading();

    private void RefreshReading()
    {
        if (relay != model.IsBluetoothOutput)
        {
            relay = model.IsBluetoothOutput;
            SourceChoice.IsEnabled = !relay;
            if (relay) SourceChoice.SelectedIndex = 0;
        }
        var input = model.MonitorSource(SourceChoice.SelectedIndex);
        if (input == null || !input.IsRunning || input is Pro2BleInputSource { IsTransportConnected:false } ||
            !input.TryGetLatest(out var frame, out var age) || age.TotalMilliseconds is < 0 or >= 500)
        {
            SourceStatus.Text = input?.IsRunning == true ? "输入停顿，等待恢复" : "等待输入 · 请先在手柄页连接";
            Frequency.Text = "";
            tick = 0;
            ShowFrame(null);
            return;
        }
        if (tick++ % 6 == 0)
        {
            string name = input is NintendoPhysicalInputSource hid
                ? ControllerInputConfiguration.Options.First(o => o.Kind == ControllerInputConfiguration.FromPhysical(hid.Device.Kind)).Label
                : "Pro2 · 无线";
            SourceStatus.Text = $"{name}   ·   最近一帧 {age.TotalMilliseconds:F0} ms 前";
            double hz = (input as IGamepadInputRateSource)?.CurrentParsedRateHz ?? 0;
            Frequency.Text = hz > 0 && double.IsFinite(hz) ? $"解析 {hz:F1} Hz" : "等待测速";
        }
        ShowFrame(frame);
    }

    private void ShowFrame(GamepadState? frame)
    {
        var buttons = frame?.Buttons ?? GamepadButtons.None;
        if (previous != buttons)
        {
            for (int i=0;i<keys.Length;i++)
            {
                bool down = (buttons & Keys[i].Mask) != 0;
                if (previous is { } old && ((old & Keys[i].Mask) != 0) == down) continue;
                keys[i].Box.Background = down ? accent : neutral;
                keys[i].Text.Foreground = down ? Brushes.White : ink;
                AutomationProperties.SetName(keys[i].Box, Keys[i].Label + (down ? " 按下" : " 松开"));
            }
            previous = buttons;
        }
        Place(LeftDot, LeftPosition, frame?.Lx, frame?.Ly);
        Place(RightDot, RightPosition, frame?.Rx, frame?.Ry);
        Gyro.Text = frame?.GyroValid == true ? $"{frame.GyroX} / {frame.GyroY} / {frame.GyroZ}" : "—";
        Accel.Text = frame?.AccelValid == true ? $"{frame.AccelX} / {frame.AccelY} / {frame.AccelZ}" : "—";
    }
    private static void Place(UIElement dot, TextBlock label, ushort? x, ushort? y)
    {
        if (x is not { } a || y is not { } b)
        {
            dot.Visibility = Visibility.Hidden;
            label.Text = "X —    Y —";
            return;
        }
        double Unit(ushort value) => Math.Clamp((value - GamepadState.AxisCenter) / (value < GamepadState.AxisCenter ? 2048d : 2047d),-1d,1d);
        dot.Visibility = Visibility.Visible;
        Canvas.SetLeft(dot, 46 + 46 * Unit(a));
        Canvas.SetTop(dot, 46 - 46 * Unit(b));
        label.Text = $"X {a,4}    Y {b,4}";
    }
}
