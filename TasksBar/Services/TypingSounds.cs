using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.Wave;

namespace TasksBar.Services
{
    /// <summary>
    /// Optional keyboard sounds while typing in tasks and sticky notes, from a built-in preset or a
    /// Mechvibes sound pack (see <see cref="TypingSoundPacks"/>). Keys are matched by scan code, like
    /// Mechvibes does, so a pack sounds the same whatever the keyboard layout.
    /// The audio output only runs while typing: it closes after a few idle seconds.
    /// </summary>
    public static class TypingSounds
    {
        private static readonly Mixer _mixer = new Mixer();
        private static DefaultAudioStream? _output;
        private static long _outputStarted;
        private static DispatcherTimer? _idleTimer;
        private static readonly Random _random = new Random();

        private static TypingSoundPack? _pack;
        private static string? _packId;          // what _pack was loaded from
        private static Task? _loading;
        private static string? _loadingId;

        public static void Initialize()
        {
            // Every TextBox and RichTextBox in the app; OnKeyDown picks the ones in tasks and sticky notes
            EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown), true);
            EventManager.RegisterClassHandler(typeof(TextBoxBase), UIElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocus), true);
        }

        /// <summary>Call after the typing sound settings change.</summary>
        public static void SettingsChanged()
        {
            if (!AppConfig.Settings.EnableTypingSounds)
            {
                StopOutput();
                _pack = null;
                _packId = null;
                return;
            }
            EnsurePack();
        }

        /// <summary>Plays a few keystrokes of the selected pack (even when typing sounds are off).</summary>
        public static async void PlayPreview()
        {
            var pack = await LoadAsync(AppConfig.Settings.TypingSoundPack);
            if (pack == null) return;
            // "hello world", a backspace and Enter, at a natural pace
            int[] keys = { 35, 18, 38, 38, 24, 57, 17, 24, 19, 38, 32, 14, 32, 28 };
            int[] gaps = { 0, 110, 95, 120, 105, 140, 120, 90, 115, 100, 130, 260, 200, 230 };
            for (int i = 0; i < keys.Length; i++)
            {
                if (gaps[i] > 0) await Task.Delay(gaps[i]);
                Play(pack, keys[i]);
            }
        }

        // --- input ---

        private static bool WantsSounds(object sender)
        {
            if (!AppConfig.Settings.EnableTypingSounds) return false;
            if (sender is not TextBoxBase box || box.IsReadOnly) return false;
            return Window.GetWindow(box) switch
            {
                TasksFlyoutWindow => AppConfig.Settings.TypingSoundsInTasks,
                StickyNoteWindow => AppConfig.Settings.TypingSoundsInNotes,
                _ => false
            };
        }

        // Getting ready as soon as a text box is clicked, so the first key isn't late
        private static void OnFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!ReferenceEquals(e.NewFocus, sender) || !WantsSounds(sender)) return;
            EnsurePack();
            StartOutput();
        }

        private static void OnKeyDown(object sender, KeyEventArgs e)
        {
            // Raised for each text box on the way down (one may hold another): only the focused one plays
            if (e.IsRepeat || !ReferenceEquals(Keyboard.FocusedElement, sender)) return;
            if (!WantsSounds(sender)) return;

            var key = e.Key switch
            {
                Key.System => e.SystemKey,
                Key.ImeProcessed => e.ImeProcessedKey,
                _ => e.Key
            };
            int code = ScanCode(key);
            if (code == 0) return;

            var pack = EnsurePack();
            if (pack != null) Play(pack, code);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        /// <summary>The key's scan code as Mechvibes numbers them (extended keys are 0xE0xx).</summary>
        public static int ScanCode(Key key)
        {
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0) return 0;
            const uint MAPVK_VK_TO_VSC_EX = 4;
            return (int)MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC_EX);
        }

        // --- playback ---

        private static void Play(TypingSoundPack pack, int code)
        {
            var sound = pack.Find(code, _random);
            if (sound == null) return;
            StartOutput();
            float volume = Math.Clamp(AppConfig.Settings.TypingSoundVolume, 0, 100) / 100f;
            float gain = volume * volume * 1.4f * pack.Gain;    // a gentler curve at the low end
            // A slightly different pitch each time, so repeated keys don't sound like a machine gun
            double pitch = pack.VaryPitch ? 0.97 + _random.NextDouble() * 0.06 : 1;
            _mixer.Add(sound, gain, pitch);
        }

        private static TypingSoundPack? EnsurePack()
        {
            string id = AppConfig.Settings.TypingSoundPack;
            if (_pack != null && _packId == id) return _pack;
            _ = LoadAsync(id);
            return _packId == id ? _pack : null;
        }

        private static Task<TypingSoundPack?> LoadAsync(string id)
        {
            if (_pack != null && _packId == id) return Task.FromResult<TypingSoundPack?>(_pack);
            if (_loading is Task<TypingSoundPack?> running && _loadingId == id) return running;

            var task = Task.Run(() =>
            {
                try { return TypingSoundPacks.Load(id); }
                catch (Exception ex) { Debug.WriteLine($"Typing sound pack failed to load: {ex}"); return null; }
            });
            _loading = task;
            _loadingId = id;
            task.ContinueWith(t =>
            {
                if (_loadingId != id) return;
                _loading = null;
                if (t.Result != null && AppConfig.Settings.TypingSoundPack == id)
                {
                    _pack = t.Result;
                    _packId = id;
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
            return task;
        }

        private static void StartOutput()
        {
            _idleTimer ??= CreateIdleTimer();
            _idleTimer.Stop();
            _idleTimer.Start();
            if (_output != null && _output.IsRunning) return;
            // Stopped by itself (no audio device?): don't retry on every key
            if (_output != null && Environment.TickCount64 - _outputStarted < 5000) return;
            _output?.Dispose();
            _outputStarted = Environment.TickCount64;

            // On Windows' "default output" rather than a fixed device, so the app's own output choice
            // (SteelSeries Sonar's mixes, Windows' app volume settings) applies, and Windows converts the
            // format for the device (some, like Sonar's, run at 8 channels and 96 kHz)
            _mixer.SetFormat(DefaultAudioStream.Format);
            _output = new DefaultAudioStream(_mixer);
        }

        private static DispatcherTimer CreateIdleTimer()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
            timer.Tick += (s, e) => StopOutput();
            return timer;
        }

        private static void StopOutput()
        {
            _idleTimer?.Stop();
            if (_output == null) return;
            _output.Dispose();
            _output = null;
            _mixer.Clear();
        }

        /// <summary>
        /// Mixes the keystrokes that are sounding, each resampled to the output rate (and pitch) as it plays.
        /// Hands WASAPI raw 32-bit float bytes (any channel count).
        /// </summary>
        private sealed class Mixer : IWaveProvider
        {
            private sealed class Voice
            {
                public TypingSound Sound = null!;
                public double Position, Step;
                public float Gain;
            }

            private readonly List<Voice> _voices = new List<Voice>();
            private const int MaxVoices = 24;

            public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

            public void SetFormat(WaveFormat format)
            {
                lock (_voices) WaveFormat = format;
            }

            public void Add(TypingSound sound, float gain, double pitch)
            {
                lock (_voices)
                {
                    if (_voices.Count >= MaxVoices) _voices.RemoveAt(0);
                    _voices.Add(new Voice { Sound = sound, Gain = gain, Step = (double)sound.Rate / WaveFormat.SampleRate * pitch });
                }
            }

            public void Clear()
            {
                lock (_voices) _voices.Clear();
            }

            private float[] _floats = new float[0];

            public int Read(byte[] bytes, int byteOffset, int byteCount)
            {
                int count = byteCount / 4;
                if (_floats.Length < count) _floats = new float[count];
                Mix(_floats, 0, count);
                Buffer.BlockCopy(_floats, 0, bytes, byteOffset, count * 4);
                return byteCount;
            }

            private void Mix(float[] buffer, int offset, int count)
            {
                Array.Clear(buffer, offset, count);
                int channels = WaveFormat.Channels;
                int frames = count / channels;
                bool stereo = channels >= 2;   // front left and right; any other speakers stay silent
                lock (_voices)
                {
                    for (int v = _voices.Count - 1; v >= 0; v--)
                    {
                        var voice = _voices[v];
                        var data = voice.Sound.Samples;
                        int last = data.Length - 1;
                        double pos = voice.Position;
                        for (int i = 0; i < frames; i++)
                        {
                            int index = (int)pos;
                            if (index >= last) { pos = data.Length; break; }
                            float frac = (float)(pos - index);
                            float sample = (data[index] + (data[index + 1] - data[index]) * frac) * voice.Gain;
                            int at = offset + i * channels;
                            buffer[at] += sample;
                            if (stereo) buffer[at + 1] += sample;
                            pos += voice.Step;
                        }
                        voice.Position = pos;
                        if (pos >= last) _voices.RemoveAt(v);
                    }
                }

                // Soft limit, so a burst of fast typing can't clip harshly
                for (int i = offset; i < offset + count; i++)
                {
                    float x = buffer[i];
                    if (x > 0.8f || x < -0.8f) buffer[i] = MathF.Sign(x) * (0.8f + 0.2f * MathF.Tanh((MathF.Abs(x) - 0.8f) / 0.2f));
                }
                // Always full: silence between keystrokes keeps the stream open
            }
        }
    }
}
