using System;
using System.Collections.Generic;

namespace TasksBar.Services
{
    /// <summary>
    /// TasksBar's own typing sound presets, synthesized when loaded (nothing recorded is shipped).
    /// Each key press is built from a few parts: a short filtered noise burst for the impact, a
    /// decaying tone for the body, and a softer second hit for the key coming back up.
    /// Every preset makes several variations, picked at random, so typing never sounds looped.
    /// </summary>
    public static class TypingSynth
    {
        public record Preset(string Key, string Name);

        public static readonly IReadOnlyList<Preset> Presets = new[]
        {
            new Preset("thock", "Thock (deep, muted)"),
            new Preset("creamy", "Creamy (smooth, marbly)"),
            new Preset("clicky", "Clicky (crisp, like blue switches)"),
            new Preset("typewriter", "Typewriter"),
            new Preset("bubble", "Bubble pops"),
            new Preset("soft", "Soft tap (quiet)"),
        };

        private const int Rate = 44100;
        private const int Space = 57, Enter = 28, Backspace = 14, NumpadEnter = 0xE01C;

        public static TypingSoundPack? Create(string key)
        {
            Func<Kind, Random, float[]>? make = key switch
            {
                "thock" => Thock,
                "creamy" => Creamy,
                "clicky" => Clicky,
                "typewriter" => Typewriter,
                "bubble" => Bubble,
                "soft" => Soft,
                _ => null
            };
            if (make == null) return null;

            var pack = new TypingSoundPack { VaryPitch = false };
            var random = new Random(StableSeed(key));   // the same sounds every time
            for (int i = 0; i < 10; i++) pack.Common.Add(Finish(make(Kind.Key, random)));

            var space = Finish(make(Kind.Space, random));
            var enter = Finish(make(Kind.Enter, random));
            var back = Finish(make(Kind.Backspace, random));
            pack.Keys[Space] = space;
            pack.Keys[Enter] = enter;
            pack.Keys[NumpadEnter] = enter;
            pack.Keys[Backspace] = back;
            return pack;
        }

        private enum Kind { Key, Space, Enter, Backspace }

        // string.GetHashCode changes every run
        private static int StableSeed(string text)
        {
            int seed = 17;
            foreach (char c in text) seed = seed * 31 + c;
            return seed & 0x7FFFFFFF;
        }

        // --- presets ---

        // Low and rounded, like lubed linear switches on a dampened board
        private static float[] Thock(Kind kind, Random r)
        {
            double v = Vary(r, 0.08);
            double f = kind switch { Kind.Space => 125, Kind.Enter => 160, Kind.Backspace => 175, _ => 205 } * v;
            double length = kind == Kind.Space ? 0.26 : 0.2;
            var s = new float[(int)(Rate * length)];

            Tone(s, 0, f, f * 0.72, 0.025, 0.001, kind == Kind.Space ? 0.04 : 0.024, 0.55);
            Noise(s, 0, r, 0.0008, 0.006, 0.55, Filter.LowPass(1400 * v, 0.7));
            Noise(s, 0, r, 0.0003, 0.0015, 0.12, Filter.BandPass(3200 * v, 1.2));
            if (kind == Kind.Space)
                Noise(s, 0.004, r, 0.002, 0.035, 0.12, Filter.BandPass(850, 3));   // stabilizer rattle

            // Key coming back up, softer
            double up = Pick(r, 0.075, 0.1) + (kind == Kind.Space ? 0.03 : 0);
            Tone(s, up, f * 1.15, f * 0.9, 0.02, 0.001, 0.015, 0.2);
            Noise(s, up, r, 0.0006, 0.004, 0.22, Filter.LowPass(1800 * v, 0.7));
            return s;
        }

