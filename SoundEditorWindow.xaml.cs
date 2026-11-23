using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Threading.Tasks;
using Sm64DecompLevelViewer.Services;

namespace Sm64DecompLevelViewer
{
    public partial class SoundEditorWindow : Window
    {
        private readonly string _projectRoot;
        private string _samplesDir = string.Empty;
        private System.Media.SoundPlayer? _activePlayer;
        private void SoundBanks_Click(object sender,RoutedEventArgs e) => new SoundBankInspectorWindow(_projectRoot) { Owner=this }.Show();
        private MemoryStream? _activeStream;
        private bool _busy;
        private SoundSampleUsageIndex? _usageIndex;
        private int _usageScanId;

        public class AudioSampleItem
        {
            public string Name { get; set; } = string.Empty;
            public string FilePath { get; set; } = string.Empty;
            public SoundSampleUsage Usage { get; set; } = new("checking usage...", "tracing game notes and playback requests", "#DCDCAA");
        }

        public SoundEditorWindow(string projectRoot)
        {
            InitializeComponent();
            _projectRoot = projectRoot;
            _samplesDir = Path.Combine(_projectRoot, "sound", "samples");

            Closing += (_, e) => { if (_busy) e.Cancel = true; };
            this.Loaded += SoundEditorWindow_Loaded;
            this.Closed += SoundEditorWindow_Closed;
        }

        private async void SoundEditorWindow_Loaded(object sender, RoutedEventArgs e)
        {
            LoadCategories();
            await RefreshUsageAsync();
        }

        private async void UsageRegion_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (IsLoaded) await RefreshUsageAsync();
        }

        private async void RefreshUsage_Click(object sender, RoutedEventArgs e) => await RefreshUsageAsync();

