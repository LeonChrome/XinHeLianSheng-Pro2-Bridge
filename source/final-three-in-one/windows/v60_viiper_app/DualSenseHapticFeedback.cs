using System;
using System.Buffers.Binary;
using System.Diagnostics;

namespace Y700Switch2V60Viiper;

public enum DualSenseHapticFrameKind : byte
{
    HidOutput = 1,
    AudioPcm = 2
}

public readonly record struct DualSenseHapticFrame(
    DualSenseHapticFrameKind Kind,
    ReadOnlyMemory<byte> Payload)
{
    public const int WireSize = 388;
    private const int PayloadOffset = 4;
    private const int MaximumPayloadSize = 384;

    public static bool TryParse(
        ReadOnlySpan<byte> wire,
        out DualSenseHapticFrame frame,
        out string error)
    {
        frame = default;
        error = "";
        if (wire.Length != WireSize)
        {
            error = "DualSense haptic frame size must be " + WireSize;
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16LittleEndian(wire.Slice(1, 2));
        if (length < 0 || length > MaximumPayloadSize)
        {
            error = "DualSense haptic payload length is invalid: " + length;
            return false;
        }

        byte[] payload = wire.Slice(PayloadOffset, length).ToArray();
        frame = new DualSenseHapticFrame(
            (DualSenseHapticFrameKind)wire[0],
            payload);
        return true;
    }
}

public sealed class DualSenseHapticRumbleScheduler
{
    private readonly DualSenseHapticAudioProcessor audioProcessor;
    private readonly Func<long> timestamp;
    public DualSenseHapticRumbleScheduler() : this(false) { }
    public DualSenseHapticRumbleScheduler(bool qualityMode, Func<long>? timestampProvider = null)
    {
        audioProcessor = new(qualityMode);
        timestamp = timestampProvider ?? Stopwatch.GetTimestamp;
    }
    public string ConversionTelemetry => audioProcessor.ConversionTelemetry;
    private bool compatibilityMode;
    private bool modeKnown;
    private long lastAudioTicks;
    private bool hasAudioTimestamp;
    private bool nativeOutputActive;
    private bool ordinaryOutputActive;
    // Only an emulation-only motor stop (no HapticsSelect) permits returning
    // to PCM implicitly. An explicit selection stays in force on this stream.
    private bool allowAudioResume;
    private long ordinaryStopTicks;
    public bool CompatibilityMode => compatibilityMode;
    public bool HasNativeAudio { get; private set; }
    public bool NativeOutputActive => nativeOutputActive;
    public long AudioFrames { get; private set; }
    public long HidFrames { get; private set; }
    public long BlockedAudioFrames { get; private set; }
    public long BlockedActuatorFrames { get; private set; }
    public long AudioResumes { get; private set; }
    public long PreservedPartialHidUpdates { get; private set; }
    public long IdleStops { get; private set; }
    public long ForcedStops { get; private set; }
    public double AudioAgeMilliseconds => hasAudioTimestamp
        ? Math.Max(0, (timestamp() - lastAudioTicks) * 1000.0 / Stopwatch.Frequency) : -1;
    public string StateTelemetry => "host_mode=" + (compatibilityMode ? "compatibility" : "audio_haptics") +
        " pcm_frames=" + AudioFrames + " hid_frames=" + HidFrames + " blocked_pcm=" + BlockedAudioFrames +
        " pcm_age_ms=" + AudioAgeMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
        " pcm_active=" + nativeOutputActive + " ordinary_active=" + ordinaryOutputActive +
        " idle_stops=" + IdleStops + " forced_stops=" + ForcedStops +
        " partial_hid_preserved=" + PreservedPartialHidUpdates +
        " blocked_actuator_pcm=" + BlockedActuatorFrames + " pcm_resumes=" + AudioResumes +
        " pcm_resume_eligible=" + allowAudioResume;

    public bool TryStopIdle(out Pro2OutputPacket packet)
    {
        packet = default!;
        if (!nativeOutputActive || !hasAudioTimestamp || AudioAgeMilliseconds < 120)
            return false;
        IdleStops++;
        ClearOutputState();
        packet = Pro2OutputPacketMapper.BuildOrdinaryPacket(0, 0, "dualsense-hd-idle-stop");
        return true;
    }

    public bool TryStop(string source, out Pro2OutputPacket packet)
    {
        bool wasActive = nativeOutputActive || ordinaryOutputActive;
        ClearOutputState();
        packet = Pro2OutputPacketMapper.BuildOrdinaryPacket(0, 0, source);
        if (wasActive) ForcedStops++;
        return wasActive;
    }

    private void ClearOutputState()
    {
        nativeOutputActive = ordinaryOutputActive = false;
        allowAudioResume = false;
        hasAudioTimestamp = false;
        lastAudioTicks = 0;
        audioProcessor.ResetOutputState();
    }

    private static bool HasActuatorSignal(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length % 8 != 0) return false;
        for (int offset = 4; offset < pcm.Length; offset += 8)
            if (Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[offset..])) >= 64 ||
                Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[(offset + 2)..])) >= 64)
                return true;
        return false;
    }

    public bool TryProcess(
        ReadOnlySpan<byte> wire,
        out Pro2OutputPacket packet,
        out string summary,
        out string reason)
    {
        packet = default!;
        summary = "";
        reason = "";
        if (wire.Length != DualSenseHapticFrame.WireSize)
        {
            reason = "DualSense haptic frame size is invalid";
            return false;
        }
        int length = BinaryPrimitives.ReadUInt16LittleEndian(wire.Slice(1, 2));
        if (length > 384)
        {
            reason = "DualSense haptic payload length is invalid";
            return false;
        }
        ReadOnlySpan<byte> payload = wire.Slice(4, length);
        var kind = (DualSenseHapticFrameKind)wire[0];
        if (kind == DualSenseHapticFrameKind.HidOutput)
        {
            HidFrames++;
            return ProcessHid(payload, out packet, out summary, out reason);
        }
        if (kind == DualSenseHapticFrameKind.AudioPcm)
        {
            if (compatibilityMode)
            {
                bool actuators = HasActuatorSignal(payload);
                if (!allowAudioResume || ordinaryOutputActive || !actuators ||
                    Stopwatch.GetElapsedTime(ordinaryStopTicks, timestamp()).TotalMilliseconds < 120)
                {
                    BlockedAudioFrames++;
                    if (actuators) BlockedActuatorFrames++;
                    summary = "DualSense HD audio: bytes=" + payload.Length + " host_mode=compatibility";
                    reason = "HD audio blocked while DualSense compatibility vibration is selected";
                    return false;
                }
                // Drop the old PCM tail. Feed only current channel 3/4 samples
                // through the normal spectral threshold and startup window.
                ClearOutputState();
                compatibilityMode = false;
                AudioResumes++;
            }
            summary = "DualSense HD audio: bytes=" + payload.Length + " host_mode=audio_haptics";

            if (payload.Length > 0 && payload.Length % 8 == 0)
            {
                // A real PCM frame is evidence of the default audio path. A
                // later unrelated LED update must not clear its DSP history.
                modeKnown = true;
                HasNativeAudio = true;
                AudioFrames++;
                hasAudioTimestamp = true;
                lastAudioTicks = timestamp();
            }
            bool mapped = audioProcessor.TryProcess(payload, out packet, out reason);
            if (mapped) nativeOutputActive = packet.Active;
            return mapped;
        }

        summary = "DualSense haptic frame: unknown kind=" + (byte)kind;
        reason = "unknown DualSense haptic frame kind";
        return false;
    }

    private bool ProcessHid(
        ReadOnlySpan<byte> report,
        out Pro2OutputPacket packet,
        out string summary,
        out string reason)
    {
        packet = default!;
        reason = "";
        if (report.Length < 5 || report[0] != 0x02)
        {
            summary = "DualSense HID output: invalid";
            reason = "DualSense HID output report is too short or has the wrong report id";
            return false;
        }

        ReadOnlySpan<byte> payload = report.Slice(1);
        byte validFlag0 = payload[0];
        byte validFlag1 = payload[1];
        byte validFlag2 = payload.Length > 38 ? payload[38] : (byte)0;
        byte weak = payload[2];
        byte strong = payload[3];
        bool compatibilityV1 = (validFlag0 & 0x01) != 0;
        bool hapticsSelect = (validFlag0 & 0x02) != 0;
        bool compatibilityV2 = (validFlag2 & 0x04) != 0;
        bool selectedCompatibility =
            hapticsSelect || compatibilityV1 || compatibilityV2;
        // These are independent controls, not an instruction to reset the
        // currently selected vibration mode. Linux hid-playstation and the
        // Microsoft GameInput DualSense helper send such partial LED/mic/
        // trigger reports with no vibration bits and zero motor fields.
        // Keep all-zero output semantics unchanged: SDL deliberately clears
        // the emulated-rumble bits to restore audio haptics / stop rumble.
        // Headphone, speaker and mic gain bits (0x10/20/40) may accompany
        // LED or trigger updates. Do not treat them as a motor release.
        bool unrelatedPartialUpdate = !selectedCompatibility &&
            (validFlag0 | validFlag1 | validFlag2) != 0 &&
            (validFlag0 & ~0x7c) == 0 && (validFlag1 & ~0x1d) == 0 &&
            (validFlag2 & ~0x03) == 0;
        if (unrelatedPartialUpdate)
        {
            PreservedPartialHidUpdates++;
            summary = "DualSense HID output: host_mode=" +
                (compatibilityMode ? "compatibility" : "audio_haptics") +
                " haptic_update=partial_preserved flag0=0x" + validFlag0.ToString("X2") +
                " flag1=0x" + validFlag1.ToString("X2") + " flag2=0x" + validFlag2.ToString("X2");
            reason = "non-vibration HID update preserves the current haptic state";
            return false;
        }
        bool modeChanged = !modeKnown || compatibilityMode != selectedCompatibility;
        compatibilityMode = selectedCompatibility;
        modeKnown = true;
        if (modeChanged)
        {
            ClearOutputState();
        }
        summary =
            "DualSense HID output: host_mode=" +
            (compatibilityMode ? "compatibility" : "audio_haptics") +
            " small=" + weak +
            " large=" + strong +
            " haptic_update=explicit_mode" +
            " flag0=0x" + validFlag0.ToString("X2") +
            " flag1=0x" + validFlag1.ToString("X2") +
            " flag2=0x" + validFlag2.ToString("X2");

        if (compatibilityMode)
        {
            packet = Pro2OutputPacketMapper.BuildOrdinaryPacket(
                weak,
                strong,
                "dualsense-ordinary");
            ordinaryOutputActive = packet.Active;
            allowAudioResume = !hapticsSelect && weak == 0 && strong == 0;
            if (allowAudioResume) ordinaryStopTicks = timestamp();
            return true;
        }

        if (modeChanged)
        {
            audioProcessor.ResetOutputState();
            packet = Pro2OutputPacketMapper.BuildOrdinaryPacket(
                0,
                0,
                "dualsense-hd-transition-stop");
            return true;
        }

        reason = "ordinary motor bytes ignored while DualSense audio haptics is selected";
        return false;
    }
}

