using Y700Switch2V60Viiper;

namespace Pro2WirelessExperiment;

public sealed partial class ExperimentSession
{
    // Display paths read cached state only, never the producer's consuming queue.
    internal IGamepadInputSource? LiveInput => inputPaused || radioEnded ? null : source;
    internal long AcceptedFeedback => Interlocked.Read(ref rumblePackets);
    internal long RejectedFeedback => Interlocked.Read(ref rumbleFailures);

    internal void ApplyDeadzones(StickDeadzoneSettings settings)
    {
        if (source is Pro2BleInputSource ble) ble.SetStickDeadzones(settings);
        else PhysicalSource?.SetDeadzones(settings);
    }
}
