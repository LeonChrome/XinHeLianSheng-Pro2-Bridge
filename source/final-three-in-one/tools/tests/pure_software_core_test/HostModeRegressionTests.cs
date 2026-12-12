using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Y700Switch2V60Viiper;

internal static class HostModeRegressionTests
{
    // Preview model only. Never starts a reconnect guard, scans, or writes pairing data.
    internal static void RunUi(Window window, MainViewModel vm, Action<bool,string> check, Action pump)
    {
        var tabs = (TabControl)window.FindName("MainTabs");
        var home = (CheckBox)window.FindName("HomeHostModeSwitch");
        var summary = (TextBlock)window.FindName("HomeHostModeSummary");
        var minutes = (ComboBox)window.FindName("HostModeMinutes");
        var slot = vm.Pro2Slots[0];
        var peer = vm.Pro2Slots[1];
        var running = typeof(Pro2BleInputSource).GetProperty(nameof(Pro2BleInputSource.IsRunning))!;
        var activity = typeof(Pro2BleInputSource).GetField("lastUserActivityTicks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var initialActivity = activity.GetValue(peer.InputSource);
        int previousTab = tabs.SelectedIndex, previousMinutes = vm.AutoSleepMinutes;
        var previousMode = slot.SelectedMode;
        var previousInput = slot.InputConfiguration;
        bool previousEnabled = vm.AutoSleepEnabled;
        string previousStatus = peer.SleepStatus;
        check(vm.IsLocalOutput && vm.Pro2Slots.All(s => !s.ActiveInput.IsRunning),
            "host-mode fixture starts with an offline local preview");
        try
        {
            tabs.SelectedIndex = 0; pump();
            check(home.IsVisible && home.IsChecked == false && summary.Text.Contains("10 分钟") &&
                  MainViewModel.HostModeDetails.Contains("Switch 2") && MainViewModel.HostModeDetails.Contains("配对"),
                "host mode is opt-in and discloses console pairing impact");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header?.ToString() == "设置"); pump();
            check(minutes.IsVisible && minutes.IsEnabled && minutes.Items.Count == 6, "timer is editable before enabling");
            minutes.SetCurrentValue(Selector.SelectedItemProperty, 15); pump();
            check(vm.AutoSleepMinutes == 15 && !vm.AutoSleepEnabled, "choosing a duration does not enable host mode");
            vm.AutoSleepMinutes = 1;
            check(vm.AutoSleepMinutes == 15, "invalid delay is ignored");
            tabs.SelectedIndex = 0; pump();
            check(summary.Text.Contains("15 分钟") && summary.Text.Contains("重连"), "home explains the configured timer");
            running.SetValue(peer.InputSource, true);
            activity.SetValue(peer.InputSource, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 1800);
            home.SetCurrentValue(ToggleButton.IsCheckedProperty, true); pump();
            check(vm.AutoSleepEnabled && peer.InputSource.UserIdleFor < TimeSpan.FromSeconds(5) && peer.SleepStatus.Contains("15 分钟"),
                "enabling host mode gives an already idle BLE peer the full chosen delay");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header?.ToString() == "设置"); pump();
            check(vm.AutoSleepEnabled && window.FindName("SettingsHostModeSwitch") == null, "settings owns the delay only");
            activity.SetValue(peer.InputSource, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 700);
            minutes.SetCurrentValue(Selector.SelectedItemProperty, 5); pump();
            check(peer.InputSource.UserIdleFor < TimeSpan.FromSeconds(5) && peer.SleepStatus.Contains("5 分钟"),
                "a shorter delay has no retroactive sleep effect");
            tabs.SelectedIndex = 0; pump();
            home.SetCurrentValue(ToggleButton.IsCheckedProperty, false); pump();
            check(!vm.AutoSleepEnabled && peer.SleepStatus.Length == 0 && minutes.IsEnabled, "turning off clears the live peer indication");
            running.SetValue(peer.InputSource, false);
            tabs.SelectedIndex = 0; pump();
            check(home.IsChecked == false, "only the home switch toggles host mode");
            foreach (var kind in new[] {ControllerInputKind.Pro2Usb, ControllerInputKind.Pro1Bluetooth, ControllerInputKind.Pro1Usb})
            {
                slot.SelectedInputKind = kind; pump();
                check(!home.IsVisible, "no home sleep control for " + kind);
            }
            slot.SelectedInputKind = ControllerInputKind.Pro2Ble; pump();
            vm.SelectOutputDestinationCommand.Execute("bluetooth"); pump();
            check(vm.IsBluetoothOutput && !home.IsVisible, "relay never advertises host-mode support");
        }
        finally
        {
            running.SetValue(peer.InputSource, false);
            activity.SetValue(peer.InputSource, initialActivity);
            peer.SleepStatus = previousStatus;
            if (vm.IsBluetoothOutput) { vm.SelectOutputDestinationCommand.Execute("local"); pump(); }
            slot.SelectedInputKind = previousInput.Kind;
            slot.SelectedMode = previousMode;
            vm.AutoSleepMinutes = previousMinutes;
            vm.AutoSleepEnabled = previousEnabled;
            tabs.SelectedIndex = previousTab; pump();
        }
    }
}
