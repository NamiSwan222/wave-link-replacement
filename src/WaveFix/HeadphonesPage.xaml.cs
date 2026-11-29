using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace WaveFix;

/// <summary>
/// The Headphones page: WaveFix's engine on an output device, with plugins on everything you hear
/// and per app (see <see cref="StreamMatcher"/> for how an app's sound is found).
/// </summary>
public partial class HeadphonesPage : UserControl
{
    /// <summary>Opens a plugin's own window (in its own process); changed runs after each change.</summary>
    public delegate void OpenSettings(string dll, string title, Func<PluginState?> get, Action<PluginState?> set, Action changed);

    /// <summary>An entry in the add-a-plugin or add-an-app lists.</summary>
    public sealed record Choice(string Label, string Note, object Value);
    sealed record AppCandidate(string Exe, string Name, string? Path);
    const string PickFile = "pick-file", PickProgram = "pick-program";

    AppSettings _s = null!;
    HeadphoneSettings H => _s.Headphones;
    Action _save = () => { };
    OpenSettings _open = (_, _, _, _, _) => { };
    readonly StreamMatcher _matcher = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>Where a plugin picked in the device list goes (the device's list, or an app).</summary>
    object? _pluginTarget;
    bool _loading = true, _busy;

    public HeadphonesPage()
    {
        InitializeComponent();
    }

    public void Init(AppSettings settings, Action save, OpenSettings open)
    {
        _s = settings; _save = save; _open = open;
        DevicePlugins.ItemsSource = H.Plugins;
        AppList.ItemsSource = H.Apps;
        foreach (var app in H.Apps) LoadIcon(app);
        LoadDevices();
        _loading = false;
        _matcher.Changed += () => Dispatcher.BeginInvoke(RefreshStatus);
        _timer.Tick += (_, _) => { if (IsVisible) RefreshStatus(); };
        _timer.Start();
        Application.Current.Exit += (_, _) => _matcher.Dispose();
        Apply(save: false);
        RefreshStatus();
    }

    // ---------- Device ----------

    string? DeviceId => (DeviceBox.SelectedItem as DeviceChoice)?.Id;

    void LoadDevices()
    {
        DeviceBox.Items.Clear();
        try
        {
            using var e = new MMDeviceEnumerator();
            string? def = null;
            try { def = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                DeviceBox.Items.Add(new DeviceChoice(d.ID, d.ID == def ? $"{d.FriendlyName} (default)" : d.FriendlyName));
            var want = H.DeviceId ?? def;
            DeviceBox.SelectedItem = DeviceBox.Items.Cast<DeviceChoice>().FirstOrDefault(c => c.Id == want) ?? DeviceBox.Items.Cast<DeviceChoice>().FirstOrDefault();
        }
        catch { }
    }

    void DeviceBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DeviceId == null || DeviceId == H.DeviceId) return;
        H.DeviceId = DeviceId;
        ChangeLog.Write($"Headphones: device {(DeviceBox.SelectedItem as DeviceChoice)?.Name}");
        Apply();
        RefreshStatus();
    }

