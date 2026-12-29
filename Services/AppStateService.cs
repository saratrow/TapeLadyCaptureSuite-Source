using System.Text.Json;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal static class AppStateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static string StateFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TapeLady",
        "CaptureSuite");

    private static string StatePath => Path.Combine(StateFolder, "state.json");

    public static AppState Load() => Load(StatePath);

    internal static AppState Load(string statePath)
    {
        if (!File.Exists(statePath))
        {
            return new AppState();
        }
        return JsonSerializer.Deserialize<AppState>(File.ReadAllText(statePath), JsonOptions)
               ?? throw new InvalidDataException("The saved application state is empty.");
    }

    public static void Save(AppState state) => Save(state, StatePath);

    internal static void Save(AppState state, string statePath)
    {
        string folder = Path.GetDirectoryName(statePath)
            ?? throw new InvalidOperationException("The state directory is invalid.");
        Directory.CreateDirectory(folder);
        var temporaryPath = statePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(temporaryPath, statePath, true);
    }
}
