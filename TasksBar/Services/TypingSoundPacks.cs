using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using NAudio.Vorbis;
using NAudio.Wave;

namespace TasksBar.Services
{
    /// <summary>One keystroke sound: mono samples at their own rate.</summary>
    public sealed class TypingSound
    {
        public float[] Samples { get; }
        public int Rate { get; }
        public TypingSound(float[] samples, int rate) { Samples = samples; Rate = rate; }
    }

    /// <summary>A loaded set of keystroke sounds, by scan code.</summary>
    public sealed class TypingSoundPack
    {
        public Dictionary<int, TypingSound> Keys { get; } = new Dictionary<int, TypingSound>();

        /// <summary>Used for keys the pack doesn't define (and every key, for the presets).</summary>
        public List<TypingSound> Common { get; } = new List<TypingSound>();

        /// <summary>Evens out how loud different packs are.</summary>
        public float Gain { get; set; } = 1;

        /// <summary>Whether to vary the pitch a little on each key (the presets already vary).</summary>
        public bool VaryPitch { get; set; } = true;

        public TypingSound? Find(int code, Random random)
        {
            if (Keys.TryGetValue(code, out var sound)) return sound;
            return Common.Count > 0 ? Common[random.Next(Common.Count)] : null;
        }
    }

    public record TypingSoundPackInfo(string Id, string Name, string Group);

    /// <summary>
    /// Where typing sound packs come from: TasksBar's own presets (made by <see cref="TypingSynth"/>),
    /// packs imported into TasksBar, and Mechvibes' packs on this PC (its custom packs folder and the
    /// packs that come with Mechvibes, read straight from its install). Ids are "preset:name",
    /// "folder:path" and "mechvibes:pack folder".
    /// </summary>
    public static class TypingSoundPacks
    {
        public const string DefaultId = "preset:thock";

        public static string ImportedFolder => AppPaths.File("sound_packs");

        public static List<TypingSoundPackInfo> List()
        {
            var result = TypingSynth.Presets.Select(p => new TypingSoundPackInfo("preset:" + p.Key, p.Name, "TasksBar")).ToList();

            foreach (var dir in PackFolders(ImportedFolder))
                result.Add(new TypingSoundPackInfo("folder:" + dir, PackName(File.ReadAllText(Path.Combine(dir, "config.json")), dir), "Imported"));

            foreach (var custom in MechvibesCustomFolders())
                foreach (var dir in PackFolders(custom))
                    result.Add(new TypingSoundPackInfo("folder:" + dir, PackName(File.ReadAllText(Path.Combine(dir, "config.json")), dir), "Mechvibes"));

            if (MechvibesAsar() is string asar)
            {
                try
                {
                    var archive = new Asar(asar);
                    foreach (var pack in archive.List("src/audio"))
                    {
                        var config = archive.Read($"src/audio/{pack}/config.json");
                        if (config != null)
                            result.Add(new TypingSoundPackInfo("mechvibes:" + pack, PackName(System.Text.Encoding.UTF8.GetString(config), pack), "Mechvibes"));
                    }
                }
                catch { /* A Mechvibes update changed its files: just skip its built-in packs */ }
            }
            return result;
        }

        public static TypingSoundPack? Load(string id)
        {
            if (id.StartsWith("preset:")) return TypingSynth.Create(id.Substring(7));
            if (id.StartsWith("folder:"))
            {
                string dir = id.Substring(7);
                string config = Path.Combine(dir, "config.json");
                if (!File.Exists(config)) return null;
                return LoadMechvibes(File.ReadAllText(config), name => File.Exists(Path.Combine(dir, name)) ? File.ReadAllBytes(Path.Combine(dir, name)) : null);
            }
            if (id.StartsWith("mechvibes:") && MechvibesAsar() is string asar)
            {
                string pack = id.Substring(10);
                var archive = new Asar(asar);
                var config = archive.Read($"src/audio/{pack}/config.json");
                if (config == null) return null;
                return LoadMechvibes(System.Text.Encoding.UTF8.GetString(config), name => archive.Read($"src/audio/{pack}/{name}"));
            }
            return null;
        }

        /// <summary>
        /// Copies a Mechvibes pack (its config.json, or a .zip of it) into TasksBar's own packs.
        /// Returns the new pack's id.
        /// </summary>
        public static string Import(string path)
        {
            Directory.CreateDirectory(ImportedFolder);
            string target;
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string temp = Path.Combine(Path.GetTempPath(), "tasksbar-pack-" + Guid.NewGuid().ToString("N"));
                ZipFile.ExtractToDirectory(path, temp);
                try
                {
                    string? config = Directory.GetFiles(temp, "config.json", SearchOption.AllDirectories).OrderBy(f => f.Length).FirstOrDefault()
                        ?? throw new InvalidDataException("This zip has no config.json, so it isn't a Mechvibes sound pack.");
                    target = CopyPack(Path.GetDirectoryName(config)!, Path.GetFileNameWithoutExtension(path));
                }
                finally { try { Directory.Delete(temp, true); } catch { } }
            }
            else
            {
                string dir = Path.GetDirectoryName(path)!;
                target = CopyPack(dir, Path.GetFileName(dir));
            }

