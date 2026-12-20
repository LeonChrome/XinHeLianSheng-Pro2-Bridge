using System;
using System.ComponentModel;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed record StickResponseOption(StickResponse Curve, string Label);

public sealed class StickResponseEditor(string side, Action changed) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private StickResponse curve;
    private double anti;
    public string Side => side;
    public StickResponseOption[] Options { get; } =
    [
        new(StickResponse.Linear, "线性 · 等比例"),
        new(StickResponse.Precision, "精准 · 小幅慢推"),
        new(StickResponse.Responsive, "灵敏 · 快速起步")
    ];

    public StickResponse Curve
    {
        get => curve;
        set
        {
            var next = StickDeadzoneSettings.NormalizeResponse(value);
            if (curve == next) return;
            curve = next;
            Refresh(nameof(Curve));
        }
    }

    public double Anti
    {
        get => anti;
        set
        {
            var next = StickDeadzoneSettings.NormalizeAnti(value);
            if (anti == next) return;
            anti = next;
            Refresh(nameof(Anti));
        }
    }

    public string Preview => $"有效行程 50% → 输出 {StickDeadzoneSettings.OutputRadius(0.5, Anti, Curve) * 100:0.#}%";

    private void Refresh(string property)
    {
        PropertyChanged?.Invoke(this, new(property));
        PropertyChanged?.Invoke(this, new(nameof(Preview)));
        changed();
    }
}

public sealed partial class MainViewModel
{
    private double leftStickDeadzone, rightStickDeadzone;
    private string stickDeadzoneStatus = "";
    public double LeftStickDeadzone { get => leftStickDeadzone; set { leftStickDeadzone = StickDeadzoneSettings.Normalize(value); OnPropertyChanged(); OnPropertyChanged(nameof(LeftStickDeadzoneText)); StickDeadzoneStatus = "未保存"; } }
    public double RightStickDeadzone { get => rightStickDeadzone; set { rightStickDeadzone = StickDeadzoneSettings.Normalize(value); OnPropertyChanged(); OnPropertyChanged(nameof(RightStickDeadzoneText)); StickDeadzoneStatus = "未保存"; } }
    public string LeftStickDeadzoneText => leftStickDeadzone.ToString("0.0") + "%";
    public string RightStickDeadzoneText => rightStickDeadzone.ToString("0.0") + "%";
    public StickResponseEditor LeftResponseEditor { get; private set; } = null!;
    public StickResponseEditor RightResponseEditor { get; private set; } = null!;
    public string StickDeadzoneStatus { get => stickDeadzoneStatus; private set { stickDeadzoneStatus = value; OnPropertyChanged(); } }
    public ICommand SaveStickDeadzonesCommand { get; private set; } = null!;
    public ICommand ResetStickDeadzonesCommand { get; private set; } = null!;
    private void InitializeStickDeadzones()
    {
        var settings = (userSettings.StickDeadzones ?? new()).Normalize();
        leftStickDeadzone = settings.LeftPercent; rightStickDeadzone = settings.RightPercent;
        void Changed() => StickDeadzoneStatus = "未保存";
        LeftResponseEditor = new("左摇杆", Changed) { Curve = settings.LeftResponse, Anti = settings.LeftAntiPercent };
        RightResponseEditor = new("右摇杆", Changed) { Curve = settings.RightResponse, Anti = settings.RightAntiPercent };
        StickDeadzoneStatus = "";
        foreach (var slot in pro2Slots) slot.InputSource.SetStickDeadzones(settings);
        SaveStickDeadzonesCommand = new RelayCommand(_ => SaveStickDeadzones());
        ResetStickDeadzonesCommand = new RelayCommand(_ =>
        {
            LeftStickDeadzone = RightStickDeadzone = 4;
            LeftResponseEditor.Curve = RightResponseEditor.Curve = StickResponse.Linear;
            LeftResponseEditor.Anti = RightResponseEditor.Anti = 0;
        });
    }
    private void SaveStickDeadzones()
    {
        var next = new StickDeadzoneSettings(leftStickDeadzone, rightStickDeadzone)
        {
            LeftResponse = LeftResponseEditor.Curve, RightResponse = RightResponseEditor.Curve,
            LeftAntiPercent = LeftResponseEditor.Anti, RightAntiPercent = RightResponseEditor.Anti
        }.Normalize();
        var previous = userSettings.StickDeadzones;
        try { userSettings.StickDeadzones = next; if (!previewOnly) userSettings.Save(); }
        catch (Exception ex) { userSettings.StickDeadzones = previous; StickDeadzoneStatus = "保存失败：" + FirstLine(ex.Message); return; }
        foreach (var slot in pro2Slots) { slot.InputSource.SetStickDeadzones(next); slot.PhysicalInput?.SetDeadzones(next); }
        wirelessOutput?.ApplyDeadzones(next);
        StickDeadzoneStatus = "已保存并应用 · 四种模式共用";
        AppendLog("[STICK_DEADZONE] " + next.Telemetry);
    }
}