public sealed class DualSenseHapticAudioProcessor
{
    private readonly Pro2QualityHapticProcessor? qualityProcessor;
    public DualSenseHapticAudioProcessor() : this(false) { }
    public DualSenseHapticAudioProcessor(bool qualityMode) => qualityProcessor = qualityMode ? new() : null;
    public string ConversionTelemetry => qualityProcessor?.Telemetry ?? "processor=legacy_goertzel";
    private const int Channels = 4;
    private const int BytesPerSample = 2;
    private const int FrameBytes = Channels * BytesPerSample;
    private const int DownsampleFactor = 16;
    private const int SpectralRate = 3000;
    private const int SpectralWindow = 64;
    private const int SpectralHop = 36;
    private const int LowBinMin = 2;
    private const int LowBinMax = 5;
    private const int HighBinMin = 6;
    private const int HighBinMax = 13;
    private const int ActivityEnvelopeThreshold = 512;
    private const int ActivityPeakThreshold = 2048;
    private const int SilenceFramesBeforeStop = 48000 * 80 / 1000;
    private const int SafeMaximumAmplitude = 29000;
    private static readonly double[] Coefficients = BuildCoefficients();

    private static double[] BuildCoefficients()
    {
        var values = new double[SpectralWindow];
        for (int i = 0; i < values.Length; i++)
            values[i] = 2 * Math.Cos(2 * Math.PI * i / SpectralWindow);
        return values;
    }

