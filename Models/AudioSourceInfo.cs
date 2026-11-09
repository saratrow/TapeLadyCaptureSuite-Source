namespace TapeLadyCaptureSuite.Models;

internal enum AudioSourceKind
{
    None,
    WindowsDevice,
    VideoDevicePin
}

internal sealed record AudioSourceInfo(
    AudioSourceKind Kind,
    string DisplayName,
    string DeviceName,
    string? PinName = null)
{
    public override string ToString() => DisplayName;
}

internal sealed record AudioSourcePreference(
    AudioSourceKind Kind,
    string DeviceName,
    string? PinName)
{
    public static AudioSourcePreference From(AudioSourceInfo source) => new(
        source.Kind,
        source.DeviceName,
        source.PinName);

    public bool Matches(AudioSourceInfo source) =>
        Kind == source.Kind &&
        string.Equals(DeviceName, source.DeviceName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(PinName, source.PinName, StringComparison.OrdinalIgnoreCase);
}
