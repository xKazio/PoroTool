using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Downloads CDN images and hands out downscaled thumbnails. Three tiers:
    /// an in-memory cache (instant), a disk cache under LocalAppData (survives
    /// restarts, so icons only ever download once), and the network. The cache
    /// owns every Image it returns - controls only borrow them and must never
    /// dispose them. Champion icons are kept for the session; splash thumbnails
    /// are cleared from memory when a grid is torn down (they stay on disk).
    /// </summary>
    static class ImageCache
    {
        private static readonly HttpClient http = new HttpClient();
        private static readonly SemaphoreSlim gate = new SemaphoreSlim(16);
        // Many downloads at once are fine, but scaling a dozen splashes at once starves the window's own painting.
        private static readonly SemaphoreSlim scaling = new SemaphoreSlim(1);
        private static readonly object sync = new object();

        private static readonly Dictionary<string, Image> icons = new Dictionary<string, Image>();
        private static readonly Dictionary<string, Image> splashes = new Dictionary<string, Image>();

        private static readonly string cacheDir;
        private static readonly bool diskEnabled;

        static ImageCache()
        {
            try
            {
                cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    DevMode.DataFolder, "imgcache");
                Directory.CreateDirectory(cacheDir);
                diskEnabled = true;
            }
            catch
            {
                diskEnabled = false;
            }
        }

        /// <summary>
        /// Icon scaled to the given size. With trim, transparent borders are cut
        /// off first (the rank crests waste half their frame on them) and the
        /// picture keeps its proportions, centred.
        /// </summary>
        public static Task<Image> GetIconAsync(string url, int width, int height, CancellationToken token, bool trim = false)
        {
            return GetAsync(icons, url, width, height, token, trim);
        }

        public static Task<Image> GetSplashAsync(string url, int width, int height, CancellationToken token)
        {
            return GetAsync(splashes, url, width, height, token, false);
        }

        /// <summary>The icon if it is already in memory, else null. Never waits.</summary>
        public static Image PeekIcon(string url, int width, int height, bool trim = false)
        {
            lock (sync) return icons.TryGetValue(KeyOf(url, width, height, trim), out var image) ? image : null;
        }

        /// <summary>The same for a splash.</summary>
        public static Image PeekSplash(string url, int width, int height)
        {
            lock (sync) return splashes.TryGetValue(KeyOf(url, width, height, false), out var image) ? image : null;
        }

        private static string KeyOf(string url, int width, int height, bool trim)
        {
            return url + (trim ? "|t" : "|") + width + "x" + height;
        }

        /// <summary>
        /// Drops splash thumbnails from memory (they remain on disk). Only call
        /// after every control showing a splash has been disposed and in-flight
        /// loads are cancelled.
        /// </summary>
        public static void ClearSplashCache()
        {
            lock (sync)
            {
                foreach (var image in splashes.Values)
                    image.Dispose();
                splashes.Clear();
            }
        }

        private static async Task<Image> GetAsync(Dictionary<string, Image> cache, string url, int width, int height, CancellationToken token, bool trim)
        {
            // The same picture is used in several sizes, so the size is part of the key.
            string key = KeyOf(url, width, height, trim);
            lock (sync)
            {
                if (cache.TryGetValue(key, out var cached)) return cached;
            }

            string diskPath = diskEnabled ? DiskPath(trim ? url + "_trim" : url, width, height) : null;

            // Disk read + decode on a worker thread so a cache full of icons
            // never blocks the UI thread, and without holding the network gate.
            if (diskPath != null)
            {
                var fromDisk = await Task.Run(() => LoadFromDisk(cache, key, diskPath, token)).ConfigureAwait(false);
                if (fromDisk != null) return fromDisk;
            }

            if (token.IsCancellationRequested) return null;

            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                lock (sync)
                {
                    if (cache.TryGetValue(key, out var cached)) return cached;
                }

                byte[] bytes = await http.GetByteArrayAsync(url).ConfigureAwait(false);

                Image thumbnail;
                await scaling.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    thumbnail = MakeThumbnail(bytes, width, height, trim);
                    // Persist before sharing the bitmap: at this point no control
                    // references it, so Save() can read it without a threading race.
                    if (diskPath != null) SaveToDisk(diskPath, thumbnail);
                }
                finally
                {
                    scaling.Release();
                }

                lock (sync)
                {
                    if (cache.TryGetValue(key, out var raced))
                    {
                        thumbnail.Dispose();
                        return raced;
                    }
                    cache[key] = thumbnail;
                }
                return thumbnail;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 404s, HTML error pages, corrupt bytes: leave the placeholder.
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private static Image LoadFromDisk(Dictionary<string, Image> cache, string key, string path, CancellationToken token)
        {
            try
            {
                if (!File.Exists(path)) return null;
                byte[] bytes = File.ReadAllBytes(path);
                if (token.IsCancellationRequested) return null;

                Image image = LoadBitmapNoLock(bytes);
                lock (sync)
                {
                    if (cache.TryGetValue(key, out var raced))
                    {
                        image.Dispose();
                        return raced;
                    }
                    cache[key] = image;
                }
                return image;
            }
            catch
            {
                // Corrupt or locked cache file: fall through to a fresh download.
                return null;
            }
        }

        private static void SaveToDisk(string path, Image thumbnail)
        {
            try
            {
                byte[] png;
                using (var ms = new MemoryStream())
                {
                    thumbnail.Save(ms, ImageFormat.Png);
                    png = ms.ToArray();
                }

                // Write to a unique temp file then swap in, so a concurrent
                // reader never sees a half-written file.
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(tmp, png);
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
            catch
            {
                // The disk cache is best-effort; a failed write just means a
                // re-download next time.
            }
        }

        private static Image LoadBitmapNoLock(byte[] bytes)
        {
            // Drawing into a new bitmap copies the pixels, so the stream can be
            // closed immediately without the returned image losing its backing
            // store. Premultiplied alpha is what GDI+ blits fastest.
            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms))
            {
                var copy = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppPArgb);
                using (var graphics = Graphics.FromImage(copy))
                    graphics.DrawImage(img, new Rectangle(0, 0, copy.Width, copy.Height));
                return copy;
            }
        }

        private static Image MakeThumbnail(byte[] bytes, int width, int height, bool trim)
        {
            using (var stream = new MemoryStream(bytes))
            using (var full = new Bitmap(stream))
            {
                var source = trim ? OpaqueBounds(full) : new Rectangle(0, 0, full.Width, full.Height);
                var target = new Rectangle(0, 0, width, height);
                if (trim)
                {
                    double scale = Math.Min((double)width / source.Width, (double)height / source.Height);
                    int w = Math.Max(1, (int)(source.Width * scale)), h = Math.Max(1, (int)(source.Height * scale));
                    target = new Rectangle((width - w) / 2, (height - h) / 2, w, h);
                }

                var thumbnail = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                using (var graphics = Graphics.FromImage(thumbnail))
                using (var edges = new ImageAttributes())
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    edges.SetWrapMode(WrapMode.TileFlipXY);   // no dark rim from blending with outside pixels
                    graphics.DrawImage(full, target, source.X, source.Y, source.Width, source.Height, GraphicsUnit.Pixel, edges);
                }
                return thumbnail;
            }
        }

        /// <summary>The part of the picture that isn't (nearly) transparent.</summary>
        private static Rectangle OpaqueBounds(Bitmap image)
        {
            var all = new Rectangle(0, 0, image.Width, image.Height);
            var data = image.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var pixels = new int[data.Stride / 4 * image.Height];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                int row = data.Stride / 4, left = image.Width, top = image.Height, right = -1, bottom = -1;
                for (int y = 0; y < image.Height; y++)
                {
                    for (int x = 0; x < image.Width; x++)
                    {
                        if ((uint)pixels[y * row + x] >> 24 < 24) continue;
                        if (x < left) left = x;
                        if (x > right) right = x;
                        if (y < top) top = y;
                        if (y > bottom) bottom = y;
                    }
                }
                return right < 0 ? all : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }

        private static string DiskPath(string url, int width, int height)
        {
            var sb = new StringBuilder(url.Length + 12);
            foreach (char c in url)
                sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
            sb.Append('_').Append(width).Append('x').Append(height).Append(".png");
            return Path.Combine(cacheDir, sb.ToString());
        }
    }
}
