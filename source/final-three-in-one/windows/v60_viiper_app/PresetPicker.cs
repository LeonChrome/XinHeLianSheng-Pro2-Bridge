using System.ComponentModel;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

// The selector edits a bank, not the selected game device. Routing changes only on the home page.
public sealed class PresetPicker : INotifyPropertyChanged
{
    private readonly Action<ViiperVirtualMode> selectMode;
    private readonly Func<PresetAction,string,bool> apply;
    private bool refreshing;
    private string[] names = [];
    private string current = "";
    private ViiperVirtualMode mode;
    private bool canSwitch = true;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this,new(name));
    public IReadOnlyList<Pro2SlotModeOption> Modes => Pro2SlotModes.Options;
    public ViiperVirtualMode Mode
    {
        get => mode;
        set { if (!refreshing && value != mode && Modes.Any(m=>m.Mode==value)) selectMode(value); }
    }
    public IReadOnlyList<string> Names => names;
    public string Current
    {
        get => current;
        set
        {
            if (refreshing || string.IsNullOrEmpty(value) || current == value) return;
            if (!canSwitch || !names.Contains(value) || !apply(PresetAction.Select,value)) Changed(nameof(Current));
        }
    }
    public bool CanSwitch => canSwitch;
    public bool CanDelete => canSwitch && names.Length > 1;

    public PresetPicker(Action<ViiperVirtualMode> selectMode, Func<PresetAction,string,bool> apply)
    {
        this.selectMode = selectMode;
        this.apply = apply;
    }

    public bool Edit(PresetAction action,string name)
    {
        if ((!canSwitch && action != PresetAction.Copy) || (action == PresetAction.Delete && !CanDelete)) return false;
        return apply(action,name);
    }

    public void Refresh<T>(ViiperVirtualMode selected, PresetBank<T> bank, bool clean) where T : class
    {
        refreshing = true;
        try
        {
            bool changedMode = mode != selected;
            mode = selected;
            string selectedName = bank.Current.Name;
            bool changedName = current != selectedName;
            current = selectedName;
            if (changedMode) Changed(nameof(Mode));
            bool listChanged = !names.SequenceEqual(bank.Entries.Select(e=>e.Name));
            if (listChanged)
            {
                names = bank.Entries.Select(e=>e.Name).ToArray();
                Changed(nameof(Names));
            }
            if (listChanged || changedName || changedMode) Changed(nameof(Current));
            if (clean != canSwitch || listChanged)
            {
                canSwitch = clean;
                Changed(nameof(CanSwitch)); Changed(nameof(CanDelete));
            }
        }
        finally { refreshing = false; }
    }
}
