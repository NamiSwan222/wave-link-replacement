using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace WaveFix;

/// <summary>Plugins on what you hear: the whole output device, and per app. Saved in settings.json.</summary>
public sealed class HeadphoneSettings
{
    [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }

    /// <summary>The output device (Windows endpoint ID) WaveFix's engine is on; null = not chosen yet.</summary>
    public string? DeviceId { get; set; }
    /// <summary>On everything going to the device, after Windows mixes the apps, top to bottom.</summary>
    public ObservableCollection<PluginEntry> Plugins { get; set; } = new();
    /// <summary>Apps with their own plugins (on their sound only, before it's mixed).</summary>
    public ObservableCollection<HeadphoneApp> Apps { get; set; } = new();
}

/// <summary>One app with its own plugins, recognised by its program name (e.g. spotify).</summary>
public sealed class HeadphoneApp : Observable
{
    [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }

    /// <summary>Program name without .exe, lower case (what Windows calls the process).</summary>
    public string Exe { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The program's path when known (for its icon).</summary>
    public string? Path { get; set; }

    bool _enabled = true;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    public ObservableCollection<PluginEntry> Plugins { get; set; } = new();

    // ---- For the page only (not saved) ----
    string _status = "";
    [JsonIgnore] public string StatusText { get => _status; set => Set(ref _status, value); }
    [JsonIgnore] public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    System.Windows.Media.ImageSource? _icon;
    [JsonIgnore] public System.Windows.Media.ImageSource? Icon { get => _icon; set { if (Set(ref _icon, value)) Raise(nameof(InitialVisibility)); } }
    [JsonIgnore] public System.Windows.Visibility InitialVisibility => _icon == null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    bool _empty = true;
    [JsonIgnore] public bool NoPlugins { get => _empty; set => Set(ref _empty, value); }
}
