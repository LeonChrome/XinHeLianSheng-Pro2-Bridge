using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;
using Windows.Devices.Bluetooth;
using Y700Switch2V60Viiper;

internal static class HostResumeRegressionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Pad = "01:02:03:04:05:06";
    private static readonly string[] Addresses = [Pad, "11:12:13:14:15:16", "21:22:23:24:25:26", "31:32:33:34:35:36"];

    // Use the actual startup and cancellation paths. Preview listeners have no radio.
    private static MainViewModel NewProcess(bool host, bool auto, params string[] addresses)
    {
        var vm = new MainViewModel(previewOnly: true);
        var settings = (V60UserSettings)typeof(MainViewModel).GetField("userSettings", Private)!.GetValue(vm)!;
        settings.LastConnectedPro2Addresses = (string[])addresses.Clone();
        vm.AutoSleepEnabled = host;
        vm.AutoReconnectOnStartupEnabled = auto;
        foreach (var slot in vm.Pro2Slots)
        {
            slot.Enabled = slot.Index <= addresses.Length;
            slot.SelectedInputKind = ControllerInputKind.Pro2Ble;
        }
        return vm;
    }

    private static bool Listening(Pro2ControllerSlot slot) => slot.AutoReconnectEnabled &&
        slot.AutoReconnectTask is { IsCompleted:false } && !slot.IsSleeping &&
        !slot.InputSource.IsRunning && !slot.VirtualDeviceRunning && slot.SleepStatus.Contains("等待");

    private static bool ExpireStartup(MainViewModel vm, Pro2ControllerSlot slot)
    {
        typeof(MainViewModel).GetField("startupAutomationDeadlineUtc", Private)!.SetValue(vm, DateTimeOffset.UtcNow.AddHours(-8));
        return (bool)typeof(MainViewModel).GetMethod("TryPauseStartupAutomationAfterTimeout", Private)!
            .Invoke(vm, ["simulated_eight_hours", slot])!;
    }

    public static void Run(Action<bool, string> check)
    {
        // The controller selector marshals to its owning WPF dispatcher.
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => frame.Continue = false;
        Task? task = null;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            task = RunAsync(check);
            try { await task; }
            catch { /* propagate below on the test runner */ }
            finally { frame.Continue = false; }
        }));
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        if (task?.IsCompleted != true) throw new TimeoutException("startup listener test timed out");
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync(Action<bool, string> check)
    {
        for (int restart = 0; restart < 2; restart++)
        {
            var vm = NewProcess(true, true, Addresses);
            try
            {
                await vm.RunStartupAutomationAsync();
                check(vm.Pro2Slots.All(Listening), "each saved BLE slot restores without a current-process sleep marker");
                check(vm.UnifiedStateText == "等待唤醒" && vm.UnifiedCanStop && !vm.IsPrimarySleeping,
                    "restart shows waiting, does not claim sleep, virtual output or verified pairing");
                var original = vm.Pro2Slots.Select(s => s.AutoReconnectTask).ToArray();
                await vm.RunStartupAutomationAsync();
                check(original.SequenceEqual(vm.Pro2Slots.Select(s => s.AutoReconnectTask)),
                    "second startup callback does not duplicate listeners");
                check(!ExpireStartup(vm,vm.Pro2Slots[0]) && vm.Pro2Slots.All(Listening),
                    "saved listeners outlive five-minute search budget");
                await vm.RunManualConnectionSessionAsync(_ => Task.FromResult(false));
                check(vm.Pro2Slots.All(Listening) && original.All(t => t!.IsCompleted),
                    "cancelled manual scan joins and restores all prior listeners");
                vm.Pro2Slots[1].Enabled = false;
                vm.Pro2Slots[2].SelectedInputKind = ControllerInputKind.Pro2Usb;
                check(Listening(vm.Pro2Slots[0]) && Listening(vm.Pro2Slots[3]) &&
                    !vm.Pro2Slots[1].AutoReconnectEnabled && !vm.Pro2Slots[2].AutoReconnectEnabled,
                    "removal and transport change release only their own guards");
                if (restart == 0) vm.AutoSleepEnabled = false;
                else await vm.StopAsync();
                check(vm.Pro2Slots.All(s => !s.AutoReconnectEnabled && !s.IsSleeping) && vm.CanFindControllers,
                    "explicit stop or host opt-out permits selecting a different controller");
            }
            finally { await vm.StopAsync(); await vm.ShutdownAsync(); }
        }

        var mixed = NewProcess(true, true, Pad, Pad, "00:00:00:00:00:00", "FF:FF:FF:FF:FF:FF");
        try
        {
            await mixed.RunStartupAutomationAsync();
            check(Listening(mixed.Pro2Slots[0]) && mixed.Pro2Slots.Skip(1).All(s => !Listening(s)),
                "duplicate, zero and broadcast addresses cannot arm another listener");
            check(!ExpireStartup(mixed, mixed.Pro2Slots[0]) && ExpireStartup(mixed, mixed.Pro2Slots[1]) &&
                Listening(mixed.Pro2Slots[0]), "ordinary slot timeout cannot stop a saved peer");
        }
        finally { await mixed.StopAsync(); await mixed.ShutdownAsync(); }

        // Simulate only the result delivered by a completed recovery helper.
        // No driver operations or native calls are made by the preview.
        var recovery = NewProcess(true, false, Addresses);
        try
        {
            var launch = new BluetoothRecoveryLaunch(Guid.NewGuid().ToString("N"), "preview", "preview", 5);
            var result = new BluetoothRestartResult(launch.Operation, "preview", "preview",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, 0, true, true, true, "preview", "");
            var complete = typeof(MainViewModel).GetMethod("CompleteBluetoothRecoveryAsync", Private)!;
            await (Task)complete.Invoke(recovery, [launch, result with { NativeExitCode = 1 }])!;
            check(!recovery.Pro2Slots.Any(Listening), "failed radio recovery leaves all listeners off");
            await (Task)complete.Invoke(recovery, [launch, result])!;
            check(recovery.Pro2Slots.Where(Listening).Select(s => s.Index).SequenceEqual(new[]{1,3}) &&
                !recovery.AutoReconnectOnStartupEnabled, "confirmed radio recovery respects slot mask without opting into startup");
            await recovery.DisconnectPhysicalInputAsync(1);
            check(!recovery.Pro2Slots[0].AutoReconnectEnabled && Listening(recovery.Pro2Slots[2]),
                "disconnecting one waiting pad preserves peers");
            var sleeping = recovery.Pro2Slots[0];
            var state = typeof(MainViewModel).GetMethod("AutoSleepState", Private)!.Invoke(recovery, [1])!;
            state.GetType().GetField("Sleeping")!.SetValue(state, true);
            sleeping.IsSleeping = true;
            await recovery.StopAsync();
            check(!recovery.IsPrimarySleeping && !sleeping.IsSleeping && recovery.CanFindControllers,
                "stop clears both sleeping flags before controller selection");
        }
        finally { await recovery.StopAsync(); await recovery.ShutdownAsync(); }

        foreach (string scenario in new[]{"auto-off","host-off","relay","usb","classic","invalid","disabled"})
        {
            var vm = NewProcess(scenario != "host-off", scenario != "auto-off", scenario == "invalid" ? "bad" : Pad);
            try
            {
                var slot = vm.Pro2Slots[0];
                if (scenario == "usb") slot.SelectedInputKind = ControllerInputKind.Pro2Usb;
                if (scenario == "classic") slot.SelectedInputKind = ControllerInputKind.Pro1Bluetooth;
                if (scenario == "relay") vm.SelectOutputDestinationCommand.Execute("bluetooth");
                if (scenario == "disabled") slot.Enabled = false;
                await vm.RunStartupAutomationAsync();
                check(!slot.AutoReconnectEnabled && slot.AutoReconnectTask == null && !vm.LaunchAtLoginEnabled,
                    "no implicit host registration or autostart: " + scenario);
            }
            finally { await vm.StopAsync(); await vm.ShutdownAsync(); }
        }

        long clock = Stopwatch.Frequency;
        var gate = new BleHostResumeGate(() => Interlocked.Read(ref clock));
        var candidate = new Pro2ManualCandidate(0x010203040506, BluetoothAddressType.Public, "", -60, false, 0);
        var wake = new Pro2WakeAdvertisement(candidate, Stopwatch.GetTimestamp(), true);
        int calls = 0, owners = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Pro2WakeAdvertisement?> watch = gate.ListenAsync(async token =>
        {
            check(Interlocked.Increment(ref owners) == 1, "previous watcher fully joined before replacement");
            try
            {
                if (++calls == 1)
                {
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { return wake with { Connectable = false }; }
                }
                return wake;
            }
            finally { Interlocked.Decrement(ref owners); released.TrySetResult(); }
        }, timeout.Token);
        gate.Suspend();
        await released.Task.WaitAsync(timeout.Token);
        check(!watch.IsCompleted && calls == 1, "suspend invalidates stale results without making a GATT request");
        gate.Resume();
        Interlocked.Add(ref clock, Stopwatch.Frequency * 4);
        check(await watch == wake && calls == 2 && owners == 0, "resume arms a fresh listener after the settle gate");
        int resumes = 0;
        var modernStandby = gate.ListenAsync(async token =>
        {
            if (++resumes == 1) await Task.Delay(Timeout.Infinite, token);
            return wake;
        }, timeout.Token);
        gate.Resume();
        Interlocked.Add(ref clock, Stopwatch.Frequency * 4);
        check(await modernStandby == wake && resumes == 2, "resume-only power event also replaces a silent watcher");
        using var pause = new CancellationTokenSource();
        var pending = gate.ListenAsync(async token => { await Task.Delay(Timeout.Infinite, token); return wake; }, pause.Token);
        pause.Cancel();
        try { await pending; check(false, "manual pause must cancel listening"); }
        catch (OperationCanceledException) { check(pending.IsCanceled, "pause is not an automatic watcher restart"); }
    }
}
