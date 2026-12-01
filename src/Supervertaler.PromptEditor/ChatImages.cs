using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Supervertaler.Core.Models;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// Images for Supervertaler Chat (step 2 of docs/design/memoq-chat-window.md):
    /// from the clipboard, a dropped or chosen file, made ready to send.
    ///
    /// <para>Every image is shrunk to at most <see cref="MaxSide"/> pixels on its
    /// long side and stored as PNG, or as JPEG when the PNG would be large (a photo).
    /// A 4K screenshot becomes a few hundred KB: the AI providers scale larger
    /// images down themselves anyway, so sending more only costs upload time and
    /// disk space in the saved chat, never answer quality.</para>
    ///
    /// <para>Scale: a file over <see cref="MaxFileBytes"/> is refused before it is
    /// decoded, and so is a picture over <see cref="MaxPixels"/> pixels, so a
    /// huge scan cannot take the window's memory.</para>
    /// </summary>
    internal static class ChatImages
    {
        internal const int MaxSide = 1600;
        internal const int MaxPerMessage = 10;
        internal const long MaxFileBytes = 30L * 1024 * 1024;
        internal const long MaxPixels = 100_000_000;

        /// <summary>Above this a PNG is re-encoded as JPEG: it is a photo, not a screenshot.</summary>
        private const int PngLimit = 1_500_000;

        private static readonly string[] Readable = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff" };

        /// <summary>True for files this chat can read as images.</summary>
        internal static bool IsImageFile(string path) =>
            Readable.Contains((Path.GetExtension(path) ?? "").ToLowerInvariant());

        /// <summary>
        /// Says why a file that looks like a picture cannot be used, or null.
        /// WebP and HEIC are common in downloads and from phones, and Windows'
        /// own image library cannot read them.
        /// </summary>
        internal static string UnreadablePictureReason(string path)
        {
            var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext == ".webp" || ext == ".heic" || ext == ".heif" || ext == ".avif")
                return Path.GetFileName(path) + ": " + ext.TrimStart('.').ToUpperInvariant()
                       + " pictures cannot be read here. Save it as PNG or JPEG first (or copy it and paste it).";
            return null;
        }

        /// <summary>An image file, made ready to send; null with <paramref name="problem"/> set when it cannot be used.</summary>
        internal static ImageAttachment FromFile(string path, out string problem)
        {
            problem = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) { problem = Path.GetFileName(path) + " was not found."; return null; }
                if (info.Length > MaxFileBytes)
                {
                    problem = Path.GetFileName(path) + " is larger than " + (MaxFileBytes / (1024 * 1024)) + " MB.";
                    return null;
                }
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false))
                {
                    return From(img, Path.GetFileName(path), out problem);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is OutOfMemoryException)
            {
                // GDI+ says OutOfMemory or ArgumentException for a file it cannot decode.
                problem = Path.GetFileName(path) + " could not be read as a picture.";
                return null;
            }
        }

        /// <summary>
        /// A picture from the clipboard or a file, shrunk and encoded. The caller
        /// keeps ownership of <paramref name="source"/>.
        /// </summary>
        internal static ImageAttachment From(Image source, string name, out string problem)
        {
            problem = null;
            if ((long)source.Width * source.Height > MaxPixels)
            {
                problem = name + " is too large a picture (" + source.Width + " × " + source.Height + " pixels).";
                return null;
            }

            var scale = Math.Min(1.0, (double)MaxSide / Math.Max(source.Width, source.Height));
            var w = Math.Max(1, (int)Math.Round(source.Width * scale));
            var h = Math.Max(1, (int)Math.Round(source.Height * scale));

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, w, h));
                }

                var png = Encode(bmp, ImageFormat.Png, null);
                if (png.Length <= PngLimit)
                    return new ImageAttachment { Data = png, MimeType = "image/png", FileName = AsName(name, ".png"), Width = w, Height = h };

                // A photo: JPEG, on white (JPEG has no transparency).
                using (var flat = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(flat))
                    {
                        g.Clear(Color.White);
                        g.DrawImage(bmp, 0, 0, w, h);
                    }
                    var jpeg = Encode(flat, ImageFormat.Jpeg, 88L);
                    return new ImageAttachment { Data = jpeg, MimeType = "image/jpeg", FileName = AsName(name, ".jpg"), Width = w, Height = h };
                }
            }
        }

        /// <summary>A small picture for the strip under the box or inside a message; the caller disposes it.</summary>
        internal static Image Thumbnail(byte[] data, int maxSide)
        {
            if (data == null) return null;
            try
            {
                using (var ms = new MemoryStream(data))
                using (var img = Image.FromStream(ms))
                {
                    var scale = Math.Min(1.0, (double)maxSide / Math.Max(img.Width, img.Height));
                    var w = Math.Max(1, (int)Math.Round(img.Width * scale));
                    var h = Math.Max(1, (int)Math.Round(img.Height * scale));
                    var thumb = new Bitmap(w, h);
                    using (var g = Graphics.FromImage(thumb))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, w, h);
                    }
                    return thumb;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is OutOfMemoryException || ex is ExternalException)
            {
                return null;
            }
        }

        private static byte[] Encode(Image img, ImageFormat format, long? quality)
        {
            using (var ms = new MemoryStream())
            {
                if (quality.HasValue)
                {
                    var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == format.Guid);
                    using (var p = new EncoderParameters(1))
                    {
                        p.Param[0] = new EncoderParameter(Encoder.Quality, quality.Value);
                        img.Save(ms, codec, p);
                    }
                }
                else
                {
                    img.Save(ms, format);
                }
                return ms.ToArray();
            }
        }

        private static string AsName(string name, string ext)
        {
            var stem = string.IsNullOrWhiteSpace(name) ? "image" : Path.GetFileNameWithoutExtension(name);
            return stem + ext;
        }
    }
}