        // Smooth and slightly higher, with a soft "marbly" top end
        private static float[] Creamy(Kind kind, Random r)
        {
            double v = Vary(r, 0.07);
            double f = kind switch { Kind.Space => 210, Kind.Enter => 270, Kind.Backspace => 290, _ => 330 } * v;
            var s = new float[(int)(Rate * 0.2)];

            Noise(s, 0, r, 0.0015, 0.011, 0.6, Filter.LowPass(950 * v, 0.9));
            Tone(s, 0, f, f * 0.85, 0.02, 0.0015, kind == Kind.Space ? 0.03 : 0.016, 0.28);
            Noise(s, 0.001, r, 0.0008, 0.004, 0.18, Filter.BandPass(1900 * v, 2));

            double up = Pick(r, 0.08, 0.105);
            Noise(s, up, r, 0.001, 0.007, 0.22, Filter.LowPass(1200 * v, 0.9));
            Tone(s, up, f * 1.1, f, 0.015, 0.001, 0.01, 0.1);
            return s;
        }

        // A sharp double click (the click jacket) on top of a light bottom-out
        private static float[] Clicky(Kind kind, Random r)
        {
            double v = Vary(r, 0.06);
            var s = new float[(int)(Rate * 0.18)];
            double clickGain = kind == Kind.Space ? 0.45 : 0.7;

            Noise(s, 0, r, 0.0002, 0.0012, clickGain, Filter.HighPass(3000 * v, 0.7));
            Noise(s, 0.0035 * v, r, 0.0002, 0.0012, clickGain * 0.8, Filter.HighPass(3400 * v, 0.7));
            Noise(s, 0, r, 0.0002, 0.003, 0.25, Filter.BandPass(5200 * v, 6));
            double bottom = 0.011 * v;
            Noise(s, bottom, r, 0.0005, 0.005, 0.32, Filter.LowPass(2200, 0.7));
            double f = kind switch { Kind.Space => 170, Kind.Enter => 230, _ => 290 } * v;
            Tone(s, bottom, f, f * 0.8, 0.015, 0.001, kind == Kind.Space ? 0.03 : 0.012, 0.3);

            double up = Pick(r, 0.07, 0.09);
            Noise(s, up, r, 0.0002, 0.0012, clickGain * 0.45, Filter.HighPass(3200 * v, 0.7));
            return s;
        }

        // A hard strike with a metallic ring; Enter adds the carriage bell
        private static float[] Typewriter(Kind kind, Random r)
        {
            double v = Vary(r, 0.05);
            var s = new float[(int)(Rate * (kind == Kind.Enter ? 0.9 : 0.22))];

            Noise(s, 0, r, 0.0002, 0.002, 0.75, Filter.HighPass(1800 * v, 0.7));
            Tone(s, 0, 125 * v, 95 * v, 0.02, 0.001, 0.016, 0.45);
            if (kind != Kind.Space)
            {
                foreach (var (freq, gain) in new[] { (1730.0, 0.1), (2870.0, 0.08), (4120.0, 0.06) })
                    Tone(s, 0.0005, freq * v, freq * v, 1, 0.0005, 0.03, gain);
            }
            // The type bar landing back
            Noise(s, Pick(r, 0.05, 0.065), r, 0.0003, 0.003, 0.3, Filter.BandPass(1500 * v, 1.5));

            if (kind == Kind.Enter)
            {
                Tone(s, 0.08, 2093, 2093, 1, 0.001, 0.35, 0.22);   // ding
                Tone(s, 0.08, 5310, 5310, 1, 0.001, 0.12, 0.07);
                Noise(s, 0.2, r, 0.03, 0.12, 0.12, Filter.BandPass(700, 1));   // carriage sliding back
            }
            return s;
        }

        // Little water-drop pops: a tone sweeping quickly upward
        private static float[] Bubble(Kind kind, Random r)
        {
            double f = kind switch { Kind.Space => 210, Kind.Enter => 260, Kind.Backspace => 700, _ => Pick(r, 320, 520) };
            var s = new float[(int)(Rate * 0.16)];
            if (kind == Kind.Backspace)
                Tone(s, 0, f, f * 0.45, 0.03, 0.0008, 0.022, 0.55);    // pops backwards
            else
                Tone(s, 0, f, f * (kind == Kind.Space ? 2.4 : 3), kind == Kind.Space ? 0.035 : 0.025, 0.0008, kind == Kind.Space ? 0.03 : 0.018, 0.55);
            if (kind == Kind.Enter)
                Tone(s, 0.06, f * 1.5, f * 4.5, 0.025, 0.0008, 0.02, 0.45);
            Noise(s, 0, r, 0.0002, 0.001, 0.06, Filter.HighPass(2000, 0.7));
            return s;
        }

