using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using KeePass.Util.Spr;
using KeePassLib;
using KeePassLib.Utility;

namespace KeeFetch
{
    /// <summary>
    /// Utility methods for URL parsing, image processing, and data hashing.
    /// </summary>
    internal static class Util
    {
        /// <summary>
        /// Computes a truncated SHA256 hash of the provided data.
        /// Returns the first 16 bytes of the hash.
        /// </summary>
        /// <param name="data">The data to hash.</param>
        /// <returns>A 16-byte hash of the data.</returns>
        public static byte[] HashData(byte[] data)
        {
            if (data == null) return null;
            using (var sha = SHA256.Create())
            {
                byte[] full = sha.ComputeHash(data);
                byte[] truncated = new byte[16];
                Array.Copy(full, truncated, 16);
                return truncated;
            }
        }

        /// <summary>
        /// Extracts the hostname from a URL.
        /// Automatically prepends https:// if no scheme is present.
        /// </summary>
        /// <param name="url">The URL to parse.</param>
        /// <returns>The hostname, or null if parsing fails.</returns>
        public static string ExtractHost(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            try
            {
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    url = "https://" + url;

                var uri = new Uri(url);
                return uri.Host;
            }
            catch (Exception ex)
            {
                Logger.Debug("ExtractHost", ex);
                return null;
            }
        }

        /// <summary>
        /// Extracts the hostname and port from a URL.
        /// Returns just the hostname if using the default port for the scheme.
        /// </summary>
        /// <param name="url">The URL to parse.</param>
        /// <returns>The hostname with port (if non-default), or null if parsing fails.</returns>
        public static string ExtractHostWithPort(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            try
            {
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    url = "https://" + url;

                var uri = new Uri(url);
                if (uri.IsDefaultPort)
                    return uri.Host;
                return uri.Host + ":" + uri.Port;
            }
            catch (Exception ex)
            {
                Logger.Debug("ExtractHostWithPort", ex);
                return null;
            }
        }

        /// <summary>
        /// Extracts the scheme (http/https) from a URL.
        /// </summary>
        /// <param name="url">The URL to parse.</param>
        /// <returns>The scheme, or null if parsing fails or no scheme is present.</returns>
        public static string ExtractScheme(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            try
            {
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return null;

                var uri = new Uri(url);
                return uri.Scheme;
            }
            catch (Exception ex)
            {
                Logger.Debug("ExtractScheme", ex);
                return null;
            }
        }

