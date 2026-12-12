using System.Windows;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public partial class PresetStrip : System.Windows.Controls.UserControl
{
    private PresetAction pending;
    private ViiperVirtualMode origin;
    private string previous = "";
    public PresetStrip()
    {
        InitializeComponent();
        IsVisibleChanged += (_,_) => { if (!IsVisible) EndEdit(); };
        DataContextChanged += (_,_) => EndEdit();
    }
    private void BeginEdit(object sender,RoutedEventArgs e)
    {
        if (DataContext is not PresetPicker picker) return;
        pending = sender == Delete ? PresetAction.Delete : sender == Copy ? PresetAction.Copy : PresetAction.Rename;
        previous = picker.Current;
        origin = picker.Mode;
        bool deleting = pending == PresetAction.Delete;
        Caption.Text = pending switch {
            PresetAction.Copy => "另存为新预设", PresetAction.Rename => "修改预设名称",
            _ => $"删除“{previous}”并切换到其他预设？" };
        ConfirmButton.Content = deleting ? "确认删除" : "保存";
        NewName.Visibility = deleting ? Visibility.Collapsed : Visibility.Visible;
        NewName.Text = pending == PresetAction.Copy ? "" : previous;
        Selectors.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        if (!deleting) { NewName.Focus(); NewName.SelectAll(); }
        else ConfirmButton.Focus();
    }
    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PresetPicker picker || picker.Mode != origin || picker.Current != previous ||
            picker.Edit(pending,NewName.Text)) EndEdit();
        else if (NewName.IsVisible) NewName.Focus();
    }
    private void EditKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { EndEdit(); e.Handled = true; }
        else if (e.Key == Key.Enter && NewName.IsKeyboardFocused) { Confirm(sender,e); e.Handled = true; }
    }
    private void Cancel(object sender, RoutedEventArgs e) => EndEdit();
    private void EndEdit()
    {
        if (Selectors == null || Editor == null) return;
        Selectors.Visibility = Visibility.Visible;
        Editor.Visibility = Visibility.Collapsed;
    }
}
