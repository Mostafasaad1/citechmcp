using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Tiny generated test images (ticket #16): a multi-colour PNG/BMP
    /// (decodable, non-blank) and a single-colour PNG (blank lane).</summary>
    internal static class TestImages
    {
        public static byte[] MakePng(int width, int height, bool blank = false)
        {
            return Make(width, height, ImageFormat.Png, blank);
        }

        public static byte[] MakeBmp(int width, int height, bool blank = false)
        {
            return Make(width, height, ImageFormat.Bmp, blank);
        }

        private static byte[] Make(int width, int height, ImageFormat format, bool blank)
        {
            using (var bitmap = new Bitmap(width, height))
            {
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        bitmap.SetPixel(x, y, blank
                            ? Color.White
                            : Color.FromArgb(255, 30 + x * 37 % 200, 40 + y * 53 % 200, 60 + (x + y) * 29 % 190));
                    }
                }

                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, format);
                    return stream.ToArray();
                }
            }
        }
    }
}
