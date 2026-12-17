using StbImageWriteSharp;

namespace Casazen.Infrastructure.Demo.Services;

// Invented pictures for the verifications of the demo: a drawn face and an identity card that read TEST, never a photo of a person.
internal static class DemoIdentityPictures
{
    public const string ContentType = "image/png";

    private static readonly IReadOnlyDictionary<char, string[]> Glyphs = new Dictionary<char, string[]>
    {
        ['C'] = ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
        ['D'] = ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
        ['E'] = ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
        ['F'] = ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
        ['I'] = ["11111", "00100", "00100", "00100", "00100", "00100", "11111"],
        ['L'] = ["10000", "10000", "10000", "10000", "10000", "10000", "11111"],
        ['M'] = ["10001", "11011", "10101", "10101", "10001", "10001", "10001"],
        ['N'] = ["10001", "11001", "10101", "10011", "10001", "10001", "10001"],
        ['O'] = ["01110", "10001", "10001", "10001", "10001", "10001", "01110"],
        ['S'] = ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
        ['T'] = ["11111", "00100", "00100", "00100", "00100", "00100", "00100"],
        ['U'] = ["10001", "10001", "10001", "10001", "10001", "10001", "01110"],
    };

    private static readonly (byte R, byte G, byte B)[] Skins = [(233, 196, 160), (198, 145, 105), (141, 94, 62)];

    private static readonly (byte R, byte G, byte B)[] Hairs = [(70, 45, 30), (30, 28, 26), (150, 110, 60)];

    // The same drawn person on the card and in the selfie, with marks an operator can compare (hair, glasses, a mole on the left cheek).
    public static byte[] Document(int seed)
    {
        var canvas = new Canvas(480, 300, (214, 228, 238));
        canvas.Fill(0, 0, 480, 44, (60, 90, 130));
        canvas.Text("DOCUMENTO DI TEST", 20, 12, 3, (255, 255, 255));
        canvas.Fill(24, 62, 140, 190, (236, 240, 244));
        Face(canvas, 94, 160, 46, Skins[seed % Skins.Length], Hairs[seed % Hairs.Length]);
        for (var line = 0; line < 6; line++)
            canvas.Fill(190, 70 + line * 28, line % 2 == 0 ? 250 : 190, 12, (150, 165, 180));
        canvas.Text("TEST", 190, 250, 4, (180, 40, 40));
        return canvas.Png();
    }

    public static byte[] Selfie(int seed)
    {
        var canvas = new Canvas(360, 440, (196, 206, 214));
        canvas.Fill(0, 300, 360, 140, (150, 160, 175));
        canvas.Fill(250, 40, 90, 120, (230, 232, 220));
        Face(canvas, 180, 210, 100, Skins[seed % Skins.Length], Hairs[seed % Hairs.Length]);
        canvas.Fill(0, 400, 360, 40, (60, 60, 60));
        canvas.Text("SELFIE DI TEST", 30, 408, 3, (255, 255, 255));
        return canvas.Png();
    }

    private static void Face(Canvas canvas, int x, int y, int r, (byte R, byte G, byte B) skin, (byte R, byte G, byte B) hair)
    {
        canvas.Ellipse(x, y + r * 17 / 10, r * 11 / 10, r * 6 / 10, (70, 110, 150));
        canvas.Fill(x - r * 18 / 100, y + r * 55 / 100, r * 36 / 100, r * 6 / 10, skin);
        canvas.Ellipse(x, y - r * 3 / 10, r * 62 / 100, r * 65 / 100, hair);
        canvas.Fill(x - r * 62 / 100, y - r * 3 / 10, r * 124 / 100, r * 85 / 100, hair);
        canvas.Ellipse(x, y, r / 2, r * 64 / 100, skin);
        canvas.Fill(x - r / 2, y - r * 64 / 100, r, r * 4 / 10, hair);
        var lens = Math.Max(3, r * 13 / 100);
        var rim = Math.Max(1, r / 30);
        foreach (var side in new[] { -1, 1 })
        {
            var eye = x + side * r / 5;
            canvas.Ring(eye, y - r / 10, lens, lens * 85 / 100, rim, (30, 30, 30));
            canvas.Ellipse(eye, y - r / 10, Math.Max(2, r / 20), Math.Max(2, r / 20), (60, 90, 60));
        }
        canvas.Fill(x - r / 14, y - r / 10, r / 7, rim, (30, 30, 30));
        canvas.Fill(x - Math.Max(1, r / 60), y, Math.Max(2, r / 30), r / 6, (170, 120, 95));
        canvas.Fill(x - r / 7, y + r * 3 / 10, r * 2 / 7, Math.Max(2, r / 25), (160, 70, 70));
        canvas.Ellipse(x - r * 31 / 100, y + r * 17 / 100, Math.Max(2, r / 40), Math.Max(2, r / 40), (90, 60, 40));
    }