        /// <summary>
        /// Parses an HTTP/HTTPS URL and optionally prefixes https:// when the scheme is missing.
        /// </summary>
        public static bool TryParseHttpUri(string url, bool prefixUrls, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string normalized = url.Trim();
            bool hasScheme = normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                             normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (!hasScheme)
            {
                // Prefixing another scheme would turn it into a host name:
                // "https://cmd://putty.exe -pw secret" requests host "cmd"
                // with the password in the path.
                if (!prefixUrls || HasExplicitScheme(normalized))
                    return false;
                normalized = "https://" + normalized;
            }

            try
            {
                Uri parsed = new Uri(normalized, UriKind.Absolute);
                if (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                    !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    return false;

                uri = parsed;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Debug("TryParseHttpUri", ex);
                return false;
            }
        }

        /// <summary>
        /// True when the address names a scheme KeeFetch does not fetch, such
        /// as cmd://, file://, mailto: or a drive path. Web and Android app
        /// addresses and bare host names (including host:port) are not.
        /// </summary>
        public static bool IsNonWebAddress(string url)
        {
            if (!HasExplicitScheme(url))
                return false;

            string scheme = url.Trim();
            scheme = scheme.Substring(0, scheme.IndexOf(':'));
            return !scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("androidapp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when the address starts with "scheme:". A name containing a dot
        /// or followed by a port number is a host instead (example.com:8443,
        /// localhost:8080).
        /// </summary>
        private static bool HasExplicitScheme(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string trimmed = url.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon <= 0 || !char.IsLetter(trimmed[0]) || trimmed[0] > 'z')
                return false;

            for (int i = 1; i < colon; i++)
            {
                char c = trimmed[i];
                bool schemeChar = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '+' || c == '-';
                if (!schemeChar)
                    return false;
            }

            return colon + 1 >= trimmed.Length || !char.IsDigit(trimmed[colon + 1]);
        }

        // Uri.Host, AbsoluteUri and SchemeAndServer discard an IPv6 zone identifier.
        // Never group such an entry with an unscoped address or fetch it on another interface.
        internal static bool HasIpv6Scope(Uri uri)
        {
            return uri.HostNameType == UriHostNameType.IPv6 && uri.IdnHost.IndexOf('%') >= 0;
        }

        /// <summary>
        /// Returns scheme://host:port, or null when the origin cannot be represented safely.
        /// </summary>
        public static string GetNormalizedOriginKey(Uri uri)
        {
            if (uri == null || HasIpv6Scope(uri))
                return null;

            string scheme = (uri.Scheme ?? "https").ToLowerInvariant();
            string host = (uri.Host ?? string.Empty).ToLowerInvariant();
            int port = uri.IsDefaultPort ? GetDefaultPort(scheme) : uri.Port;
            return string.Format("{0}://{1}:{2}", scheme, host, port);
        }

        /// <summary>
        /// Returns a normalized origin cache key from a URL string.
        /// </summary>
        public static string GetNormalizedOriginKey(string url, bool prefixUrls)
        {
            Uri uri;
            if (!TryParseHttpUri(url, prefixUrls, out uri))
                return null;
            return GetNormalizedOriginKey(uri);
        }

        private static int GetDefaultPort(string scheme)
        {
            return string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) ? 80 : 443;
        }

        /// <summary>
        /// Determines whether a host is a private/internal address.
        /// Checks for localhost, private IP ranges (RFC 1918), and internal TLDs.
        /// </summary>
        /// <param name="host">The hostname or IP address to check.</param>
        /// <returns>True if the host is private; otherwise, false.</returns>
        public static bool IsPrivateHost(string host)
        {
            if (string.IsNullOrEmpty(host))
                return true;

            // A DNS root dot must not turn an internal name into a resolver target.
            host = host.TrimEnd('.');

            // IP literals first: the dotless-name heuristic below would otherwise
            // misclassify every bare IPv6 address as an intranet host.
            IPAddress ip;
            if (IPAddress.TryParse(host.Trim('[', ']'), out ip))
                return IsPrivateAddress(ip);

            string lower = host.ToLowerInvariant();
            if (lower == "localhost" ||
                lower.EndsWith(".local") ||
                lower.EndsWith(".localdomain") ||
                lower.EndsWith(".lan") ||
                lower.EndsWith(".internal") ||
                lower.EndsWith(".corp") ||
                lower.EndsWith(".home") ||
                lower.EndsWith(".home.arpa") ||
                lower.EndsWith(".arpa") ||
                lower.EndsWith(".intranet") ||
                !lower.Contains("."))
                return true;

            return false;
        }

        /// <summary>
        /// Determines whether an IP address is loopback, link-local, private, or otherwise
        /// not publicly routable. IPv4-mapped IPv6 addresses are unwrapped first.
        /// </summary>
        public static bool IsPrivateAddress(IPAddress ip)
        {
            if (ip == null)
                return true;

            if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip))
                return true;

            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            byte[] bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127)
                    return true;
                if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)   // 100.64.0.0/10 carrier NAT
                    return true;
                if (bytes[0] == 169 && bytes[1] == 254)
                    return true;
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    return true;
                if (bytes[0] == 192 && bytes[1] == 0 && (bytes[2] == 0 || bytes[2] == 2))   // 192.0.0.0/24, TEST-NET-1
                    return true;
                if (bytes[0] == 192 && bytes[1] == 168)
                    return true;
                if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))   // 198.18.0.0/15 benchmarking
                    return true;
                if (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)   // TEST-NET-2
                    return true;
                if (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)    // TEST-NET-3
                    return true;
                if (bytes[0] >= 224)   // multicast, reserved, broadcast
                    return true;
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
                    return true;
                if (bytes[0] == 0xfc || bytes[0] == 0xfd)   // fc00::/7 unique local
                    return true;
                if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)   // 2001:db8::/32 documentation
                    return true;
                if (bytes[0] == 0 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b)   // 64:ff9b::/96 NAT64
                    return IsPrivateAddress(new IPAddress(new byte[] { bytes[12], bytes[13], bytes[14], bytes[15] }));
                return false;
            }

            return false;
        }

        /// <summary>
        /// Attempts to guess a domain from an entry title.
        /// Returns the title itself if it looks like a URL, or appends .com to simple names.
        /// </summary>
        /// <param name="title">The entry title to analyze.</param>
        /// <returns>A guessed domain, or null if no guess can be made.</returns>
        public static string GuessDomainFromTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            string t = title.Trim();

            if (t.Contains("://") || t.Contains("/") || t.Contains("."))
                return t;

            if (Regex.IsMatch(t, @"^[a-zA-Z0-9-]{2,63}$"))
            {
                string lower = t.ToLowerInvariant();
                if (lower.EndsWith("-internal") || lower.EndsWith("-corp") ||
                    lower.EndsWith("-dev") || lower.EndsWith("-staging") ||
                    lower.EndsWith("-prod") || lower.EndsWith("-test") ||
                    lower.StartsWith("intranet") || lower.StartsWith("internal"))
                    return null;
                return t + ".com";
            }

            return null;
        }

        /// <summary>
        /// Resizes an image to fit within the specified maximum dimensions.
        /// Maintains aspect ratio and outputs PNG format.
        /// </summary>
        /// <param name="data">The image data to resize.</param>
        /// <param name="maxWidth">Maximum width in pixels.</param>
        /// <param name="maxHeight">Maximum height in pixels.</param>
        /// <returns>Resized image data as PNG, or null if resizing fails.</returns>
        public static byte[] ResizeImage(byte[] data, int maxWidth, int maxHeight)
        {
            if (data == null || data.Length == 0 || !HasSafeDimensions(data))
                return null;

            Image image = null;
            Image scaled = null;
            try
            {
                try
                {
                    image = GfxUtil.LoadImage(data);
                }
                catch (Exception ex)
                {
                    Logger.Debug("ResizeImage", ex);
                    using (var ms = new MemoryStream(data))
                        image = Image.FromStream(ms);
                }

                if (image == null)
                    return null;

                // If image already fits within bounds, return original data to avoid re-encoding
                if (image.Width <= maxWidth && image.Height <= maxHeight)
                {
                    return data;
                }

                double ratio = Math.Min(
                    (double)maxWidth / image.Width,
                    (double)maxHeight / image.Height);

                int newW = Math.Max(1, (int)Math.Round(image.Width * ratio));
                int newH = Math.Max(1, (int)Math.Round(image.Height * ratio));

                try
                {
                    scaled = GfxUtil.ScaleImage(image, newW, newH);
                }
                catch (Exception ex)
                {
                    Logger.Debug("ResizeImage", ex);
                    scaled = new Bitmap(image, newW, newH);
                }

                using (var ms = new MemoryStream())
                {
                    scaled.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("ResizeImage", ex);
                return null;
            }
            finally
            {
                if (scaled != null) scaled.Dispose();
                if (image != null) image.Dispose();
            }
        }

        /// <summary>
        /// Re-encodes an image as PNG for deterministic downstream handling.
        /// </summary>
        public static byte[] NormalizeToPng(byte[] data)
        {
            if (data == null || data.Length == 0 || !HasSafeDimensions(data))
                return null;

            Image image = null;
            try
            {
                try
                {
                    image = GfxUtil.LoadImage(data);
                }
                catch (Exception ex)
                {
                    Logger.Debug("NormalizeToPng", ex);
                    using (var ms = new MemoryStream(data))
                        image = Image.FromStream(ms);
                }

                if (image == null)
                    return null;

                using (var ms = new MemoryStream())
                {
                    image.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("NormalizeToPng", ex);
                return null;
            }
            finally
            {
                if (image != null) image.Dispose();
            }
        }

        /// <summary>
        /// Attempts to extract image dimensions and format.
        /// </summary>
        public static bool TryGetImageInfo(byte[] data, out int width, out int height, out string format)
        {
            width = 0;
            height = 0;
            format = null;

            if (data == null || data.Length == 0)
                return false;

            try
            {
                using (var ms = new MemoryStream(data))
                using (var image = Image.FromStream(ms))
                {
                    width = image.Width;
                    height = image.Height;
                    format = GetFormatName(image.RawFormat);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("TryGetImageInfo", ex);
                return false;
            }
        }

        /// <summary>
        /// Decodes an image once (after verifying safe header dimensions),
        /// inspects its dimensions/format/blankness, and normalizes it to PNG.
        /// Eliminates repeated GDI+ decodes across candidate validation steps.
        /// </summary>
        internal static bool InspectAndNormalizeImage(byte[] data, out byte[] normalizedPng,
            out int width, out int height, out string format, out bool isBlank)
        {
            bool hasWhiteBackground;
            return InspectAndNormalizeImage(data, out normalizedPng, out width, out height,
                out format, out isBlank, out hasWhiteBackground);
        }

        internal static bool InspectAndNormalizeImage(byte[] data, out byte[] normalizedPng,
            out int width, out int height, out string format, out bool isBlank,
            out bool hasWhiteBackground)
        {
            hasWhiteBackground = false;
            normalizedPng = null;
            width = 0;
            height = 0;
            format = "unknown";
            isBlank = false;

            if (data == null || data.Length < 8 || !HasSafeDimensions(data))
                return false;

            Image image = null;
            Bitmap ownedBitmap = null;
            MemoryStream fallbackStream = null;
            try
            {
                try
                {
                    image = GfxUtil.LoadImage(data);
                }
                catch (Exception ex)
                {
                    Logger.Debug("InspectAndNormalizeImage", ex);
                    // Keep the backing stream alive until image is disposed; GDI+
                    // requires streams backing Image.FromStream to remain open.
                    fallbackStream = new MemoryStream(data);
                    image = Image.FromStream(fallbackStream);
                }

                if (image == null || !IsSafeImageSize(image.Width, image.Height))
                    return false;

                width = image.Width;
                height = image.Height;
                format = GetFormatName(image.RawFormat);

                Bitmap bitmap = image as Bitmap;
                if (bitmap == null)
                {
                    ownedBitmap = new Bitmap(image);
                    bitmap = ownedBitmap;
                }

                isBlank = IsProbablyBlankBitmap(bitmap);
                hasWhiteBackground = HasOpaqueWhiteBorder(bitmap);

                try
                {
                    using (var ms = new MemoryStream())
                    {
                        image.Save(ms, ImageFormat.Png);
                        normalizedPng = ms.ToArray();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug("InspectAndNormalizeImage", ex);
                    normalizedPng = data;
                }

                return normalizedPng != null && normalizedPng.Length > 0;
            }
            catch (Exception ex)
            {
                Logger.Debug("InspectAndNormalizeImage", ex);
                normalizedPng = null;
                return false;
            }
            finally
            {
                if (ownedBitmap != null) ownedBitmap.Dispose();
                if (image != null) image.Dispose();
                if (fallbackStream != null) fallbackStream.Dispose();
            }
        }

        /// <summary>
        /// Lightweight blank/placeholder suspicion heuristic based on transparency and color diversity.
        /// </summary>
        public static bool IsProbablyBlankImage(byte[] data)
        {
            if (data == null || data.Length == 0)
                return false;

            Bitmap bitmap = null;
            try
            {
                using (var ms = new MemoryStream(data))
                using (var image = Image.FromStream(ms))
                {
                    bitmap = new Bitmap(image);
                }

                return IsProbablyBlankBitmap(bitmap);
            }
            catch (Exception ex)
            {
                Logger.Debug("IsProbablyBlankImage", ex);
                return false;
            }
            finally
            {
                if (bitmap != null) bitmap.Dispose();
            }
        }

        /// <summary>
        /// True when the whole outer edge is opaque white, as in icons a site
        /// flattened onto a white square for home screens.
        /// </summary>
        private static bool HasOpaqueWhiteBorder(Bitmap bitmap)
        {
            int right = bitmap.Width - 1;
            int bottom = bitmap.Height - 1;
            const int steps = 16;
            for (int i = 0; i <= steps; i++)
            {
                int x = right * i / steps;
                int y = bottom * i / steps;
                if (!IsOpaqueWhite(bitmap.GetPixel(x, 0)) || !IsOpaqueWhite(bitmap.GetPixel(x, bottom)) ||
                    !IsOpaqueWhite(bitmap.GetPixel(0, y)) || !IsOpaqueWhite(bitmap.GetPixel(right, y)))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsOpaqueWhite(Color color)
        {
            return color.A >= 250 && color.R >= 250 && color.G >= 250 && color.B >= 250;
        }

        private static bool IsProbablyBlankBitmap(Bitmap bitmap)
        {
            if (bitmap == null || bitmap.Width <= 2 || bitmap.Height <= 2)
                return true;

            int stepX = Math.Max(1, bitmap.Width / 16);
            int stepY = Math.Max(1, bitmap.Height / 16);
            int sampled = 0;
            int visible = 0;
            var colors = new HashSet<int>();

            for (int y = 0; y < bitmap.Height; y += stepY)
            {
                for (int x = 0; x < bitmap.Width; x += stepX)
                {
                    var c = bitmap.GetPixel(x, y);
                    sampled++;
                    if (c.A > 10) visible++;
                    colors.Add(c.ToArgb());

                    if (colors.Count > 8)
                        return false;
                }
            }

            if (sampled == 0)
                return true;

            if (visible == 0)
                return true;

            return colors.Count <= 2;
        }

        private static string GetFormatName(ImageFormat format)
        {
            if (format == null) return "unknown";
            if (format.Equals(ImageFormat.Png)) return "png";
            if (format.Equals(ImageFormat.Jpeg)) return "jpeg";
            if (format.Equals(ImageFormat.Gif)) return "gif";
            if (format.Equals(ImageFormat.Bmp)) return "bmp";
            if (format.Equals(ImageFormat.Icon)) return "ico";
            if (format.Equals(ImageFormat.Tiff)) return "tiff";
            return "unknown";
        }

        /// <summary>
        /// Largest width or height KeeFetch decodes. Icons are at most a few
        /// hundred pixels; a few kilobytes of PNG can declare billions of
        /// pixels, and decoding such a "pixel flood" would exhaust memory in
        /// the KeePass process.
        /// </summary>
        internal const int MaxDecodedImageSide = 4096;

        internal static bool IsSafeImageSize(int width, int height)
        {
            return width > 0 && height > 0 &&
                width <= MaxDecodedImageSide && height <= MaxDecodedImageSide;
        }

        /// <summary>
        /// Reads only the image header and reports whether its declared size
        /// is safe to decode.
        /// </summary>
        internal static bool HasSafeDimensions(byte[] data)
        {
            if (data == null || data.Length == 0)
                return false;

            try
            {
                using (var ms = new MemoryStream(data))
                using (var image = Image.FromStream(ms, false, false))
                {
                    return IsSafeImageSize(image.Width, image.Height);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("HasSafeDimensions", ex);
                return false;
            }
        }

        /// <summary>
        /// Validates whether the provided data is a valid image of a size that
        /// is safe to decode.
        /// </summary>
        /// <param name="data">The data to validate.</param>
        /// <returns>True if the data is a valid image; otherwise, false.</returns>
        public static bool IsValidImage(byte[] data)
        {
            // The header check comes first: the validating load below decodes
            // every pixel, which is what the size limit exists to prevent.
            if (data == null || data.Length < 8 || !HasSafeDimensions(data))
                return false;

            try
            {
                using (var ms = new MemoryStream(data))
                using (var img = Image.FromStream(ms))
                {
                    return IsSafeImageSize(img.Width, img.Height);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("IsValidImage", ex);
                return false;
            }
        }

        /// <summary>
        /// Resolves the URL for a password entry, expanding any {REF:} placeholders.
        /// </summary>
        /// <param name="entry">The password entry.</param>
        /// <param name="db">The database containing the entry.</param>
        /// <returns>The resolved URL.</returns>
        public static string ResolveEntryUrl(PwEntry entry, PwDatabase db)
        {
            string url = entry.Strings.ReadSafe(PwDefs.UrlField);

            if (!string.IsNullOrEmpty(url) && url.Contains("{REF:"))
            {
                try
                {
                    url = SprEngine.Compile(url, new SprContext(entry, db, SprCompileFlags.References));
                }
                catch (Exception ex) { Logger.Debug("ResolveEntryUrl", ex); }
            }

            return url;
        }
    }
}
