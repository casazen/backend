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

    public static byte[] Document(int seed)
    {
        var canvas = new Canvas(480, 300, (222, 233, 242));
        canvas.Fill(0, 0, 480, 44, (40, 82, 120));
        canvas.Text("DOCUMENTO DI TEST", 20, 12, 3, (255, 255, 255));
        canvas.Fill(24, 70, 140, 180, (200, 208, 216));
        Face(canvas, 94, 150, 34, Skins[seed % Skins.Length]);
        for (var line = 0; line < 5; line++)
            canvas.Fill(190, 84 + line * 32, line % 2 == 0 ? 250 : 190, 12, (150, 165, 180));
        canvas.Text("TEST", 190, 250, 4, (180, 40, 40));
        return canvas.Png();
    }

    public static byte[] Selfie(int seed)
    {
        var canvas = new Canvas(360, 440, (236, 228, 214));
        Face(canvas, 180, 200, 80, Skins[seed % Skins.Length]);
        canvas.Fill(0, 380, 360, 60, (60, 60, 60));
        canvas.Text("SELFIE DI TEST", 30, 398, 3, (255, 255, 255));
        return canvas.Png();
    }

    private static void Face(Canvas canvas, int x, int y, int radius, (byte R, byte G, byte B) skin)
    {
        canvas.Ellipse(x, y + radius * 2, radius * 2, radius, (70, 90, 120));
        canvas.Ellipse(x, y, radius, radius, skin);
        canvas.Ellipse(x - radius / 3, y - radius / 5, Math.Max(2, radius / 9), Math.Max(2, radius / 9), (40, 40, 40));
        canvas.Ellipse(x + radius / 3, y - radius / 5, Math.Max(2, radius / 9), Math.Max(2, radius / 9), (40, 40, 40));
        canvas.Fill(x - radius / 3, y + radius / 3, radius * 2 / 3, Math.Max(2, radius / 12), (150, 70, 70));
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
