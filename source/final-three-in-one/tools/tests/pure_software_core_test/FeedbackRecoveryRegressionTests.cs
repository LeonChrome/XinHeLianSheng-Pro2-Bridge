using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Y700Switch2V60Viiper;

internal static class FeedbackRecoveryRegressionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Session = typeof(ViiperBridgeSession);
    private enum Race { InputRecovering, RetiredDuringMapping, PartialRead }

    public static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var race in Enum.GetValues<Race>())
            await RunCaseAsync(race, check).ConfigureAwait(false);
    }

    // Real feedback loop and localhost TCP framing. Only the output sink and
    // peer are fakes. Never start a USB/IP session or probe a physical device.
    private static async Task RunCaseAsync(Race race, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var firstClient = new TcpClient(AddressFamily.InterNetwork);
        await firstClient.ConnectAsync(endpoint.Address, endpoint.Port, token).ConfigureAwait(false);
        using var firstHost = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
        var first = new ViiperDeviceStream(firstClient, firstClient.GetStream());
        var sink = new Probe();
        await using var session = new ViiperBridgeSession(new("127.0.0.1", endpoint.Port),
            ViiperDeviceProfile.DualSenseLike, sink, outputSink: sink);
        var device = Session.GetField("device", Private)!;
        void Bind(ViiperDeviceStream value) => Session.GetMethod("SetStream", Private)!.Invoke(session, [value]);
        Bind(first);
        using var firstReleased = new ManualResetEventSlim();
        using var stopped = new ManualResetEventSlim();
        var atBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.Log = line =>
        {
            if (line.StartsWith("[HAPTIC_STOP]")) stopped.Set();
            if (race == Race.InputRecovering && line.StartsWith("[VIIPER] input stream interrupted:"))
            {
                // The real recovery method has cleared stream but hasn't disposed
                // the old socket. Resume the reader precisely in that interval.
                firstReleased.Set();
                stopped.Wait(token);
            }
            if ((race == Race.InputRecovering && line.StartsWith("[PRO2_OUTPUT] queued ") && line.Contains("count=1")) ||
                (race == Race.RetiredDuringMapping && line.StartsWith("[HOST_OUTPUT]") && line.Contains("small=101 ")))
            {
                atBoundary.TrySetResult();
                firstReleased.Wait(token);
            }
        };
        var feedback = (Task)Session.GetMethod("FeedbackLoopAsync", Private)!.Invoke(session, [token])!;
        try
        {
            await firstHost.GetStream().WriteAsync(Hid(100), token).ConfigureAwait(false);
            await sink.Ordinary.Task.WaitAsync(token).ConfigureAwait(false);
            if (race == Race.InputRecovering)
            {
                await atBoundary.Task.WaitAsync(token).ConfigureAwait(false);
                device.SetValue(session, new ViiperDevice(1, "2", "054c", "0ce6", "dualsensehaptic"));
                var recovered = (Task<bool>)Session.GetMethod("RecoverStreamAsync", Private)!
                    .Invoke(session, ["input", first, new IOException("test interruption"), token])!;
                check(await recovered.ConfigureAwait(false), "input reopened the API stream");
            }
            else
            {
                using var replacementTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                var replacement = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await replacement.ConnectAsync(endpoint.Address, endpoint.Port, replacementTimeout.Token).ConfigureAwait(false);
                    if (race == Race.RetiredDuringMapping)
                    {
                        await firstHost.GetStream().WriteAsync(Hid(101), token).ConfigureAwait(false);
                        await atBoundary.Task.WaitAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        // The first socket stays open with a partial report.
                        // A read wrongly reused for the next socket never finishes.
                        await firstHost.GetStream().WriteAsync(Hid(102).AsMemory(0, 17), token).ConfigureAwait(false);
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                    Bind(new ViiperDeviceStream(replacement, replacement.GetStream()));
                    firstReleased.Set();
                }
                catch { replacement.Dispose(); throw; }
            }

            using var secondHost = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            // No HID command to re-enable PCM. The previous connection selected
            // ordinary rumble, but that selection must not mute this connection.
            await secondHost.GetStream().WriteAsync(Pcm(), token).ConfigureAwait(false);
            await sink.Hd.Task.WaitAsync(token).ConfigureAwait(false);
            var firstThree = sink.Packets.Take(3).ToArray();
            check(firstThree.Length == 3 && firstThree[0] is { Active: true, Source: "dualsense-ordinary" } &&
                firstThree[1] is { Active: false, Source: "dualsense-feedback-stream-lost-stop" } &&
                firstThree[2] is { Active: true, Source: "dualsense-hd-audio" },
                $"{race}: stop old motors before fresh PCM and discard stale HID");
            check(!feedback.IsCompleted, $"{race}: feedback consumer survived stream replacement");
            timeout.Cancel();
        }
        finally
        {
            // The fake device identifies the loopback stream for recovery only.
            // It must never be passed to the session's USB/IP cleanup routine.
            device.SetValue(session, null);
            firstReleased.Set();
            timeout.Cancel();
            try { await feedback.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static byte[] Hid(byte weak)
    {
        var wire = new byte[DualSenseHapticFrame.WireSize];
        wire[0] = (byte)DualSenseHapticFrameKind.HidOutput;
        wire[1] = 48;
        wire[4] = 2;
        wire[5] = 3;
        wire[7] = weak;
        wire[8] = 150;
        return wire;
    }

    private static byte[] Pcm()
    {
        var frames = new byte[DualSenseHapticFrame.WireSize * 80];
        for (int i = 0; i < 80; ++i)
        {
            var frame = frames.AsSpan(i * DualSenseHapticFrame.WireSize, DualSenseHapticFrame.WireSize);
            frame[0] = (byte)DualSenseHapticFrameKind.AudioPcm;
            BinaryPrimitives.WriteUInt16LittleEndian(frame[1..], 384);
            for (int j = 0; j < 48; ++j)
                BinaryPrimitives.WriteInt16LittleEndian(frame[(8 + 8 * j)..],
                    (short)(12000 * Math.Sin(2 * Math.PI * 160 * (48 * i + j) / 48000)));
        }
        return frames;
    }

    private sealed class Probe : IGamepadOutputSink, IProgress<string>
    {
        public readonly ConcurrentQueue<Pro2OutputPacket> Packets = new();
        public readonly TaskCompletionSource Ordinary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Hd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<string>? Log;
        public void Report(string value) => Log?.Invoke(value);
        public bool IsOutputReady => true;
        public bool TryWriteOutputReport(ReadOnlySpan<byte> report, out string error) { error = ""; return true; }
        public bool TryWriteOutputPacket(Pro2OutputPacket packet, out string error)
        {
            error = "";
            Packets.Enqueue(packet);
            if (packet is { Active: true, Source: "dualsense-ordinary" }) Ordinary.TrySetResult();
            if (packet is { Active: true, Source: "dualsense-hd-audio" }) Hd.TrySetResult();
            return true;
        }
    }
}