    async void Setup_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceId is not { } id || _busy) return;
        H.DeviceId = id;
        await RunSetup(id, undo: false);
    }

    async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceId is not { } id || _busy) return;
        if (MessageBox.Show(Window.GetWindow(this), "Take WaveFix's engine off these headphones?\n\nTheir own effects stay as they were before. Your plugin lists are kept for next time.",
                "WaveFix", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await RunSetup(id, undo: true);
    }

    async Task RunSetup(string id, bool undo)
    {
        _busy = true;
        SetupButton.IsEnabled = UndoButton.IsEnabled = false;
        DeviceStatus.Text = undo ? "Taking WaveFix off… (your sound drops for a few seconds)" : "Setting up… (your sound drops for a few seconds)";
        ShowWarning(null);
        try
        {
            Apply(); // the chain is ready before the engine first reads it
            var problem = await Setup.HeadphonesAsync(id, undo);
            ChangeLog.Write($"Headphones: {(undo ? "undo" : "setup")} {(problem == null ? "done" : "failed: " + problem)}");
            if (problem != null) ShowWarning(problem);
        }
        finally
        {
            _busy = false;
            SetupButton.IsEnabled = UndoButton.IsEnabled = true;
            Apply();
            RefreshStatus();
        }
    }

    void ShowWarning(string? text)
    {
        DeviceWarning.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        DeviceWarningText.Text = text ?? "";
    }

    // ---------- Status ----------

    void RefreshStatus()
    {
        if (_busy) return;
        var id = DeviceId;
        bool attached = id != null && WaveFixEngine.IsAttached(id, render: true);
        bool update = attached && WaveFixEngine.NeedsUpdate;
        var status = id != null ? WaveFixEngine.ReadStatus(id) : null;
        UndoButton.Visibility = id != null && WaveFixEngine.AttachedHeadphones().Any(g => WaveFixEngine.GuidName(g) == WaveFixEngine.GuidName(id)) ? Visibility.Visible : Visibility.Collapsed;
        SetupButton.Visibility = attached && !update ? Visibility.Collapsed : Visibility.Visible;
        SetupButtonText.Text = update ? "Update the audio engine" : "Turn on effects for these headphones";
        if (!attached)
        {
            DeviceDot.Fill = (System.Windows.Media.Brush)FindResource("SubText");
            DeviceStatus.Text = "Effects aren't on for these headphones yet.";
        }
        else if (update)
        {
            DeviceDot.Fill = (System.Windows.Media.Brush)FindResource("Warn");
            DeviceStatus.Text = "A newer audio engine is ready. Update it to use your plugins here.";
        }
        else
        {
            DeviceDot.Fill = (System.Windows.Media.Brush)FindResource("Good");
            DeviceStatus.Text = status?.Running == true
                ? "Effects are on. Changes apply straight away."
                : "Effects are on. They start working when something plays.";
        }
        if (attached && status is { Running: true, Warnings.Length: > 0 }) ShowWarning(string.Join("\n", status.Warnings));
        else if (DeviceWarning.Visibility == Visibility.Visible && attached && DeviceWarningText.Text.Contains("silence")) ShowWarning(null);

        EmptyDevicePlugins.Visibility = H.Plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyApps.Visibility = H.Apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var app in H.Apps)
        {
            app.NoPlugins = app.Plugins.Count == 0;
            var st = _matcher.StateOf(app.Exe);
            app.StatusText =
                !app.Enabled ? "Off" :
                !app.Plugins.Any(p => p.Enabled) ? "Add a plugin to change how it sounds" :
                !attached ? "Turn on effects for these headphones first" :
                update ? "Update the audio engine first" :
                st?.Problem != null ? $"WaveFix can't listen to it: {st.Problem}" :
                st?.Streams > 0 ? (st.Streams == 1 ? "Working on its sound" : $"Working on its sound ({st.Streams} streams)") :
                st?.Listening == true ? "Playing: recognising its sound…" :
                "Not playing anything on these headphones right now";
        }
    }

    // ---------- The chains ----------

    /// <summary>Writes the headphones' chain, hands each app's chain to the matcher and saves.</summary>
    void Apply(bool save = true)
    {
        for (int i = 0; i < H.Plugins.Count; i++) H.Plugins[i].Position = i + 1;
        foreach (var app in H.Apps)
            for (int i = 0; i < app.Plugins.Count; i++) app.Plugins[i].Position = i + 1;
        var id = DeviceId;
        if (id != null)
            try { WaveFixEngine.WriteJson(WaveFixEngine.ConfigPath(id), WaveFixEngine.BuildPluginConfig(H.Plugins)); }
            catch (Exception ex) { ChangeLog.Write($"Headphones: couldn't write the chain: {ex.Message}"); }
        _matcher.Update(id, H.Apps.Where(a => a.Enabled && a.Plugins.Any(p => p.Enabled))
            .Select(a => new StreamMatcher.AppChain(a.Exe, WaveFixEngine.BuildPluginConfig(a.Plugins))).ToList());
        if (save) _save();
        if (!_loading) RefreshStatus();
    }

    ObservableCollection<PluginEntry>? OwnerOf(PluginEntry p) =>
        H.Plugins.Contains(p) ? H.Plugins : H.Apps.FirstOrDefault(a => a.Plugins.Contains(p))?.Plugins;

    string OwnerName(PluginEntry p) => H.Apps.FirstOrDefault(a => a.Plugins.Contains(p)) is { } app ? app.Name : "headphones";

    void PluginOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PluginEntry p) return;
        _open(p.Path, $"{p.Name} ({OwnerName(p)})", () => p.State, s => p.State = s, () => Apply());
    }

    void PluginToggle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PluginEntry p) ChangeLog.Write($"Headphones: {p.Name} ({OwnerName(p)}) {(p.Enabled ? "on" : "off")}");
        Apply();
    }

    void PluginMore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PluginEntry p) p.Expanded = !p.Expanded;
    }

    void PluginUp_Click(object sender, RoutedEventArgs e) => Move(sender, -1);
    void PluginDown_Click(object sender, RoutedEventArgs e) => Move(sender, +1);

    void Move(object sender, int delta)
    {
        if ((sender as FrameworkElement)?.Tag is not PluginEntry p || OwnerOf(p) is not { } list) return;
        int i = list.IndexOf(p), j = i + delta;
        if (j < 0 || j >= list.Count) return;
        list.Move(i, j);
        Apply();
    }

    void PluginReset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PluginEntry p) return;
        p.State = null;
        Apply();
        Osd.Show(Window.GetWindow(this), "", $"{p.Name} reset to defaults");
    }

    void PluginRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PluginEntry p || OwnerOf(p) is not { } list) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Remove {p.Name} from {OwnerName(p)}?\n\nIts settings here are forgotten. It stays installed.",
                "WaveFix", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        list.Remove(p);
        ChangeLog.Write($"Headphones: removed {p.Name}");
        Apply();
    }

    // ---------- Adding plugins ----------

    void AddDevicePlugin_Click(object sender, RoutedEventArgs e) => ShowPluginPicker(H.Plugins, "everything you hear", DevicePicker, DevicePickerHint, DevicePickerList);

    void AddAppPlugin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HeadphoneApp app) ShowPluginPicker(app, app.Name, AppPicker, AppPickerHint, AppPickerList);
    }

    void ShowPluginPicker(object target, string what, Border panel, TextBlock hint, ItemsControl list)
    {
        if (panel.Visibility == Visibility.Visible && _pluginTarget == target) { panel.Visibility = Visibility.Collapsed; return; }
        AppPicker.Visibility = DevicePicker.Visibility = Visibility.Collapsed;
        _pluginTarget = target;
        var have = (target is HeadphoneApp a ? a.Plugins : H.Plugins).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = new List<Choice>();
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(PluginStore.Folder))
                foreach (var f in Directory.GetFiles(PluginStore.Folder, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    installed.Add(name);
                    if (!have.Contains(name)) choices.Add(new Choice(name, "", new PluginStore.Found(name, f)));
                }
        }
        catch { }
        if (PluginStore.LoadCache() is { } cache)
            foreach (var f in cache.Plugins.Where(f => !installed.Contains(f.Name) && !have.Contains(f.Name)))
                choices.Add(new Choice(f.Name, "Windows asks once", f));
        choices.Add(new Choice("Pick a file…", "", PickFile));
        hint.Text = $"Add a plugin to {what}. Plugins found by Plugins → Find plugins on this PC are listed too.";
        list.ItemsSource = choices;
        panel.Visibility = Visibility.Visible;
    }

    async void Choice_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Choice c) return;
        switch (c.Value)
        {
            case PluginStore.Found f: await AddPlugin(f.Path); break;
            case PickFile:
                var dlg = new OpenFileDialog { Title = "Pick a VST plugin (64-bit, .dll)", Filter = "VST2 plugins (*.dll)|*.dll|All files (*.*)|*.*",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) };
                if (dlg.ShowDialog(Window.GetWindow(this)) == true) await AddPlugin(dlg.FileName);
                break;
            case AppCandidate app: AddApp(app); break;
            case PickProgram:
                var pick = new OpenFileDialog { Title = "Pick the app's program (.exe)", Filter = "Programs (*.exe)|*.exe",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) };
                if (pick.ShowDialog(Window.GetWindow(this)) == true)
                {
                    string name = Path.GetFileNameWithoutExtension(pick.FileName);
                    try { if (FileVersionInfo.GetVersionInfo(pick.FileName).FileDescription is { Length: > 0 } d) name = d; } catch { }
                    AddApp(new AppCandidate(Path.GetFileNameWithoutExtension(pick.FileName).ToLowerInvariant(), name, pick.FileName));
                }
                break;
        }
    }

    async Task AddPlugin(string file)
    {
        var target = _pluginTarget;
        var list = target is HeadphoneApp a ? a.Plugins : H.Plugins;
        PluginEntry? entry;
        var full = Path.GetFullPath(file);
        if (full.StartsWith(PluginStore.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            entry = new PluginEntry { Name = Path.GetFileNameWithoutExtension(full), Path = full, Enabled = true };
        else
        {
            if (PluginStore.Validate(file) is { } problem) { ShowWarning(problem); return; }
            try { entry = await PluginStore.InstallAsync(file); }
            catch (Exception ex) { ShowWarning($"Couldn't add the plugin: {ex.Message}"); return; }
            if (entry == null) { ShowWarning("Windows permission was declined, so the plugin wasn't added."); return; }
        }
        if (list.Any(p => string.Equals(p.Path, entry.Path, StringComparison.OrdinalIgnoreCase))) return;
        list.Add(entry);
        ChangeLog.Write($"Headphones: added {entry.Name} to {(target is HeadphoneApp app ? app.Name : "headphones")}");
        AppPicker.Visibility = DevicePicker.Visibility = Visibility.Collapsed;
        Apply();
        if (entry.Notice != null) ShowWarning(entry.Notice);
    }

    // ---------- Apps ----------

    void AddApp_Click(object sender, RoutedEventArgs e)
    {
        if (AppPicker.Visibility == Visibility.Visible && _pluginTarget == null) { AppPicker.Visibility = Visibility.Collapsed; return; }
        DevicePicker.Visibility = Visibility.Collapsed;
        _pluginTarget = null;
        var have = H.Apps.Select(a => a.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = PlayingApps().Where(a => !have.Contains(a.Exe)).Select(a => new Choice(a.Name, "", a)).ToList();
        choices.Add(new Choice("Pick a program…", "", PickProgram));
        AppPickerHint.Text = choices.Count > 1 ? "Apps with sound open right now:" : "No other apps have sound open right now. Start one playing, or pick its program.";
        AppPickerList.ItemsSource = choices;
        AppPicker.Visibility = Visibility.Visible;
    }

    void AddApp(AppCandidate c)
    {
        if (H.Apps.Any(a => a.Exe == c.Exe)) return;
        var app = new HeadphoneApp { Exe = c.Exe, Name = c.Name, Path = c.Path };
        LoadIcon(app);
        H.Apps.Add(app);
        ChangeLog.Write($"Headphones: added app {c.Name} ({c.Exe})");
        AppPicker.Visibility = Visibility.Collapsed;
        Apply();
        // Straight on to its first plugin.
        ShowPluginPicker(app, app.Name, AppPicker, AppPickerHint, AppPickerList);
    }

    void AppToggle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HeadphoneApp a) ChangeLog.Write($"Headphones: {a.Name}'s plugins {(a.Enabled ? "on" : "off")}");
        Apply();
    }

    void AppRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not HeadphoneApp app) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Remove {app.Name} and its plugins?", "WaveFix", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        H.Apps.Remove(app);
        if (_pluginTarget == app) { _pluginTarget = null; AppPicker.Visibility = Visibility.Collapsed; }
        ChangeLog.Write($"Headphones: removed app {app.Name}");
        Apply();
    }

    static void LoadIcon(HeadphoneApp app)
    {
        if (app.Path is { } p && File.Exists(p)) app.Icon = AppIcons.FromExe(p);
    }

    /// <summary>Apps with a sound session open on any output device, by program name.</summary>
    static List<AppCandidate> PlayingApps()
    {
        var found = new Dictionary<string, AppCandidate>(StringComparer.OrdinalIgnoreCase);
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wavefix", "audiodg", "shellexperiencehost", "systemsettings" };
        try
        {
            using var e = new MMDeviceEnumerator();
            foreach (var dev in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    dev.AudioSessionManager.RefreshSessions();
                    var sessions = dev.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            var s = sessions[i];
                            if (s.IsSystemSoundsSession || s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                            var pid = s.GetProcessID;
                            if (pid == 0) continue;
                            using var proc = Process.GetProcessById((int)pid);
                            var exe = proc.ProcessName.ToLowerInvariant();
                            if (hidden.Contains(exe) || found.ContainsKey(exe)) continue;
                            var path = AppIcons.ExePath(pid);
                            string name = proc.ProcessName;
                            try { if (path != null && FileVersionInfo.GetVersionInfo(path).FileDescription is { Length: > 0 } d) name = d; } catch { }
                            found[exe] = new AppCandidate(exe, name, path);
                        }
                        catch { }
                    }
                }
                catch { }
                finally { dev.Dispose(); }
            }
        }
        catch { }
        return found.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