    private readonly short[] spectralLeft = new short[SpectralWindow];
    private readonly short[] spectralRight = new short[SpectralWindow];
    private int spectralCount;
    private int downsampleSumLeft;
    private int downsampleSumRight;
    private int downsampleCount;
    private int envelopeLeft;
    private int envelopeRight;
    private int silenceFrames;
    private bool outputActive;

    public void ResetOutputState()
    {
        qualityProcessor?.Reset();
        outputActive = false;
        silenceFrames = 0;
        spectralCount = downsampleCount = 0;
        downsampleSumLeft = downsampleSumRight = 0;
        envelopeLeft = envelopeRight = 0;
        Array.Clear(spectralLeft);
        Array.Clear(spectralRight);
    }

    public bool TryProcess(
        ReadOnlySpan<byte> pcm,
        out Pro2OutputPacket packet,
        out string reason)
    {
        if (qualityProcessor != null) return qualityProcessor.TryProcess(pcm, out packet, out reason);
        packet = default!;
        reason = "";
        int frames = pcm.Length / FrameBytes;
        if (frames == 0 || pcm.Length % FrameBytes != 0)
        {
            reason = "DualSense HD audio packet has no complete 4-channel PCM frame";
            return false;
        }

        long sumAbsLeft = 0;
        long sumAbsRight = 0;
        int peakLeft = 0;
        int peakRight = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * FrameBytes;
            int absLeft = Absolute(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(offset + 4, 2)));
            int absRight = Absolute(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(offset + 6, 2)));
            sumAbsLeft += absLeft;
            sumAbsRight += absRight;
            peakLeft = Math.Max(peakLeft, absLeft);
            peakRight = Math.Max(peakRight, absRight);
        }

        bool spectralReady = false;
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * FrameBytes;
            // DualSense channels 3/4 are the actuator pair. Channels 1/2 are
            // ordinary audio and must never be promoted to haptics.
            short left = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(offset + 4, 2));
            short right = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(offset + 6, 2));
            downsampleSumLeft += left;
            downsampleSumRight += right;
            downsampleCount++;
            if (downsampleCount < DownsampleFactor)
            {
                continue;
            }

            if (spectralCount < SpectralWindow)
            {
                spectralLeft[spectralCount] =
                    (short)(downsampleSumLeft / DownsampleFactor);
                spectralRight[spectralCount] =
                    (short)(downsampleSumRight / DownsampleFactor);
                spectralCount++;
            }
            downsampleSumLeft = 0;
            downsampleSumRight = 0;
            downsampleCount = 0;
            spectralReady |= spectralCount == SpectralWindow;
        }

        int meanLeft = (int)(sumAbsLeft / frames);
        int meanRight = (int)(sumAbsRight / frames);
        envelopeLeft = SmoothEnvelope(envelopeLeft, meanLeft);
        envelopeRight = SmoothEnvelope(envelopeRight, meanRight);
        bool activity = HasActivity(envelopeLeft, envelopeRight, peakLeft, peakRight);
        bool rawActivity = HasActivity(meanLeft, meanRight, peakLeft, peakRight);
        silenceFrames = rawActivity ? 0 : Math.Min(SilenceFramesBeforeStop, silenceFrames + frames);
        if (outputActive && silenceFrames >= SilenceFramesBeforeStop)
        {
            ResetOutputState();
            packet = Pro2OutputPacketMapper.BuildOrdinaryPacket(0, 0, "dualsense-hd-silence");
            return true;
        }
        if (!activity)
        {
            reason = "DualSense HD audio is silent";
            return false;
        }

        if (!spectralReady)
        {
            reason = "DualSense HD spectral window is accumulating";
            return false;
        }

        (ushort lowFrequencyLeft, ushort lowRmsLeft) =
            AnalyzeBand(spectralLeft, LowBinMin, LowBinMax, 160);
        (ushort highFrequencyLeft, ushort highRmsLeft) =
            AnalyzeBand(spectralLeft, HighBinMin, HighBinMax, 320);
        (ushort lowFrequencyRight, ushort lowRmsRight) =
            AnalyzeBand(spectralRight, LowBinMin, LowBinMax, 160);
        (ushort highFrequencyRight, ushort highRmsRight) =
            AnalyzeBand(spectralRight, HighBinMin, HighBinMax, 320);

        ShiftSpectralWindow(spectralLeft);
        ShiftSpectralWindow(spectralRight);
        spectralCount = SpectralWindow - SpectralHop;

        ushort lowAmplitudeLeft = MapSpectralAmplitude(lowRmsLeft);
        ushort highAmplitudeLeft = MapSpectralAmplitude(highRmsLeft);
        ushort lowAmplitudeRight = MapSpectralAmplitude(lowRmsRight);
        ushort highAmplitudeRight = MapSpectralAmplitude(highRmsRight);
        if (lowAmplitudeLeft == 0 &&
            highAmplitudeLeft == 0 &&
            lowAmplitudeRight == 0 &&
            highAmplitudeRight == 0)
        {
            reason = "DualSense HD spectral energy is below the physical threshold";
            return false;
        }

        outputActive = true;
        packet = Pro2OutputPacketMapper.BuildRaw02Packet(
            ClampFrequency(lowFrequencyLeft, 70, 300),
            lowAmplitudeLeft,
            ClampFrequency(highFrequencyLeft, 250, 550),
            highAmplitudeLeft,
            ClampFrequency(lowFrequencyRight, 70, 300),
            lowAmplitudeRight,
            ClampFrequency(highFrequencyRight, 250, 550),
            highAmplitudeRight,
            "dualsense-hd-audio");
        return true;
    }

    private static (ushort Frequency, ushort Rms) AnalyzeBand(
        short[] samples,
        int minimumBin,
        int maximumBin,
        ushort fallbackFrequency)
    {
        double bandPower = 0;
        double peakPower = 0;
        int peakBin = 0;
        for (int bin = minimumBin; bin <= maximumBin; bin++)
        {
            double coefficient = Coefficients[bin];
            double first = 0;
            double second = 0;
            for (int i = 0; i < SpectralWindow; i++)
            {
                double current = samples[i] / 16.0 + coefficient * first - second;
                second = first;
                first = current;
            }
            double power =
                first * first +
                second * second -
                coefficient * first * second;
            power = Math.Max(0, power);
            bandPower += power;
            if (power > peakPower)
            {
                peakPower = power;
                peakBin = bin;
            }
        }

        if (peakBin == 0 || bandPower <= 0)
        {
            return (fallbackFrequency, 0);
        }

        double rms = Math.Sqrt(bandPower * 2.0) / SpectralWindow * 16.0;
        return (
            (ushort)Math.Round(peakBin * SpectralRate / (double)SpectralWindow),
            (ushort)Math.Clamp(Math.Round(rms), 0, ushort.MaxValue));
    }

    private static ushort MapSpectralAmplitude(ushort rms)
    {
        double mapped = rms / 16384.0 * SafeMaximumAmplitude;
        return (ushort)Math.Clamp(Math.Round(mapped), 0, SafeMaximumAmplitude);
    }

    private static void ShiftSpectralWindow(short[] samples)
    {
        Array.Copy(
            samples,
            SpectralHop,
            samples,
            0,
            SpectralWindow - SpectralHop);
    }

    private static int SmoothEnvelope(int previous, int value)
    {
        return value > previous
            ? (previous * 2 + value * 6 + 4) / 8
            : (previous * 7 + value + 4) / 8;
    }

    private static bool HasActivity(
        int leftEnvelope,
        int rightEnvelope,
        int leftPeak,
        int rightPeak)
    {
        return leftEnvelope >= ActivityEnvelopeThreshold ||
               rightEnvelope >= ActivityEnvelopeThreshold ||
               leftPeak >= ActivityPeakThreshold ||
               rightPeak >= ActivityPeakThreshold;
    }

    private static int Absolute(short value)
    {
        return value == short.MinValue ? 32768 : Math.Abs(value);
    }

    private static ushort ClampFrequency(ushort value, ushort minimum, ushort maximum)
        => Pro2RumbleFrequencyPolicy.FromEstimatedHz(value,minimum,maximum);
}
