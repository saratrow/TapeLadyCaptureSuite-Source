using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal static class BlankEquipmentService
{
    public static bool MigrateLegacy(AppState state)
    {
        if (state.LegacyBlankProfilesMigrated) return false;
        var existing = state.BlankEquipmentProfiles.SelectMany(item => item.Signatures)
            .Select(item => item.Id).ToHashSet();
        foreach (BlankScreenProfile signature in state.BlankProfiles)
        {
            if (!existing.Add(signature.Id))
                throw new InvalidDataException("A legacy blank signature has a duplicate ID. No calibration was migrated.");
        }
        foreach (BlankScreenProfile signature in state.BlankProfiles)
        {
            state.BlankEquipmentProfiles.Add(new BlankEquipmentProfile
            {
                Name = signature.Name,
                VideoDevice = signature.VideoDevice,
                Input = signature.Input,
                Signatures = [CopySignature(signature)]
            });
        }
        state.LegacyBlankProfilesMigrated = true;
        return true;
    }

    public static BlankScreenProfile CopySignature(BlankScreenProfile item) => new()
    {
        Id = item.Id, Version = item.Version, Name = item.Name, VideoDevice = item.VideoDevice,
        Input = item.Input, LearnedAt = item.LearnedAt, Red = item.Red, Green = item.Green,
        Blue = item.Blue, ColorVariation = item.ColorVariation, EdgeDetail = item.EdgeDetail,
        AudioCalibration = item.AudioCalibration is null ? null : new BlankAudioCalibration
        {
            Source = item.AudioCalibration.Source, LeftPeakDb = item.AudioCalibration.LeftPeakDb,
            LeftRmsDb = item.AudioCalibration.LeftRmsDb, RightPeakDb = item.AudioCalibration.RightPeakDb,
            RightRmsDb = item.AudioCalibration.RightRmsDb
        }
    };

    public static bool Matches(BlankEquipmentProfile equipment, string videoDevice, string input) =>
        string.Equals(equipment.VideoDevice, videoDevice, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(equipment.Input, input, StringComparison.Ordinal);

    public static bool Matches(BlankEquipmentSelection selection, string videoDevice, string input, AudioSourceInfo? audio) =>
        string.Equals(selection.VideoDevice, videoDevice, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(selection.Input, input, StringComparison.Ordinal) &&
        (selection.AudioSource is null ? audio is null : audio is not null && selection.AudioSource.Matches(audio));

    public static List<BlankScreenProfile> ActiveSignatures(BlankEquipmentProfile? equipment,
        string videoDevice, string input, AudioSourceInfo? source, AudioMeasurement? audio)
    {
        if (equipment is null || !Matches(equipment, videoDevice, input)) return [];
        return equipment.Signatures
            .Where(item => item.Version == 1 &&
                string.Equals(item.VideoDevice, videoDevice, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Input, input, StringComparison.Ordinal))
            .OrderByDescending(item => BlankScreenDetection.AudioMatches(item.AudioCalibration, source, audio))
            .ThenByDescending(item => BlankScreenDetection.ValidCalibration(item.AudioCalibration) &&
                source is not null && item.AudioCalibration?.Source?.Matches(source) == true)
            .ToList();
    }

    public static void RememberSelection(List<BlankEquipmentSelection> selections, string videoDevice,
        string input, AudioSourceInfo? audio, Guid equipmentId)
    {
        selections.RemoveAll(item => Matches(item, videoDevice, input, audio));
        selections.Add(new BlankEquipmentSelection
        {
            VideoDevice = videoDevice, Input = input,
            AudioSource = audio is null ? null : AudioSourcePreference.From(audio), EquipmentId = equipmentId
        });
    }

    public static void MoveSignature(BlankEquipmentProfile source, BlankEquipmentProfile target, BlankScreenProfile signature)
    {
        if (ReferenceEquals(source, target) || !source.Signatures.Contains(signature) ||
            !Matches(target, source.VideoDevice, source.Input) ||
            target.Signatures.Any(item => item.Id == signature.Id))
            throw new InvalidOperationException("The signature cannot be moved to that equipment profile.");
        source.Signatures.Remove(signature);
        target.Signatures.Add(signature);
    }
}
