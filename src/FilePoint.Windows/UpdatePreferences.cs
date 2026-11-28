using System;
using System.IO;
using System.Text.Json;

namespace FilePoint.Windows;

internal sealed class UpdatePreferences
{
    internal bool AutomaticChecks { get; private set; } = true;
    internal DateTimeOffset? LastChecked { get; private set; }
    private readonly string path;

    internal UpdatePreferences(string? path = null)
    {
        this.path = path ?? Path.Combine(ExplorerIntegration.DataPath, "updates.json");
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(this.path));
            if (saved is not null)
            {
                AutomaticChecks = saved.AutomaticChecks;
                LastChecked = saved.LastChecked;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal void Configure(bool enabled)
    {
        Save(new(enabled, LastChecked));
        AutomaticChecks = enabled;
    }

    internal void Checked()
    {
        LastChecked = DateTimeOffset.Now;
        // A read-only settings folder must not turn a successful check into a failure.
        try { Save(new(AutomaticChecks, LastChecked)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Saved(bool AutomaticChecks, DateTimeOffset? LastChecked);

    private void Save(Saved value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, overwrite: true);
    }
}