        // Barely there: a short, muted tap
        private static float[] Soft(Kind kind, Random r)
        {
            double v = Vary(r, 0.08);
            var s = new float[(int)(Rate * 0.08)];
            Noise(s, 0, r, 0.0005, kind == Kind.Space ? 0.006 : 0.003, 0.4, Filter.LowPass(2300 * v, 0.7));
            Tone(s, 0, 480 * v, 400 * v, 0.01, 0.0008, 0.006, 0.14);
            return s;
        }

        // --- building blocks ---

        private static double Vary(Random r, double amount) => 1 + (r.NextDouble() * 2 - 1) * amount;
        private static double Pick(Random r, double min, double max) => min + r.NextDouble() * (max - min);

        /// <summary>Adds a sine sweeping from <paramref name="from"/> to <paramref name="to"/> Hz over <paramref name="sweep"/> s, with an attack and exponential decay.</summary>
        private static void Tone(float[] s, double at, double from, double to, double sweep, double attack, double decay, double gain)
        {
            int start = (int)(at * Rate);
            double phase = 0;
            for (int i = start; i < s.Length; i++)
            {
                double t = (double)(i - start) / Rate;
                double env = Envelope(t, attack, decay);
                if (env < 0.0005 && t > attack) break;
                double f = t < sweep ? from + (to - from) * (t / sweep) : to;
                phase += 2 * Math.PI * f / Rate;
                s[i] += (float)(Math.Sin(phase) * env * gain);
            }
        }

        /// <summary>Adds filtered white noise with an attack and exponential decay.</summary>
        private static void Noise(float[] s, double at, Random r, double attack, double decay, double gain, Filter filter)
        {
            int start = (int)(at * Rate);
            for (int i = start; i < s.Length; i++)
            {
                double t = (double)(i - start) / Rate;
                double env = Envelope(t, attack, decay);
                if (env < 0.0005 && t > attack) break;
                double x = filter.Process(r.NextDouble() * 2 - 1);
                s[i] += (float)(x * env * gain);
            }
        }

        private static double Envelope(double t, double attack, double decay) =>
            t < attack ? t / attack : Math.Exp(-(t - attack) / decay);

        /// <summary>Peak to a common level and a short fade at the end.</summary>
        private static TypingSound Finish(float[] s)
        {
            float peak = 0;
            foreach (var x in s) peak = Math.Max(peak, Math.Abs(x));
            float scale = peak > 0 ? 0.6f / peak : 1;
            int fade = Rate / 200;
            for (int i = 0; i < s.Length; i++)
            {
                s[i] *= scale;
                int fromEnd = s.Length - 1 - i;
                if (fromEnd < fade) s[i] *= (float)fromEnd / fade;
            }
            return new TypingSound(s, Rate);
        }

        /// <summary>A biquad filter (RBJ cookbook).</summary>
        private sealed class Filter
        {
            private readonly double _b0, _b1, _b2, _a1, _a2;
            private double _x1, _x2, _y1, _y2;

            private Filter(double b0, double b1, double b2, double a0, double a1, double a2)
            {
                _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
            }

            public static Filter LowPass(double freq, double q)
            {
                var (cos, alpha) = Coefficients(freq, q);
                return new Filter((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
            }

            public static Filter HighPass(double freq, double q)
            {
                var (cos, alpha) = Coefficients(freq, q);
                return new Filter((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
            }

            public static Filter BandPass(double freq, double q)
            {
                var (cos, alpha) = Coefficients(freq, q);
                return new Filter(alpha, 0, -alpha, 1 + alpha, -2 * cos, 1 - alpha);
            }

            private static (double Cos, double Alpha) Coefficients(double freq, double q)
            {
                double w = 2 * Math.PI * Math.Min(freq, Rate * 0.45) / Rate;
                return (Math.Cos(w), Math.Sin(w) / (2 * q));
            }

            public double Process(double x)
            {
                double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
                return y;
            }
        }
    }
}
