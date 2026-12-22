using System.IO;
using XXB.Windows.Storage;

namespace XXB.Desktop.ChildSession;

internal sealed class ChildSessionDataStore
{
    private const string PreferencesFile = "config/child-session.json";
    private static readonly string[] UserFiles =
    [
        "config/settings.json",
        "config/creature-catalog.json",
        "config/legacy-templates.json",
        "config/preview.json",
        "stats/creatures.json"
    ];
    private readonly PortableStore parentStore;
    private readonly PortableStore childStore;

    public ChildSessionDataStore(string parentDataDirectory)
    {
        var fullDataDirectory = Path.GetFullPath(parentDataDirectory);
        var parentRoot = Directory.GetParent(fullDataDirectory)?.FullName
            ?? throw new ArgumentException("PP Auto Fish 数据目录无效。", nameof(parentDataDirectory));
        parentStore = new PortableStore(parentRoot);
        ChildDataRoot = Path.Combine(fullDataDirectory, "child-session");
        childStore = new PortableStore(ChildDataRoot);
    }

    public string ChildDataRoot { get; }

    public string? SelectedExecutablePath => ReadPreferences().ExecutablePath;

    public bool ChildControlCommunicationEnabled => ReadPreferences().ChildControlCommunicationEnabled;

    public ChildSessionResolution SelectedResolution
    {
        get
        {
            var preferences = ReadPreferences();
            return ChildSessionResolution.FromSize(preferences.DesktopWidth, preferences.DesktopHeight);
        }
    }

    public void SaveSelectedExecutablePath(string executablePath)
    {
        var preferences = ReadPreferences();
        preferences.ExecutablePath = Path.GetFullPath(executablePath);
        parentStore.Write(PreferencesFile, preferences);
    }

    public void SaveSelectedResolution(ChildSessionResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        var preferences = ReadPreferences();
        preferences.DesktopWidth = resolution.Width;
        preferences.DesktopHeight = resolution.Height;
        parentStore.Write(PreferencesFile, preferences);
    }

    public void SaveChildControlCommunicationEnabled(bool enabled)
    {
        var preferences = ReadPreferences();
        preferences.ChildControlCommunicationEnabled = enabled;
        parentStore.Write(PreferencesFile, preferences);
    }

    public string PrepareChildStore()
    {
        foreach (var relativePath in UserFiles)
            CopyFromParent(relativePath);

        CopyDirectoryFromParent("fishing-images");
        return ChildDataRoot;
    }

    private void CopyDirectoryFromParent(string relativeDirectory)
    {
        var sourceDirectory = Path.Combine(parentStore.DataDirectory, relativeDirectory);
        if (!Directory.Exists(sourceDirectory))
            return;

        foreach (var source in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(parentStore.DataDirectory, source);
            CopyFromParent(relativePath);
        }
    }

    private void CopyFromParent(string relativePath)
    {
        var source = Path.Combine(parentStore.DataDirectory, relativePath);
        var destination = Path.Combine(childStore.DataDirectory, relativePath);
        if (!File.Exists(source))
            return;
        if (File.Exists(destination))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            try
            {
                File.Move(temporary, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private Preferences ReadPreferences()
    {
        try
        {
            return parentStore.Read<Preferences>(PreferencesFile) ?? new Preferences();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new Preferences();
        }
    }

    private sealed class Preferences
    {
        public Preferences()
        {
        }

        public string? ExecutablePath { get; set; }

        public bool ChildControlCommunicationEnabled { get; set; } = true;

        public int DesktopWidth { get; set; } = ChildSessionResolution.Default.Width;

        public int DesktopHeight { get; set; } = ChildSessionResolution.Default.Height;
    }
}

internal sealed record ChildSessionResolution(string Label, int Width, int Height)
{
    public static IReadOnlyList<ChildSessionResolution> Presets { get; } = Array.AsReadOnly(
        new ChildSessionResolution[]
        {
            new("1280 × 720", 1280, 720),
            new("1600 × 900", 1600, 900),
            new("1920 × 1080", 1920, 1080),
            new("2560 × 1440", 2560, 1440)
        });

    public static ChildSessionResolution Default => Presets[2];

    public static ChildSessionResolution FromSize(int width, int height) =>
        Presets.FirstOrDefault(resolution => resolution.Width == width && resolution.Height == height)
        ?? Default;
}
