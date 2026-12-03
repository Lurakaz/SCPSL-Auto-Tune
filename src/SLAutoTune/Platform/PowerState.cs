namespace SLAutoTune.Platform;

/// <summary>
/// Mains or battery power, and battery saver: Windows lowers CPU and GPU clocks on battery and further with battery
/// saver, so runs measured in different power states can't be compared.
/// </summary>
public sealed record PowerState(bool OnBattery, bool BatterySaver)
{
    /// <summary>The current state, or null when Windows doesn't report it.</summary>
    public static PowerState? Read()
    {
        try
        {
            if (!Native.GetSystemPowerStatus(out var s)) return null;
            bool hasBattery = s.BatteryFlag != 128 && s.BatteryFlag != 255;
            return new PowerState(hasBattery && s.ACLineStatus == 0, s.SystemStatusFlag == 1);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public string Words => OnBattery ? BatterySaver ? "on battery with battery saver on" : "on battery" : BatterySaver ? "with battery saver on" : "on mains power";
}
