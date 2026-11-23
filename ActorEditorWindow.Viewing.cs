using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Sm64DecompLevelViewer.Rendering;
using Sm64DecompLevelViewer.Services;

namespace Sm64DecompLevelViewer;

public partial class ActorEditorWindow
{
    private List<string> _actors = new();
    private readonly ActorViewportPanel _viewportPanel = new() { BackColor = System.Drawing.Color.FromArgb(24, 24, 24) };
    private System.Threading.Thread? _viewportThread;
    private volatile int _previewGeneration;
    private bool _previewRequested;
    private List<MarioAnimation> _rawMarioAnimations = new();
    private List<MarioAnimation> _marioActionAnimations = new();

    private void MarioPlaybackMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_selectedActor == "mario" && _rawMarioAnimations.Count > 0) ApplyMarioPlaybackMode();
    }

    private void ApplyMarioPlaybackMode()
    {
        bool connected = MarioPlaybackMode.SelectedIndex == 0;
        _actorAnimations = connected ? _marioActionAnimations : _rawMarioAnimations;
        AnimationSearch.Clear();
        AnimationComboBox.ItemsSource = _actorAnimations;
        MarioAnimationsPanel.Visibility = _actorAnimations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AnimationCountText.Text = $"{_actorAnimations.Count} {(connected ? "actions" : "clips")}";
        MarioPlaybackDescription.Text = connected
            ? "Connected poses in game action order. Playback stays in place."
            : "Original individual clips for inspecting each animation separately.";
        AnimationAvailabilityText.Text = _actorAnimations.Count == 0
            ? "No connected actions available for this project. Select individual clips to inspect its animations." : "";
        if (_actorAnimations.Count > 0)
        {
            var selected = connected ? _actorAnimations[0] : AnimationParser.SelectDefaultAnimation(_actorAnimations, "mario");
            AnimationComboBox.SelectedItem = selected;
        }
        else
        {
            _selectedAnimation = null;
            _renderer?.SetActiveAnimation(null);
        }
    }

    private void UpdateAnimationFrameText(int frame)
    {
        AnimationFrameText.Text = $"Frame {frame + 1} / {_selectedAnimation?.FrameCount ?? 0}";
        if (_selectedAnimation?.Segments.Count > 0)
        {
            var pose = _selectedAnimation.ResolveFrame(frame);
            AnimationFrameText.Text += $"\n{pose.Clip.Name} · frame {pose.Frame + 1} / {pose.Clip.FrameCount}";
        }
    }

    private void ActorSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (ActorsListBox?.ItemsSource == null) return;
        var selected = ActorsListBox.SelectedItem;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(ActorsListBox.ItemsSource);
        if (view == null) return;
        view.Filter = item => ((string)item).Contains(ActorSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        if (selected != null && view.Contains(selected)) ActorsListBox.SelectedItem = selected;
        ActorCountText.Text = $"{view.Cast<object>().Count()} / {_actors.Count} actors";
    }

    private void AnimationSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (AnimationComboBox?.ItemsSource == null) return;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(AnimationComboBox.ItemsSource);
        if (view == null) return;
        // Filtering changes discovery only. It must not stop the currently previewed clip.
        view.Filter = item => ((MarioAnimation)item).Name.Contains(AnimationSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        string kind = _selectedActor == "mario" && MarioPlaybackMode.SelectedIndex == 0 ? "actions" : "animations";
        AnimationCountText.Text = $"{view.Cast<object>().Count()} / {_actorAnimations.Count} {kind}";
    }

    private async void Open3D_Click(object sender, RoutedEventArgs e) => await StartPreviewAsync(false);
    private async void EmbeddedPreview_Click(object sender, RoutedEventArgs e) => await StartPreviewAsync(true);

    private async System.Threading.Tasks.Task StartPreviewAsync(bool embedded)
    {
        if (string.IsNullOrEmpty(_selectedActor) || _isClosing) return;
        if (_renderer != null)
        {
            _previewPlaying = _renderer.AnimationPlaying;
            _syncAnimationControls = true;
            AnimationFrameSlider.Value = _renderer.AnimationFrame;
            _syncAnimationControls = false;
        }
        int generation = ++_previewGeneration;
        var oldThread = _viewportThread;
        _renderer?.RequestCloseThreadSafe();
        _renderer = null;
        _previewRequested = true;
        PreviewStatus.Text = "Loading preview...";
        try
        {
            // Wait asynchronously for the previous context to dispose before creating another.
            if (oldThread != null) await System.Threading.Tasks.Task.Run(() => oldThread.Join());
            if (generation != _previewGeneration || _isClosing) return;
            string actor = _selectedActor;
            string? layout = _actorGeoLayout;
            var switches = new Dictionary<string, int>(_actorSwitchSelections);
            bool faceCamera = SpriteFacingCheckBox.IsChecked == true;
            var mesh = await System.Threading.Tasks.Task.Run(() => ActorModelLoader.Load(_projectRoot, actor, layout, switches));
            if (generation != _previewGeneration || _isClosing) return;
            SpriteFacingPanel.Visibility = ActorSpritePreview.IsFlatSprite(mesh) ? Visibility.Visible : Visibility.Collapsed;
            if (faceCamera) ActorSpritePreview.FaceCamera(mesh);
            var animation = _selectedAnimation;
            int frame = (int)AnimationFrameSlider.Value;
            bool playing = _previewPlaying;
            bool loop = LoopAnimationCheckBox.IsChecked == true;
            float speed = (float)AnimationSpeedSlider.Value;
            bool lighting = ActorLightingCheckBox.IsChecked == true;
            bool wireframe = WireframeCheckBox.IsChecked == true;
            nint parent = embedded ? _viewportPanel.Handle : 0;
            int width = Math.Max(1, _viewportPanel.ClientSize.Width), height = Math.Max(1, _viewportPanel.ClientSize.Height);
            // This Windows viewer owns its GLFW window/context on a dedicated STA thread.
            GLFWProvider.CheckForMainThread = false;
            var windowSettings = new NativeWindowSettings
            {
                Size = new Vector2i(embedded ? width : 960, embedded ? height : 720),
                Title = $"Actor View - {actor} | Right-drag: orbit | Wheel: zoom | Space: play/pause | Arrows: step | Home: restart | F: frame",
                StartVisible = !embedded,
                Profile = OpenTK.Windowing.Common.ContextProfile.Core
            };
            _viewportThread = new System.Threading.Thread(() =>
            {
                try
                {
                    using var renderer = new GeometryRenderer(new GameWindowSettings { UpdateFrequency = 60 }, windowSettings, _projectRoot);
                    if (_isClosing || generation != _previewGeneration) return;
                    renderer.CameraMoveSpeed = _settings.CameraMoveSpeed;
                    renderer.CameraRotationSensitivity = _settings.CameraRotationSpeed;
                    renderer.LoadVisualMesh(mesh);
                    renderer.UseActorLighting = lighting;
                    renderer.ActorViewerEnabled = true;
                    renderer.ActorWireframe = wireframe;
                    renderer.LoopAnimationPreview = loop;
                    renderer.AnimationSpeed = speed;
                    renderer.SetCameraPositionAndTarget(new Vector3(200, 150, 500), Vector3.Zero);
                    renderer.SetActiveAnimation(animation);
                    renderer.SeekAnimationFrame(frame);
                    renderer.SetAnimationPlaying(playing);
                    renderer.QueueMeshAction(() => renderer.FrameActorPreview(new Vector3(0.4f, 0.25f, 1)));
                    if (embedded)
                    {
                        unsafe
                        {
                            nint handle = OpenTK.Windowing.GraphicsLibraryFramework.GLFW.GetWin32Window(renderer.WindowPtr);
                            ActorViewportPanel.Attach(handle, parent, width, height);
                        }
                        renderer.IsVisible = true;
                    }
                    _renderer = renderer;
                    if (_isClosing || generation != _previewGeneration) renderer.RequestCloseThreadSafe();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != _previewGeneration || _isClosing) return;
                        // Controls can change while the native window is being created.
                        if (!ReferenceEquals(animation, _selectedAnimation)) renderer.SetActiveAnimation(_selectedAnimation);
                        renderer.SeekAnimationFrame((int)AnimationFrameSlider.Value);
                        renderer.SetAnimationPlaying(_previewPlaying);
                        renderer.AnimationSpeed = (float)AnimationSpeedSlider.Value;
                        renderer.LoopAnimationPreview = LoopAnimationCheckBox.IsChecked == true;
                        ViewSettings_Changed(this, new RoutedEventArgs());
                        PreviewStatus.Text = embedded ? "Embedded preview" : "Preview in separate window";
                        int currentWidth = _viewportPanel.ClientSize.Width, currentHeight = _viewportPanel.ClientSize.Height;
                        renderer.QueueMeshAction(() => ResizeViewport(renderer, currentWidth, currentHeight, embedded));
                    }));
                    renderer.Run();
                    if (ReferenceEquals(_renderer, renderer)) _renderer = null;
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation == _previewGeneration && !_isClosing) PreviewStatus.Text = $"Preview failed: {ex.Message}";
                    }));
                }
                finally
                {
                    if (generation == _previewGeneration) _renderer = null;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation == _previewGeneration && !_isClosing && !PreviewStatus.Text.StartsWith("Preview failed"))
                            PreviewStatus.Text = "Preview closed. Choose embedded or separate to reopen.";
                    }));
                }
            }) { IsBackground = true, Name = "Actor viewport" };
            _viewportThread.SetApartmentState(System.Threading.ApartmentState.STA);
            _embeddedPreview = embedded;
            _viewportThread.Start();
        }
        catch (Exception ex)
        {
            if (generation == _previewGeneration) PreviewStatus.Text = $"Preview failed: {ex.Message}";
        }
    }

    private bool _embeddedPreview = true;
    private bool _previewPlaying = true;

    private static unsafe void ResizeViewport(GeometryRenderer renderer, int width, int height, bool embedded)
    {
        if (embedded) ActorViewportPanel.ResizeChild(OpenTK.Windowing.GraphicsLibraryFramework.GLFW.GetWin32Window(renderer.WindowPtr), width, height);
    }

    private void ViewSettings_Changed(object sender, RoutedEventArgs e)
    {
        var renderer = _renderer;
        if (renderer == null || ActorLightingCheckBox == null || WireframeCheckBox == null) return;
        bool lighting = ActorLightingCheckBox.IsChecked == true, wire = WireframeCheckBox.IsChecked == true;
        renderer.QueueMeshAction(() => { renderer.UseActorLighting = lighting; renderer.ActorWireframe = wire; });
    }

    private void CameraPreset_Click(object sender, RoutedEventArgs e)
    {
        var renderer = _renderer;
        if (renderer == null) return;
        var direction = ((sender as Button)?.Tag as string) switch
        {
            "front" => Vector3.UnitZ,
            "side" => Vector3.UnitX,
            "top" => new Vector3(0, 1, 0.001f),
            _ => new Vector3(0.4f, 0.25f, 1)
        };
        renderer.QueueMeshAction(() => renderer.FrameActorPreview(direction));
    }

    private void StepFrame_Click(object sender, RoutedEventArgs e) => StepFrame((sender as Button)?.Tag as string == "-1" ? -1 : 1);
    private void StepFrame(int delta)
    {
        if (_selectedAnimation == null) return;
        _previewPlaying = false;
        AnimationFrameSlider.Value = Math.Clamp((_renderer?.AnimationFrame ?? (int)AnimationFrameSlider.Value) + delta, 0, Math.Max(0, _selectedAnimation.FrameCount - 1));
        _renderer?.SetAnimationPlaying(false);
    }

    private void Viewer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase ||
            e.OriginalSource is ComboBox || e.OriginalSource is Slider || e.OriginalSource is Button) return;
        if (e.Key == Key.Space) PlayAnim_Click(this, new RoutedEventArgs());
        else if (e.Key == Key.Left) StepFrame(-1);
        else if (e.Key == Key.Right) StepFrame(1);
        else if (e.Key == Key.Home) StopAnim_Click(this, new RoutedEventArgs());
        else return;
        e.Handled = true;
    }
}
