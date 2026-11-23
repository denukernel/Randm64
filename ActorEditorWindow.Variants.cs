using System.IO;
using System.Windows;
using System.Windows.Controls;
using Sm64DecompLevelViewer.Services;

namespace Sm64DecompLevelViewer;

public partial class ActorEditorWindow
{
    private string? _actorGeoLayout;
    private readonly Dictionary<string, int> _actorSwitchSelections = new();
    private bool _syncVariantControls;

    private void LoadActorVariants(bool reset = false)
    {
        if (reset)
        {
            _actorGeoLayout = null;
            _actorSwitchSelections.Clear();
            SpriteFacingPanel.Visibility = Visibility.Collapsed;
        }
        _syncVariantControls = true;
        try
        {
            VariantSwitchControls.Children.Clear();
            ActorVariantPanel.Visibility = Visibility.Collapsed;
            if (_selectedActor == null) return;
            var geo = new GeoLayoutParser();
            geo.ParseActorGeoLayout(Path.Combine(_projectRoot, "actors", _selectedActor, "geo.inc.c"),
                _actorGeoLayout, switchSelections: _actorSwitchSelections);
            _actorGeoLayout = geo.SelectedRootLayout;
            ActorLayoutCombo.ItemsSource = geo.RootLayouts;
            ActorLayoutCombo.SelectedItem = _actorGeoLayout;
            ActorLayoutCombo.Visibility = geo.RootLayouts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var branch in geo.Switches.Where(s => s.Count > 1))
            {
                VariantSwitchControls.Children.Add(new TextBlock
                {
                    Text = branch.Callback == "mario_wing_cap" ? "Wing cap" :
                        branch.Callback == "geo_switch_anim_state" ? "Appearance / sprite frame" :
                        branch.Callback.Contains("eyes") ? "Eyes" : branch.Callback.Replace("geo_switch_", "").Replace('_', ' '),
                    Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 6, 0, 4)
                });
                var choices = Enumerable.Range(0, branch.Count).Select(i => VariantLabel(_selectedActor, branch.Callback, i)).ToList();
                var combo = new ComboBox { ItemsSource = choices, SelectedIndex = branch.SelectedIndex,
                    Foreground = System.Windows.Media.Brushes.Black, Tag = branch.Key, MaxDropDownHeight = 280 };
                combo.SelectionChanged += ActorSwitch_Changed;
                VariantSwitchControls.Children.Add(combo);
            }
            ActorVariantPanel.Visibility = geo.RootLayouts.Count > 1 || VariantSwitchControls.Children.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            VariantHintText.Text = _selectedActor == "exclamation_box"
                ? "Yellow box contents share the same appearance. These controls change the preview only."
                : "Choose a model or appearance state. These controls change the preview only.";
        }
        catch (Exception ex)
        {
            PreviewStatus.Text = $"Unable to load actor variants: {ex.Message}";
        }
        finally { _syncVariantControls = false; }
    }

    private static string VariantLabel(string actor, string callback, int index)
    {
        if (actor == "mario")
        {
            string[]? names = callback switch
            {
                "geo_switch_mario_cap_effect" => new[] { "Normal", "Vanish", "Metal", "Metal + vanish" },
                "geo_switch_mario_cap_on_off" => new[] { "Cap on", "Cap off" },
                "mario_wing_cap" => new[] { "Off", "On" },
                "geo_switch_mario_hand" => new[] { "Fist", "Open", "Peace sign", "Holding cap", "Holding wing cap" },
                _ => null
            };
            if (names != null && index < names.Length) return $"{index}: {names[index]}";
        }
        if (actor == "exclamation_box" && callback == "geo_switch_anim_state" && index < 4)
            return new[] { "0: Red box · wing cap", "1: Green box · metal cap", "2: Blue box · vanish cap", "3: Yellow box · coins, shell, 1-up or star" }[index];
        if (actor == "penguin" && callback == "geo_switch_tuxie_mother_eyes" && index < 5)
            return new[] { "0: Open eyes", "1: Half-closed eyes", "2: Closed eyes", "3: Angry eyes", "4: Unused angry eyes" }[index];
        return actor == "yoshi_egg" ? $"{index}: Egg sprite frame {index + 1}" : $"{index}: Variant {index + 1}";
    }

    private async void ActorLayout_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncVariantControls || ActorLayoutCombo.SelectedItem is not string layout) return;
        _actorGeoLayout = layout;
        _actorSwitchSelections.Clear();
        await RefreshActorVariantAsync();
    }

    private async void ActorSwitch_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncVariantControls || sender is not ComboBox combo || combo.SelectedIndex < 0) return;
        _actorSwitchSelections[(string)combo.Tag] = combo.SelectedIndex;
        await RefreshActorVariantAsync();
    }

    private async System.Threading.Tasks.Task RefreshActorVariantAsync()
    {
        ++_previewGeneration;
        string? symbol = _selectedAnimation?.Symbol;
        int frame = _renderer?.AnimationFrame ?? (int)AnimationFrameSlider.Value;
        bool playing = _renderer?.AnimationPlaying ?? _previewPlaying;
        _renderer?.RequestCloseThreadSafe();
        _renderer = null;
        LoadActorVariants();
        LoadActorAnimations();
        var previous = _actorAnimations.FirstOrDefault(a => a.Symbol == symbol);
        if (previous != null) AnimationComboBox.SelectedItem = previous;
        _syncAnimationControls = true;
        AnimationFrameSlider.Value = Math.Clamp(frame, 0, (int)AnimationFrameSlider.Maximum);
        _syncAnimationControls = false;
        _previewPlaying = playing;
        UpdateAnimationFrameText((int)AnimationFrameSlider.Value);
        if (_previewRequested) await StartPreviewAsync(_embeddedPreview);
    }

    private async void SpriteFacing_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncVariantControls || !_previewRequested) return;
        await StartPreviewAsync(_embeddedPreview);
    }
}
