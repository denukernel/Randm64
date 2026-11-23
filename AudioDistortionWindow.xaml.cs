using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Sm64DecompLevelViewer
{
    public partial class AudioDistortionWindow : Window
    {
        public class AudioDistortionPatchItem : INotifyPropertyChanged
        {
            private bool _isEnabled;
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public string Description { get; set; } = "";

            public bool IsAvailable => true;
            public bool IsEnabled
            {
                get => _isEnabled;
                set
                {
                    if (_isEnabled != value)
                    {
                        _isEnabled = value;
                        OnPropertyChanged(nameof(IsEnabled));
                    }
                }
            }

            public event PropertyChangedEventHandler? PropertyChanged;
            protected void OnPropertyChanged(string propertyName)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        public ObservableCollection<AudioDistortionPatchItem> Patches { get; } = new();
        public List<int> SelectedPatchIds { get; private set; } = new();

        public AudioDistortionWindow(List<int> initialSelectedIds)
        {
            InitializeComponent();

            var allPatches = new List<AudioDistortionPatchItem>
            {
                new AudioDistortionPatchItem { Id = 0, Name = "Alien Sounds (A031C1AF DDDD)", Description = "Applies the exact GameShark byte corruption to the relocated N64 sequence interpreter instruction. Requires the original IDO instruction pattern; no added pitch modulation. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 1, Name = "Robot Pitch Steps", Description = "Quantizes playback frequency into coarse robotic steps. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 2, Name = "Broken Radio", Description = "Seeded short dropouts and rough volume steps. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 3, Name = "Pulsing Tremolo", Description = "Rhythmic amplitude pulses with seeded depth and speed. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 4, Name = "Vibrato Overload", Description = "Fast triangular pitch wobble with seeded depth. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 5, Name = "Stereo Scrambler", Description = "Moves each voice between seeded stereo positions. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 6, Name = "Long Notes (Reduced Gate)", Description = "Reduces the silent tail to one quarter. Samples and envelopes may still end earlier. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 7, Name = "Cavern Reverb", Description = "Raises each voice reverb send, using the current room reverb. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 8, Name = "Submerged Audio", Description = "Lowers pitch and softens volume for an underwater effect. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 9, Name = "Octave Roulette", Description = "Assigns each voice a seeded low, normal or high octave. US/JP decomp source patch. Effects can be combined." },
                new AudioDistortionPatchItem { Id = 10, Name = "Alien Note Fold", Description = "Changes the decoded note instruction to mask pitches into 32 note values. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 11, Name = "Alien Gate Leak", Description = "Reads the portamento target byte as note gate length. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 12, Name = "Alien Velocity Crosswire", Description = "Multiplies note velocity by the command register instead of squaring it. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 13, Name = "Alien Rhythm Key", Description = "Reads note delay as layer transposition, tying pitch to rhythm. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 14, Name = "Alien Instrument Key", Description = "Reads the instrument selector as channel transposition. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 15, Name = "Alien Portamento Crosswire", Description = "Uses the low six bits of the command register as the target pitch for portamento slides. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 16, Name = "Alien Sample Collapse", Description = "Forces the low sample boundary to zero, redirecting low notes to the normal instrument sample. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." },
                new AudioDistortionPatchItem { Id = 17, Name = "Alien Gate Squared", Description = "Squares the gate byte instead of multiplying gate by note delay. Relocated US/JP N64 interpreter instruction corruption. Listening character depends on the sequence; combinable with other patches." }
            };

            foreach (var item in allPatches)
            {
                item.IsEnabled = item.IsAvailable && initialSelectedIds.Contains(item.Id);
                item.PropertyChanged += Item_PropertyChanged;
                Patches.Add(item);
            }

            ModesListBox.ItemsSource = Patches;
            ChaosControls.AddSearch(this, ModesListBox, item => ((AudioDistortionPatchItem)item).Name + " " + ((AudioDistortionPatchItem)item).Description);
            UpdateStatusText();
        }

        private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AudioDistortionPatchItem.IsEnabled))
            {
                UpdateStatusText();
            }
        }

        private void UpdateStatusText()
        {
            int count = Patches.Count(p => p.IsEnabled);
            StatusTextBlock.Text = $"{count} selected; {Patches.Count(p => p.IsAvailable)} available, {Patches.Count(p => !p.IsAvailable)} unavailable";
        }

        private void ModesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ModesListBox.SelectedItem is AudioDistortionPatchItem selected)
            {
                DescriptionTextBlock.Text = selected.Description;
            }
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in Patches)
            {
                item.IsEnabled = item.IsAvailable;
            }
        }

        private void DeselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in Patches)
            {
                item.IsEnabled = false;
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            SelectedPatchIds = Patches.Where(p => p.IsEnabled).Select(p => p.Id).ToList();
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
