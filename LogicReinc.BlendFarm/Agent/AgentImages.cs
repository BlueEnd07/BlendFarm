using SkiaSharp;
using System;
using System.IO;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>Small previews of renders for agents (they see images, not files)</summary>
    public static class AgentImages
    {
        public const int DefaultMaxSize = 1024;
        public const int MaxMaxSize = 2048;

        /// <summary>Scales the bitmap to fit maxSize (never up). Returns the source itself unless scaled or copy is set.</summary>
        public static SKBitmap Fit(SKBitmap source, int maxSize, bool copy = false)
        {
            maxSize = Math.Max(16, Math.Min(MaxMaxSize, maxSize));
            int longest = Math.Max(source.Width, source.Height);
            if (longest <= maxSize)
                return copy ? source.Copy() : source;
            double scale = (double)maxSize / longest;
            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            return source.Resize(new SKImageInfo(width, height, source.ColorType, source.AlphaType), SKFilterQuality.Medium);
        }

        /// <summary>Encodes as JPEG when fully opaque (smaller), otherwise PNG (keeps transparency)</summary>
        public static (byte[] Data, string MimeType) Encode(SKBitmap bitmap)
        {
            bool opaque = IsOpaque(bitmap);
            using (SKImage image = SKImage.FromBitmap(bitmap))
            using (SKData data = image.Encode(opaque ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, opaque ? 90 : 100))
            {
                if (data == null)
                    throw new InvalidOperationException("Failed to encode the preview");
                return (data.ToArray(), opaque ? "image/jpeg" : "image/png");
            }
        }

        private static bool IsOpaque(SKBitmap bitmap)
        {
            if (bitmap.AlphaType == SKAlphaType.Opaque)
                return true;
            if (bitmap.BytesPerPixel != 4 || (bitmap.ColorType != SKColorType.Bgra8888 && bitmap.ColorType != SKColorType.Rgba8888))
                return false;
            ReadOnlySpan<byte> pixels = bitmap.GetPixelSpan();
            for (int i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 255)
                    return false;
            return true;
        }

        /// <summary>Reads an image file into a preview that fits maxSize, or null when the format can't be read (EXR, HDR, ...)</summary>
        public static SKBitmap LoadFile(string path, int maxSize)
        {
            if (!File.Exists(path))
                return null;
            SKBitmap decoded = SKBitmap.Decode(path);
            if (decoded == null)
                return null;
            SKBitmap fitted = Fit(decoded, maxSize);
            if (!ReferenceEquals(fitted, decoded))
                decoded.Dispose();
            return fitted;
        }
    }
}
