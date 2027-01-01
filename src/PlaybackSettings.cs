namespace BTPlayer;

internal enum OpenCorrection
{
    None,
    InitialWarmup,
    Refresh,
    Reconnect
}

internal sealed record PlaybackSettings(
    bool AutoPlayOnDeviceConnected = false,
    bool CompatibilityReopenOnOpen = false,
    bool LowLatency = true,
    bool KeepUsbOutputReady = true,
    bool ShowOutputPeriod = true,
    bool PrioritizeAudioWithXbox = false)
{
    public static PlaybackSettings Parse(IEnumerable<string> lines)
    {
        var settings = new PlaybackSettings();
        foreach (string line in lines)
        {
            int separator = line.IndexOf('=');
            if (separator <= 0 || !bool.TryParse(line.AsSpan(separator + 1).Trim(), out bool value))
            {
                continue;
            }

            string key = line[..separator].Trim();
            if (key.Equals(nameof(LowLatency), StringComparison.OrdinalIgnoreCase))
                settings = settings with { LowLatency = value };
            else if (key.Equals(nameof(KeepUsbOutputReady), StringComparison.OrdinalIgnoreCase))
                settings = settings with { KeepUsbOutputReady = value };
            else if (key.Equals(nameof(ShowOutputPeriod), StringComparison.OrdinalIgnoreCase))
                settings = settings with { ShowOutputPeriod = value };
            else if (key.Equals(nameof(PrioritizeAudioWithXbox), StringComparison.OrdinalIgnoreCase))
                settings = settings with { PrioritizeAudioWithXbox = value };
            else if (key.Equals(nameof(AutoPlayOnDeviceConnected), StringComparison.OrdinalIgnoreCase))
                settings = settings with { AutoPlayOnDeviceConnected = value };
            else if (key.Equals(nameof(CompatibilityReopenOnOpen), StringComparison.OrdinalIgnoreCase))
                settings = settings with { CompatibilityReopenOnOpen = value };
        }
        return settings;
    }

    public string[] ToLines() =>
    [
        $"{nameof(AutoPlayOnDeviceConnected)}={AutoPlayOnDeviceConnected}",
        $"{nameof(CompatibilityReopenOnOpen)}={CompatibilityReopenOnOpen}",
        $"{nameof(LowLatency)}={LowLatency}",
        $"{nameof(KeepUsbOutputReady)}={KeepUsbOutputReady}",
        $"{nameof(ShowOutputPeriod)}={ShowOutputPeriod}",
        $"{nameof(PrioritizeAudioWithXbox)}={PrioritizeAudioWithXbox}"
    ];

    // Compatibility is for silence on initial open. A manual resync can still
    // use immediate handover with the existing, bounded fallback.
    public bool PreferFastResync(bool diagnostics) => LowLatency && !diagnostics;

    public static bool IsXboxController(string name) =>
        name.Contains("Xbox", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("Controller", StringComparison.OrdinalIgnoreCase) || name.Contains("コントローラー"));

    public bool ShouldAdjustXbox(bool opened, bool diagnostics) =>
        PrioritizeAudioWithXbox && opened && !diagnostics;

    public bool ShouldPrewarm(bool diagnostics) => LowLatency && KeepUsbOutputReady && !diagnostics;

    // Use a positive identification. Never keep an arbitrary headset, HDMI
    // display or virtual cable awake just because its period is fixed.
    public static bool IsUsbOutput(string name) =>
        name.Contains("USB", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase);

    public OpenCorrection GetCorrection(string name, bool diagnostics, bool wirelessController, bool afterResync)
    {
        if (diagnostics || wirelessController || (LowLatency && (!CompatibilityReopenOnOpen || afterResync)))
            return OpenCorrection.None;

        bool Matches(string text) => name.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (afterResync || Matches("iPhone") || Matches("iPad") || Matches("iPod") || Matches("iOS"))
            return OpenCorrection.Refresh;

        if (CompatibilityReopenOnOpen || Matches("XDP") || Matches("DP-X") || Matches("ONKYO") ||
            Matches("Pioneer") || Matches("Digital Audio Player") || Matches("DAP"))
            return OpenCorrection.Reconnect;

        return OpenCorrection.InitialWarmup;
    }
}
