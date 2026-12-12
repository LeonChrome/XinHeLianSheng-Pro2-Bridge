using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using Y700Switch2V60Viiper;

internal static class HomeFlowRegressionTests
{
    internal static void RunUi(Window window, MainViewModel vm, Action<bool,string> check,
        Action pump, Action<string> save)
    {
        if (typeof(MainViewModel).GetField("previewOnly", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm) is not true)
            throw new InvalidOperationException("The home flow fixture requires a preview-only model.");

        Button Find(string name) => window.FindName(name) as Button
            ?? throw new InvalidOperationException("Missing home button: " + name);
        var usb = Find("UseUsbButton");
        var wireless = Find("UseWirelessButton");
        var pro2 = Find("UsePro2Button");
        var pro1 = Find("UsePro1Button");
        var local = Find("LocalOutputButton");
        var relay = Find("BluetoothOutputButton");
        var expand = Find("DualRadioOptionsButton");
        var slot = vm.Pro2Slots[0];
        var siblings = vm.Pro2Slots.Skip(1).Select(s => (s.InputConfiguration, s.SelectedMode)).ToArray();
        var hostMode = (CheckBox)window.FindName("HomeHostModeSwitch");

        void Press(Button button)
        {
            check(button.IsVisible && button.IsEnabled, "home action reachable: " + button.Name);
            // Invoke the actual WPF button, including its command and parameter.
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            pump();
        }

        void Expect(ControllerInputKind kind, bool forwarded = false)
        {
            bool cable = kind is ControllerInputKind.Pro1Usb or ControllerInputKind.Pro2Usb;
            bool secondGeneration = kind is ControllerInputKind.Pro2Ble or ControllerInputKind.Pro2Usb;
            check(slot.SelectedInputKind == kind && Equals(usb.Tag, cable) && Equals(wireless.Tag, !cable)
                && Equals(pro2.Tag, secondGeneration) && Equals(pro1.Tag, !secondGeneration),
                "the two selector pairs reflect the first slot: " + kind);
            check(vm.IsBluetoothOutput == forwarded && vm.IsLocalOutput != forwarded,
                "changing model or transport preserves destination: " + kind);
            if (WirelessRelayRuntime.IsAvailable && (cable || forwarded))
                check(local.IsVisible && relay.IsVisible && Equals(local.Tag, !forwarded) && Equals(relay.Tag, forwarded),
                    "destination buttons reflect the accepted route: " + kind);
            foreach (var tile in new[] { usb, wireless, pro1, pro2, local, relay }.Where(b => b.IsVisible))
                check(tile.Template.FindName("Mark",tile) is FrameworkElement mark && mark.IsVisible == (tile.Tag is true),
                    "selection mark reflects active route: " + tile.Name);
            bool localBle = !forwarded && kind == ControllerInputKind.Pro2Ble;
            check(hostMode.IsVisible == localBle && vm.ShowManualConnection == localBle,
                "local BLE actions match the input path: " + kind);
            check(siblings.SequenceEqual(vm.Pro2Slots.Skip(1).Select(s => (s.InputConfiguration, s.SelectedMode))),
                "secondary slots unchanged by home actions");
            check(!vm.Busy && !vm.Running && !vm.HasWirelessOutput &&
                vm.Pro2Slots.All(s => !s.ActiveInput.IsRunning && !s.VirtualDeviceRunning),
                "selection alone never opens a controller, relay or virtual output");
        }

        try
        {
            Expect(ControllerInputKind.Pro2Ble);
            check(vm.IsPro2Selected && !relay.IsVisible, "local wireless starts with advanced output collapsed");
            Press(pro1);
            Expect(ControllerInputKind.Pro1Bluetooth);
            check(Descendants<Button>(window).Any(b => b.IsVisible && b.Content?.ToString() == "Windows 配对…"),
                "Pro1 Bluetooth exposes Windows pairing");
            Press(usb);
            Expect(ControllerInputKind.Pro1Usb);
            check(!Descendants<Button>(window).Any(b => b.IsVisible && b.Content?.ToString() == "Windows 配对…"),
                "USB hides the Bluetooth pairing shortcut");
            Press(pro2);
            Expect(ControllerInputKind.Pro2Usb);
            check(vm.IsPro2Selected, "input choices do not change the selected local output identity");
            var pad = new NintendoHidDevice("preview", "preview", "preview-usb", NintendoInputKind.Pro2Usb, 64, 64, "Pro2");
            slot.UpdateDeviceChoices([pad], vm.Pro2Slots);
            pump();
            check(Descendants<ComboBox>(window).Any(c => c.IsVisible &&
                ReferenceEquals(c.ItemsSource, slot.PhysicalDeviceChoices) && Equals(c.SelectedItem, pad)),
                "the actual HID picker uses slot 1 and displays its unambiguous fixture");
            if (usb.IsEnabled) Press(usb);
            if (pro2.IsEnabled) Press(pro2);
            check(slot.SelectedPhysicalId == pad.PhysicalId && slot.SelectedPhysicalDevice == pad,
                "reselecting the current combination retains the physical identity");
            System.Threading.Thread.Sleep(350); pump();
            save("ui-flow-wired.png");
            Press(wireless);
            Expect(ControllerInputKind.Pro2Ble);
            check(slot.SelectedPhysicalDevice == null && slot.SelectedPhysicalId.Length == 0,
                "a USB device does not leak into Pro2 BLE");

            // Restore and multi-controller editing enter through the slot, bypassing the home buttons.
            slot.LoadInputConfiguration(new(ControllerInputKind.Pro1Usb, "remembered-usb"));
            pump();
            Expect(ControllerInputKind.Pro1Usb);
            check(slot.SelectedPhysicalId == "remembered-usb" && slot.SelectedPhysicalDevice == null,
                "restoring a missing HID preserves its identity without auto-selecting a different device");
            slot.SelectedInputKind = ControllerInputKind.Pro2Ble;
            pump();
            Expect(ControllerInputKind.Pro2Ble);
            if (WirelessRelayRuntime.IsAvailable)
            {
                check(!relay.IsVisible, "wireless forwarding requires explicit disclosure");
                Press(expand);
                check(local.IsVisible && relay.IsVisible && local.Tag is true && relay.Tag is false
                    && vm.IsLocalOutput && vm.IsPro2Selected && !vm.HasWirelessOutput,
                    "expanding the dual-radio choices is side-effect free");
                System.Threading.Thread.Sleep(350); pump();
                save("ui-flow-wireless-expanded.png");
                Press(relay);
                Expect(ControllerInputKind.Pro2Ble, true);
                check(vm.IsPro1Selected && !vm.CanUseNativePro2Output,
                    "Bluetooth forwarding switches unsupported native Pro2 to Pro1");
                Press(pro1);
                Expect(ControllerInputKind.Pro1Bluetooth, true);
                check(!vm.CanSelectUpstreamSwitch && vm.WirelessOutputHint.Contains("另一只"),
                    "Pro1 Bluetooth requires a separate receiving radio");
                Press(usb);
                Expect(ControllerInputKind.Pro1Usb, true);
                check(vm.CanSelectUpstreamSwitch == WirelessRelayRuntime.HasUpstreamRealtek,
                    "the Switch USB backend follows the embedded runtime");
                Press(pro2);
                Expect(ControllerInputKind.Pro2Usb, true);
                Press(wireless);
                Expect(ControllerInputKind.Pro2Ble);
                check(!relay.IsVisible && expand.IsVisible && vm.IsPro2Selected, "leaving USB never opts into a second radio");
                Press(expand);
                Press(relay);
                Expect(ControllerInputKind.Pro2Ble, true);
                Press(local);
                Expect(ControllerInputKind.Pro2Ble);
                check(!relay.IsVisible && expand.IsVisible, "return to local folds the dual-radio options");
            }
        }
        finally
        {
            if (vm.IsBluetoothOutput) { vm.SelectOutputDestinationCommand.Execute("local"); pump(); }
            slot.SelectedInputKind = ControllerInputKind.Pro2Ble;
            vm.SelectCompactModeCommand.Execute("Pro2");
            pump();
        }
        check(vm.IsLocalOutput && vm.IsPro2Selected && slot.SelectedInputKind == ControllerInputKind.Pro2Ble,
            "home fixture restores the original local Pro2 BLE selection");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