    private sealed class Canvas
    {
        private readonly byte[] pixels;

        public Canvas(int width, int height, (byte R, byte G, byte B) background)
        {
            Width = width;
            Height = height;
            pixels = new byte[width * height * 3];
            Fill(0, 0, width, height, background);
        }

        public int Width { get; }

        public int Height { get; }

        public void Fill(int x, int y, int width, int height, (byte R, byte G, byte B) color)
        {
            for (var row = Math.Max(0, y); row < Math.Min(Height, y + height); row++)
            {
                for (var column = Math.Max(0, x); column < Math.Min(Width, x + width); column++)
                    Set(column, row, color);
            }
        }

        public void Ellipse(int centerX, int centerY, int radiusX, int radiusY, (byte R, byte G, byte B) color)
        {
            for (var row = centerY - radiusY; row <= centerY + radiusY; row++)
            {
                for (var column = centerX - radiusX; column <= centerX + radiusX; column++)
                {
                    var dx = (column - centerX) / (double)radiusX;
                    var dy = (row - centerY) / (double)radiusY;
                    if (dx * dx + dy * dy <= 1 && column >= 0 && column < Width && row >= 0 && row < Height)
                        Set(column, row, color);
                }
            }
        }

        public void Ring(int centerX, int centerY, int radiusX, int radiusY, int width, (byte R, byte G, byte B) color)
        {
            for (var row = centerY - radiusY; row <= centerY + radiusY; row++)
            {
                for (var column = centerX - radiusX; column <= centerX + radiusX; column++)
                {
                    var dx = (column - centerX) / (double)radiusX;
                    var dy = (row - centerY) / (double)radiusY;
                    var outer = dx * dx + dy * dy;
                    var ix = (column - centerX) / (double)Math.Max(1, radiusX - width);
                    var iy = (row - centerY) / (double)Math.Max(1, radiusY - width);
                    if (outer <= 1 && ix * ix + iy * iy >= 1 && column >= 0 && column < Width && row >= 0 && row < Height)
                        Set(column, row, color);
                }
            }
        }

        public void Text(string text, int x, int y, int scale, (byte R, byte G, byte B) color)
        {
            var left = x;
            foreach (var letter in text)
            {
                if (Glyphs.TryGetValue(letter, out var glyph))
                {
                    for (var row = 0; row < glyph.Length; row++)
                    {
                        for (var column = 0; column < glyph[row].Length; column++)
                        {
                            if (glyph[row][column] == '1')
                                Fill(left + column * scale, y + row * scale, scale, scale, color);
                        }
                    }
                }

                left += 6 * scale;
            }
        }

        public byte[] Png()
        {
            using var output = new MemoryStream();
            new ImageWriter().WritePng(pixels, Width, Height, ColorComponents.RedGreenBlue, output);
            return output.ToArray();
        }

        private void Set(int x, int y, (byte R, byte G, byte B) color)
        {
            var index = (y * Width + x) * 3;
            pixels[index] = color.R;
            pixels[index + 1] = color.G;
            pixels[index + 2] = color.B;
        }
    }
}
