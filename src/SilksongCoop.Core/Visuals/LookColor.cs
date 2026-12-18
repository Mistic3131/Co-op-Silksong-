using System;

namespace SilksongCoop.Core.Visuals
{
    /// <summary>
    /// Immutable sRGB colour value in the 0..255 range, with a small hex parser/formatter used by
    /// the player look feature (<c>[Look] DressColor</c> in the config and the <c>PlayerLook</c> packet).
    /// </summary>
    public readonly struct LookColor : IEquatable<LookColor>
    {
        /// <summary>The game's own red dress (no hue shift; slot-default look).</summary>
        public static readonly LookColor Default = new LookColor(255, 0, 0, 255);

        /// <summary>Red channel, 0..255.</summary>
        public byte R { get; }

        /// <summary>Green channel, 0..255.</summary>
        public byte G { get; }

        /// <summary>Blue channel, 0..255.</summary>
        public byte B { get; }

        /// <summary>Alpha channel, 0..255.</summary>
        public byte A { get; }

        /// <summary>Creates a colour from 0..255 channels.</summary>
        public LookColor(byte r, byte g, byte b, byte a = 255)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        /// <summary>True when the colour is fully transparent or pure black (never applied).</summary>
        public bool IsEmpty => (R == 0 && G == 0 && B == 0) || A == 0;

        /// <summary>Red channel in [0, 1].</summary>
        public float Rf => R / 255f;
        /// <summary>Green channel in [0, 1].</summary>
        public float Gf => G / 255f;
        /// <summary>Blue channel in [0, 1].</summary>
        public float Bf => B / 255f;
        /// <summary>Alpha channel in [0, 1].</summary>
        public float Af => A / 255f;

        /// <summary>
        /// Parses <c>#RRGGBB</c>, <c>RRGGBB</c>, <c>#RGB</c> or <c>RGB</c> (case-insensitive; optional
        /// <c>#RRGGBBAA</c>). Returns false for anything else; <paramref name="color"/> is then default.
        /// </summary>
        public static bool TryParseHex(string? text, out LookColor color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string s = text!.Trim();
            if (s.Length > 0 && s[0] == '#') s = s.Substring(1);
            if (s.Length != 3 && s.Length != 6 && s.Length != 8) return false;

            if (s.Length == 3)
            {
                if (!TryHexNibble(s[0], out int r) || !TryHexNibble(s[1], out int g) || !TryHexNibble(s[2], out int b))
                    return false;
                color = new LookColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
                return true;
            }

            if (!TryHexByte(s, 0, out byte rr) || !TryHexByte(s, 2, out byte gg) ||
                !TryHexByte(s, 4, out byte bb))
                return false;
            byte aa = 255;
            if (s.Length == 8 && !TryHexByte(s, 6, out aa)) return false;

            color = new LookColor(rr, gg, bb, aa);
            return true;
        }

        /// <summary>Formats the colour as <c>#RRGGBB</c> (alpha is omitted).</summary>
        public string ToHexString() => $"#{R:X2}{G:X2}{B:X2}";

        /// <summary>Returns the colour shifted along the hue wheel by <paramref name="hueShift"/> (fraction of a turn).</summary>
        public LookColor WithHueShift(float hueShift)
        {
            PaletteSwapMath.ApplyHueShift(Rf, Gf, Bf, hueShift, out float r, out float g, out float b);
            return new LookColor(
                (byte)Math.Clamp((int)Math.Round(r * 255f), 0, 255),
                (byte)Math.Clamp((int)Math.Round(g * 255f), 0, 255),
                (byte)Math.Clamp((int)Math.Round(b * 255f), 0, 255),
                A);
        }

        /// <summary>
        /// Hue shift (fraction of a turn, 0..1) that turns the default red dress into this colour.
        /// Defaults to <c>PaletteSwapMath.Player1HueShift</c> (0) for achromatic or empty colours.
        /// </summary>
        public float ComputeDressHueShift()
        {
            if (IsEmpty) return PaletteSwapMath.Player1HueShift;
            PaletteSwapMath.RgbToHsv(Rf, Gf, Bf, out float h, out float s, out _);
            if (s < 1e-4f) return PaletteSwapMath.Player1HueShift;

            // The game's red cloak sits at hue 0.0; the hue-shift shader adds _HueShift as a turn.
            float shift = h % 1f;
            if (shift < 0f) shift += 1f;
            return shift >= 1f ? 0f : shift;
        }

        /// <inheritdoc />
        public bool Equals(LookColor other) => R == other.R && G == other.G && B == other.B && A == other.A;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is LookColor other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => (R << 24) | (G << 16) | (B << 8) | A;

        /// <inheritdoc />
        public override string ToString() => ToHexString();

        /// <summary>Equality operator.</summary>
        public static bool operator ==(LookColor left, LookColor right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(LookColor left, LookColor right) => !left.Equals(right);

        private static bool TryHexNibble(char c, out int value)
        {
            if (c >= '0' && c <= '9') { value = c - '0'; return true; }
            if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
            if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
            value = 0;
            return false;
        }

        private static bool TryHexByte(string s, int index, out byte value)
        {
            if (!TryHexNibble(s[index], out int hi) || !TryHexNibble(s[index + 1], out int lo))
            {
                value = 0;
                return false;
            }
            value = (byte)((hi << 4) | lo);
            return true;
        }
    }
}