        private async Task RefreshUsageAsync()
        {
            int scanId = ++_usageScanId;
            string region = (UsageRegion.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "us";
            _usageIndex = null;
            ReloadSampleUsage();
            StatusTextBlock.Text = "tracing sequence notes and gameplay sound requests...";
            var index = await Task.Run(() => SoundSampleUsageIndex.Load(_projectRoot, region));
            if (scanId != _usageScanId || !IsLoaded) return;
            _usageIndex = index;
            ReloadSampleUsage();
            StatusTextBlock.Text = "sample usage labels refreshed for " + region;
        }

        private void ReloadSampleUsage()
        {
            string? selected = (SampleListBox.SelectedItem as AudioSampleItem)?.FilePath;
            if (CategoryListBox.SelectedItem is string category) LoadSamples(category);
            if (selected != null)
                SampleListBox.SelectedItem = SampleListBox.Items.Cast<AudioSampleItem>().FirstOrDefault(i => i.FilePath == selected);
        }

        private void SoundEditorWindow_Closed(object? sender, EventArgs e)
        {
            StopPlayback();
        }

        private void LoadCategories()
        {
            if (CategoryListBox == null) return;
            CategoryListBox.Items.Clear();

            if (!Directory.Exists(_samplesDir))
            {
                StatusTextBlock.Text = $"Error: Samples folder not found at {_samplesDir}";
                return;
            }

            try
            {
                var dirs = Directory.GetDirectories(_samplesDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
                foreach (var dir in dirs)
                {
                    string folderName = Path.GetFileName(dir);
                    CategoryListBox.Items.Add(folderName);
                }

                if (CategoryListBox.Items.Count > 0)
                {
                    CategoryListBox.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = $"Error loading categories: {ex.Message}";
            }
        }

        private void CategoryListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CategoryListBox == null || CategoryListBox.SelectedItem == null) return;

            string category = CategoryListBox.SelectedItem.ToString()!;
            LoadSamples(category);
        }

        private void LoadSamples(string category)
        {
            if (SampleListBox == null) return;
            StopPlayback();
            SampleListBox.Items.Clear();
            RevertButton.IsEnabled = false;
            if (SampleInfoText != null) SampleInfoText.Text = "";
            UsageLabelText.Text = "";
            UsageDetailsText.Text = "";

            string categoryPath = Path.Combine(_samplesDir, category);
            if (!Directory.Exists(categoryPath)) return;

            try
            {
                var files = Directory.GetFiles(categoryPath, "*.*", SearchOption.TopDirectoryOnly)
                                     .Where(f => f.EndsWith(".aiff", StringComparison.OrdinalIgnoreCase) || 
                                                 f.EndsWith(".aif", StringComparison.OrdinalIgnoreCase))
                                     .Where(f => string.IsNullOrWhiteSpace(SampleSearch.Text) || Path.GetFileName(f).Contains(SampleSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                                     .OrderBy(f => f);

                foreach (var file in files)
                {
                    string filename = Path.GetFileName(file);
                    string displayName = Randm64.Services.SoundDetailsHelper.FormatDisplayName(category, filename);
                    SampleListBox.Items.Add(new AudioSampleItem
                    {
                        Name = displayName,
                        FilePath = file,
                        Usage = _usageIndex?.Describe(file) ?? new("checking usage...", "tracing game notes and playback requests", "#DCDCAA")
                    });
                }

                if (SampleListBox.Items.Count > 0)
                {
                    SampleListBox.SelectedIndex = 0;
                }
                else
                {
                    SelectedSampleTextBlock.Text = "No samples found";
                    FilePathTextBlock.Text = "-";
                }
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = $"Error loading samples: {ex.Message}";
            }
        }

        private void SampleListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SampleListBox == null || SampleListBox.SelectedItem == null) return;

            StopPlayback();
            if (SampleListBox.SelectedItem is AudioSampleItem item)
            {
                SelectedSampleTextBlock.Text = item.Name;
                FilePathTextBlock.Text = item.FilePath.Substring(_projectRoot.Length).TrimStart('\\', '/');
                StatusTextBlock.Text = $"Selected {item.Name}";
                UsageLabelText.Text = item.Usage.Label;
                UsageLabelText.Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(item.Usage.Color)!;
                UsageDetailsText.Text = item.Usage.Details;
                RefreshSampleInfo(item.FilePath);

                string backupPath = item.FilePath + ".orig";
                if (File.Exists(backupPath))
                {
                    RevertButton.IsEnabled = true;
                    RevertButton.ToolTip = "Restore the original audio sample from the local backup.";
                }
                else
                {
                    RevertButton.IsEnabled = false;
                    RevertButton.ToolTip = "No original replacement backup exists beside this sample";
                }
            }
        }

        private void RefreshSampleInfo(string path)
        {
            try { SampleInfoText.Text = SoundSampleInfo.Describe(File.ReadAllBytes(path)); }
            catch (Exception ex) { SampleInfoText.Text = "Sample metadata unavailable: " + ex.Message; }
        }
        private void SampleSearch_Changed(object sender, TextChangedEventArgs e)
        {
            if (CategoryListBox?.SelectedItem is string category) LoadSamples(category);
        }
        private void ExportSample_Click(object sender, RoutedEventArgs e)
        {
            if (SampleListBox.SelectedItem is not AudioSampleItem item) return;
            var dialog = new SaveFileDialog { Filter = "PCM WAV (*.wav)|*.wav", FileName = Path.GetFileNameWithoutExtension(item.FilePath) + ".wav" };
            if (dialog.ShowDialog() != true) return;
            try
            {
                if (string.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(item.FilePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Export to a separate WAV file; the original AIFF must be retained");
                byte[] original = File.ReadAllBytes(item.FilePath);
                PcmSampleFile.AudioRange(original);
                File.WriteAllBytes(dialog.FileName, AiffWavTranscoder.ConvertAiffToWav(original));
                StatusTextBlock.Text = "Raw sample exported at its file rate";
            }
            catch (Exception ex) { StatusTextBlock.Text = "Export failed: " + ex.Message; }
        }

        private void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (SampleListBox == null || SampleListBox.SelectedItem == null) return;

            if (SampleListBox.SelectedItem is AudioSampleItem item)
            {
                PlaySample(item.FilePath);
            }
        }

        private void PlaySample(string filePath)
        {
            try
            {
                StopPlayback();

                if (!File.Exists(filePath))
                {
                    StatusTextBlock.Text = $"Error: File not found: {filePath}";
                    return;
                }

                StatusTextBlock.Text = $"Transcoding and playing {Path.GetFileName(filePath)}...";

                byte[] aiffBytes = AiffWavTranscoder.SafeReadAllBytes(filePath);
                PcmSampleFile.AudioRange(aiffBytes);
                byte[] wavBytes = AiffWavTranscoder.ConvertAiffToWav(aiffBytes);

                if (wavBytes.Length == 0)
                {
                    StatusTextBlock.Text = "Error: Failed to transcode AIFF to WAV format.";
                    return;
                }

                _activeStream = new MemoryStream(wavBytes);
                _activePlayer = new System.Media.SoundPlayer(_activeStream);
                _activePlayer.Play();
                StatusTextBlock.Text = $"Playing: {Path.GetFileName(filePath)}";
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = $"Playback error: {ex.Message}";
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopPlayback();
        }

        private void StopPlayback()
        {
            try
            {
                _activePlayer?.Stop();
                _activePlayer?.Dispose();
                _activePlayer = null;
                _activeStream?.Dispose();
                _activeStream = null;
                StatusTextBlock.Text = "Playback stopped";
            }
            catch { }
        }

        private async void ReplaceButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || SampleListBox == null || SampleListBox.SelectedItem == null) return;

            if (SampleListBox.SelectedItem is AudioSampleItem item)
            {
                var ofd = new OpenFileDialog
                {
                    Filter = "WAV Audio Files (*.wav)|*.wav",
                    Title = $"Select Replacement Audio for {item.Name}"
                };

                if (ofd.ShowDialog() == true)
                {
                    try
                    {
                        StopPlayback(); _busy = true;
                        if (Content is UIElement panel) panel.IsEnabled = false;
                        StatusTextBlock.Text = "Validating and converting replacement audio...";
                        await Task.Run(() =>
                        {
                            if (new FileInfo(ofd.FileName).Length > 32 * 1024 * 1024) throw new InvalidDataException("Replacement WAV is limited to 32 MiB");
                            byte[] original = File.ReadAllBytes(item.FilePath);
                            byte[] converted = PcmSampleFile.ReplaceFromWav(original, File.ReadAllBytes(ofd.FileName));
                            ProjectFileDocument.Commit(item.FilePath, original, converted, ".orig");
                        });

                        RevertButton.IsEnabled = true;
                        RevertButton.ToolTip = "Restore the original audio sample from the local backup.";
                        MessageBox.Show($"Successfully replaced sample {item.Name} with custom audio!", "Replacement Successful", MessageBoxButton.OK, MessageBoxImage.Information);
                        StatusTextBlock.Text = $"Replaced: {item.Name}";
                        RefreshSampleInfo(item.FilePath);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Error replacing sample: {ex.Message}", "File Write Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        StatusTextBlock.Text = $"Replacement error: {ex.Message}";
                    }
                    finally { _busy = false; if (Content is UIElement current) current.IsEnabled = true; }
                }
            }
        }

        private void RevertButton_Click(object sender, RoutedEventArgs e)
        {
            if (SampleListBox == null || SampleListBox.SelectedItem == null) return;

            if (SampleListBox.SelectedItem is AudioSampleItem item)
            {
                string backupPath = item.FilePath + ".orig";
                if (!File.Exists(backupPath))
                {
                    MessageBox.Show("No backup file found for this sample. It might already be original.", "Revert Unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                try
                {
                    StatusTextBlock.Text = "Restoring original sound sample...";
                    
                    StopPlayback();
                    byte[] current = File.ReadAllBytes(item.FilePath), original = File.ReadAllBytes(backupPath);
                    PcmSampleFile.AudioRange(original);
                    ProjectFileDocument.Commit(item.FilePath, current, original, ".orig");
                    RevertButton.IsEnabled = true;
                    RevertButton.ToolTip = "The original backup is retained for recovery";
                    MessageBox.Show($"Successfully reverted {item.Name} to the original sound sample!", "Revert Successful", MessageBoxButton.OK, MessageBoxImage.Information);
                    StatusTextBlock.Text = $"Reverted: {item.Name}";
                    RefreshSampleInfo(item.FilePath);
                    
                    // Play restored sample
                    PlaySample(item.FilePath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error reverting sample: {ex.Message}", "File Write Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    StatusTextBlock.Text = $"Revert error: {ex.Message}";
                }
            }
        }
    }
}