            // Check it loads before keeping it
            if (Load("folder:" + target) is not TypingSoundPack pack || (pack.Keys.Count == 0 && pack.Common.Count == 0))
            {
                try { Directory.Delete(target, true); } catch { }
                throw new InvalidDataException("No sounds could be read from this pack.");
            }
            return "folder:" + target;
        }

        private static string CopyPack(string from, string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            string target = Path.Combine(ImportedFolder, name);
            for (int i = 2; Directory.Exists(target); i++) target = Path.Combine(ImportedFolder, $"{name} {i}");
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            return target;
        }

        // --- Mechvibes ---

        private static IEnumerable<string> PackFolders(string root)
        {
            if (!Directory.Exists(root)) return Array.Empty<string>();
            return Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, "config.json"))).OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
        }

        private static string PackName(string configJson, string fallback)
        {
            try
            {
                using var doc = JsonDocument.Parse(configJson);
                if (doc.RootElement.TryGetProperty("name", out var name) && name.GetString() is string s && s.Trim().Length > 0) return s.Trim();
            }
            catch { }
            return Path.GetFileName(fallback);
        }

        private static IEnumerable<string> MechvibesCustomFolders()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, "mechvibes_custom");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mechvibes", "custom");
        }

        // Mechvibes' install, found through its uninstall entry (it can be installed anywhere)
        private static string? MechvibesAsar()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Mechvibes")
            };
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                try
                {
                    using var uninstall = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall == null) continue;
                    foreach (var name in uninstall.GetSubKeyNames())
                    {
                        using var key = uninstall.OpenSubKey(name);
                        if (key?.GetValue("DisplayName") is not string display || !display.StartsWith("Mechvibes", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.GetValue("InstallLocation") is string location && location.Length > 0) candidates.Add(location);
                        if (key.GetValue("DisplayIcon") is string icon && icon.Length > 0)
                            candidates.Add(Path.GetDirectoryName(icon.Split(',')[0].Trim('"')) ?? "");
                    }
                }
                catch { }
            }
            return candidates.Select(c => Path.Combine(c, "resources", "app.asar")).FirstOrDefault(File.Exists);
        }

        /// <summary>
        /// Reads a Mechvibes config.json: "single" packs have one sound file and each key is a
        /// [start ms, length ms] slice of it; "multi" packs name a file per key.
        /// </summary>
        private static TypingSoundPack? LoadMechvibes(string configJson, Func<string, byte[]?> readFile)
        {
            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("defines", out var defines) || defines.ValueKind != JsonValueKind.Object) return null;
            string type = root.TryGetProperty("key_define_type", out var t) ? t.GetString() ?? "single" : "single";
            var pack = new TypingSoundPack();

            if (type == "multi")
            {
                var byFile = new Dictionary<string, TypingSound?>(StringComparer.OrdinalIgnoreCase);
                foreach (var define in defines.EnumerateObject())
                {
                    if (!int.TryParse(define.Name, out int code) || define.Value.ValueKind != JsonValueKind.String) continue;
                    string file = define.Value.GetString()!;
                    if (!byFile.TryGetValue(file, out var sound))
                    {
                        var bytes = readFile(file);
                        sound = bytes != null ? Decode(bytes, file) : null;
                        byFile[file] = sound;
                    }
                    if (sound != null) pack.Keys[code] = sound;
                }
            }
            else
            {
                string? file = root.TryGetProperty("sound", out var s) ? s.GetString() : null;
                var bytes = file != null ? readFile(file) : null;
                if (bytes == null) return null;
                var whole = Decode(bytes, file!);
                if (whole == null) return null;

                var slices = new Dictionary<(double, double), TypingSound>();
                foreach (var define in defines.EnumerateObject())
                {
                    if (!int.TryParse(define.Name, out int code) || define.Value.ValueKind != JsonValueKind.Array || define.Value.GetArrayLength() < 2) continue;
                    double start = define.Value[0].GetDouble(), length = define.Value[1].GetDouble();
                    if (!slices.TryGetValue((start, length), out var slice))
                    {
                        int from = (int)(start / 1000 * whole.Rate), count = (int)(length / 1000 * whole.Rate);
                        from = Math.Clamp(from, 0, whole.Samples.Length);
                        count = Math.Clamp(count, 0, whole.Samples.Length - from);
                        if (count < 16) continue;
                        var data = new float[count];
                        Array.Copy(whole.Samples, from, data, 0, count);
                        // A few ms fade at the end, so a cut mid-sound doesn't click
                        int fade = Math.Min(count, whole.Rate / 200);
                        for (int i = 0; i < fade; i++) data[count - 1 - i] *= (float)i / fade;
                        slice = new TypingSound(data, whole.Rate);
                        slices[(start, length)] = slice;
                    }
                    pack.Keys[code] = slice;
                }
            }

            // Keys the pack leaves out (it may skip the numpad, say) borrow the letters' sounds
            foreach (int letter in new[] { 30, 31, 32, 33, 34, 35, 36, 37, 38 })
                if (pack.Keys.TryGetValue(letter, out var sound) && !pack.Common.Contains(sound)) pack.Common.Add(sound);
            if (pack.Common.Count == 0) pack.Common.AddRange(pack.Keys.Values.Distinct().Take(8));

            // Packs are recorded at very different levels: bring the loudest peak to a common level
            float peak = 0;
            foreach (var sound in pack.Keys.Values.Distinct())
                foreach (var x in sound.Samples) peak = Math.Max(peak, Math.Abs(x));
            if (peak > 0.001f) pack.Gain = Math.Clamp(0.7f / peak, 0.3f, 4f);
            return pack;
        }

        private static TypingSound? Decode(byte[] bytes, string name)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                string ext = Path.GetExtension(name).ToLowerInvariant();
                WaveStream reader = ext switch
                {
                    ".ogg" => new VorbisWaveReader(stream),
                    ".wav" => new WaveFileReader(stream),
                    _ => new NAudio.Wave.StreamMediaFoundationReader(stream)
                };
                using (reader)
                {
                    var provider = reader.ToSampleProvider();
                    int channels = provider.WaveFormat.Channels;
                    var samples = new List<float>();
                    var buffer = new float[provider.WaveFormat.SampleRate * channels];
                    int read;
                    while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        for (int i = 0; i + channels <= read; i += channels)
                        {
                            float sum = 0;
                            for (int c = 0; c < channels; c++) sum += buffer[i + c];
                            samples.Add(sum / channels);
                        }
                    }
                    return samples.Count > 0 ? new TypingSound(samples.ToArray(), provider.WaveFormat.SampleRate) : null;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Reads files out of an Electron .asar archive (how Mechvibes ships its packs).</summary>
        private sealed class Asar
        {
            private readonly string _path;
            private readonly JsonElement _root;
            private readonly long _dataStart;

            public Asar(string path)
            {
                _path = path;
                using var file = File.OpenRead(path);
                using var reader = new BinaryReader(file);
                reader.ReadUInt32();                        // size of the next field
                uint headerSize = reader.ReadUInt32();      // the header pickle
                reader.ReadUInt32();                        // the pickle's payload size
                int jsonLength = reader.ReadInt32();
                var json = reader.ReadBytes(jsonLength);
                _root = JsonDocument.Parse(json).RootElement.Clone();
                _dataStart = 8 + headerSize;
            }

            private JsonElement? Entry(string path)
            {
                var node = _root;
                foreach (var part in path.Split('/'))
                {
                    if (!node.TryGetProperty("files", out var files) || !files.TryGetProperty(part, out var child)) return null;
                    node = child;
                }
                return node;
            }

            public IEnumerable<string> List(string folder)
            {
                if (Entry(folder) is JsonElement dir && dir.TryGetProperty("files", out var files))
                    foreach (var child in files.EnumerateObject())
                        if (child.Value.TryGetProperty("files", out _)) yield return child.Name;
            }

            public byte[]? Read(string path)
            {
                if (Entry(path) is not JsonElement entry || !entry.TryGetProperty("size", out var size)) return null;
                if (entry.TryGetProperty("unpacked", out var unpacked) && unpacked.ValueKind == JsonValueKind.True)
                {
                    string loose = Path.Combine(_path + ".unpacked", path.Replace('/', Path.DirectorySeparatorChar));
                    return File.Exists(loose) ? File.ReadAllBytes(loose) : null;
                }
                if (!entry.TryGetProperty("offset", out var offsetValue) || !long.TryParse(offsetValue.GetString(), out long offset)) return null;

                using var file = File.OpenRead(_path);
                file.Position = _dataStart + offset;
                var bytes = new byte[size.GetInt64()];
                int done = 0;
                while (done < bytes.Length)
                {
                    int n = file.Read(bytes, done, bytes.Length - done);
                    if (n <= 0) return null;
                    done += n;
                }
                return bytes;
            }
        }
    }
}
