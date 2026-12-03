using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass]
    public class UtilTests
    {
        [TestMethod]
        public void ImageHelpers_RefuseImagesTooLargeToDecodeSafely()
        {
            byte[] tooWide = Png(Util.MaxDecodedImageSide + 1, 1);
            byte[] largest = Png(Util.MaxDecodedImageSide, 1);
            byte[] icon = Png(32, 32);

            Assert.IsFalse(Util.HasSafeDimensions(tooWide));
            Assert.IsFalse(Util.IsValidImage(tooWide));
            Assert.IsNull(Util.NormalizeToPng(tooWide));
            Assert.IsNull(Util.ResizeImage(tooWide, 128, 128));

            Assert.IsTrue(Util.HasSafeDimensions(largest));
            Assert.IsTrue(Util.IsValidImage(largest));
            Assert.IsTrue(Util.IsValidImage(icon));
            Assert.IsNotNull(Util.NormalizeToPng(icon));
            Assert.IsFalse(Util.HasSafeDimensions(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }));
        }

        private static byte[] Png(int width, int height)
        {
            using (var bitmap = new System.Drawing.Bitmap(width, height))
            using (var stream = new System.IO.MemoryStream())
            {
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                return stream.ToArray();
            }
        }

        [TestMethod]
        public void HashData_Returns16ByteHash()
        {
            byte[] input = System.Text.Encoding.UTF8.GetBytes("test data");
            byte[] hash = Util.HashData(input);
            
            Assert.IsNotNull(hash);
            Assert.AreEqual(16, hash.Length);
        }

        [TestMethod]
        public void HashData_SameInput_ReturnsSameHash()
        {
            byte[] input = System.Text.Encoding.UTF8.GetBytes("test data");
            byte[] hash1 = Util.HashData(input);
            byte[] hash2 = Util.HashData(input);
            
            CollectionAssert.AreEqual(hash1, hash2);
        }

        [TestMethod]
        public void HashData_DifferentInput_ReturnsDifferentHash()
        {
            byte[] input1 = System.Text.Encoding.UTF8.GetBytes("test data 1");
            byte[] input2 = System.Text.Encoding.UTF8.GetBytes("test data 2");
            byte[] hash1 = Util.HashData(input1);
            byte[] hash2 = Util.HashData(input2);
            
            CollectionAssert.AreNotEqual(hash1, hash2);
        }

        [TestMethod]
        public void ExtractHost_WithScheme_ReturnsHost()
        {
            string result = Util.ExtractHost("https://example.com/path");
            Assert.AreEqual("example.com", result);
        }

        [TestMethod]
        public void ExtractHost_WithoutScheme_ReturnsHost()
        {
            string result = Util.ExtractHost("example.com/path");
            Assert.AreEqual("example.com", result);
        }

        [TestMethod]
        public void ExtractHost_WithPort_ReturnsHostWithoutPort()
        {
            string result = Util.ExtractHost("https://example.com:8080/path");
            Assert.AreEqual("example.com", result);
        }

        [TestMethod]
        public void ExtractHost_NullUrl_ReturnsNull()
        {
            string result = Util.ExtractHost(null);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void ExtractHost_EmptyUrl_ReturnsNull()
        {
            string result = Util.ExtractHost("");
            Assert.IsNull(result);
        }

        [TestMethod]
        public void ExtractHost_WhitespaceUrl_ReturnsNull()
        {
            string result = Util.ExtractHost("   ");
            Assert.IsNull(result);
        }

        [TestMethod]
        public void ExtractHostWithPort_NullUrl_ReturnsNull()
        {
            string result = Util.ExtractHostWithPort(null);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void ExtractScheme_NullUrl_ReturnsNull()
        {
            string result = Util.ExtractScheme(null);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void HashData_Null_ReturnsNull()
        {
            byte[] result = Util.HashData(null);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void ExtractHostWithPort_DefaultPort_ReturnsHostOnly()
        {
            string result = Util.ExtractHostWithPort("https://example.com/path");
            Assert.AreEqual("example.com", result);
        }

        [TestMethod]
        public void ExtractHostWithPort_NonDefaultPort_ReturnsHostWithPort()
        {
            string result = Util.ExtractHostWithPort("https://example.com:8080/path");
            Assert.AreEqual("example.com:8080", result);
        }

        [TestMethod]
        public void ExtractScheme_WithScheme_ReturnsScheme()
        {
            string result = Util.ExtractScheme("https://example.com");
            Assert.AreEqual("https", result);
        }

        [TestMethod]
        public void ExtractScheme_WithoutScheme_ReturnsNull()
        {
            string result = Util.ExtractScheme("example.com");
            Assert.IsNull(result);
        }

        [TestMethod]
        public void TryParseHttpUri_WithPrefixEnabled_ParsesBareHost()
        {
            System.Uri uri;
            bool ok = Util.TryParseHttpUri("example.com/login", true, out uri);
            Assert.IsTrue(ok);
            Assert.AreEqual("example.com", uri.Host);
            Assert.AreEqual("https", uri.Scheme);
        }

        [TestMethod]
        public void TryParseHttpUri_NeverPrefixesAnotherScheme()
        {
            // "https://" + "cmd://putty.exe -pw secret host" parses as host
            // "cmd" with the password in the path, so a machine named cmd
            // would receive it. Other schemes are not web addresses.
            foreach (string url in new[]
            {
                "cmd://putty.exe -pw hunter2 alice@server.example",
                "file:///C:/Users/Public/notes.txt",
                "mailto:alice@example.com",
                "ftp://files.example.com/",
                "kdbx://C:/vault.kdbx",
                @"C:\Users\Public\notes.txt",
                "androidapp://com.example.app"
            })
            {
                System.Uri uri;
                Assert.IsFalse(Util.TryParseHttpUri(url, true, out uri), url);
                Assert.IsNull(uri, url);
            }
        }

        [TestMethod]
        public void TryParseHttpUri_KeepsHostAndPortWithoutScheme()
        {
            foreach (string url in new[] { "localhost:8080", "example.com:8443/login", "server:443", "192.168.1.1:8080/x" })
            {
                System.Uri uri;
                Assert.IsTrue(Util.TryParseHttpUri(url, true, out uri), url);
                Assert.AreEqual("https", uri.Scheme, url);
            }
        }

        [TestMethod]
        public void IsNonWebAddress_RecognizesOtherSchemesOnly()
        {
            Assert.IsTrue(Util.IsNonWebAddress("cmd://putty.exe -pw hunter2 alice@server.example"));
            Assert.IsTrue(Util.IsNonWebAddress("file:///C:/notes.txt"));
            Assert.IsTrue(Util.IsNonWebAddress("mailto:alice@example.com"));
            Assert.IsTrue(Util.IsNonWebAddress(@"C:\notes.txt"));
            Assert.IsFalse(Util.IsNonWebAddress("https://example.com/"));
            Assert.IsFalse(Util.IsNonWebAddress("HTTP://example.com/"));
            Assert.IsFalse(Util.IsNonWebAddress("androidapp://com.example.app"));
            Assert.IsFalse(Util.IsNonWebAddress("example.com"));
            Assert.IsFalse(Util.IsNonWebAddress("localhost:8080"));
            Assert.IsFalse(Util.IsNonWebAddress("example.com:8443/login"));
            Assert.IsFalse(Util.IsNonWebAddress(""));
            Assert.IsFalse(Util.IsNonWebAddress(null));
        }

        [TestMethod]
        public void GetNormalizedOriginKey_DistinguishesSchemeAndPort()
        {
            string https = Util.GetNormalizedOriginKey("https://example.com", true);
            string http = Util.GetNormalizedOriginKey("http://example.com", true);
            string custom = Util.GetNormalizedOriginKey("https://example.com:8443", true);

            Assert.AreEqual("https://example.com:443", https);
            Assert.AreEqual("http://example.com:80", http);
            Assert.AreEqual("https://example.com:8443", custom);
            Assert.AreNotEqual(https, http);
            Assert.AreNotEqual(https, custom);
        }

        [TestMethod]
        public void IsPrivateHost_Localhost_ReturnsTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost("localhost"));
        }

        [TestMethod]
        public void IsPrivateHost_LocalDotLocal_ReturnsTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost("server.local"));
        }

        [TestMethod]
        public void IsPrivateHost_AbsoluteInternalNames_ReturnTrue()
        {
            foreach (string host in new[]
            {
                "localhost.", "LOCALHOST.", "server.local.", "server.lan.",
                "SERVER.INTERNAL.", "server.corp.", "server.home.", "server.intranet.",
                "server.localdomain.", "server.home.arpa.", "printer.arpa.",
                "printer.", "127.0.0.1.", "192.168.1.1.", "169.254.169.254."
            })
                Assert.IsTrue(Util.IsPrivateHost(host), host);
        }

        [TestMethod]
        public void IsPrivateHost_AbsolutePublicNames_ReturnFalse()
        {
            foreach (string host in new[]
            {
                "example.com.", "EXAMPLE.COM.", "xn--bcher-kva.example.",
                "8.8.8.8.", "[2606:4700:4700::1111]"
            })
                Assert.IsFalse(Util.IsPrivateHost(host), host);
        }

        [TestMethod]
        public void IsPrivateHost_PrivateIP_ReturnsTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost("192.168.1.1"));
            Assert.IsTrue(Util.IsPrivateHost("10.0.0.1"));
            Assert.IsTrue(Util.IsPrivateHost("172.16.0.1"));
        }

        [TestMethod]
        public void IsPrivateHost_PublicIP_ReturnsFalse()
        {
            Assert.IsFalse(Util.IsPrivateHost("8.8.8.8"));
            Assert.IsFalse(Util.IsPrivateHost("1.1.1.1"));
        }

        [TestMethod]
        public void IsPrivateHost_PublicDomain_ReturnsFalse()
        {
            Assert.IsFalse(Util.IsPrivateHost("google.com"));
            Assert.IsFalse(Util.IsPrivateHost("example.com"));
        }

        [TestMethod]
        public void IsPrivateHost_Null_ReturnsTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost(null));
        }

        [TestMethod]
        public void IsPrivateHost_Empty_ReturnsTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost(""));
        }

        [TestMethod]
        public void IsPrivateHost_NonRoutableRanges_ReturnTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost("0.0.0.0"));
            Assert.IsTrue(Util.IsPrivateHost("0.1.2.3"));
            Assert.IsTrue(Util.IsPrivateHost("100.64.0.1"));   // carrier-grade NAT
            Assert.IsTrue(Util.IsPrivateHost("169.254.169.254"));   // cloud metadata
            Assert.IsTrue(Util.IsPrivateHost("192.0.2.1"));   // TEST-NET-1
            Assert.IsTrue(Util.IsPrivateHost("198.18.0.1"));
            Assert.IsTrue(Util.IsPrivateHost("224.0.0.1"));   // multicast
            Assert.IsTrue(Util.IsPrivateHost("255.255.255.255"));
        }

        [TestMethod]
        public void IsPrivateHost_Ipv6Forms_ReturnTrue()
        {
            Assert.IsTrue(Util.IsPrivateHost("::1"));
            Assert.IsTrue(Util.IsPrivateHost("[::1]"));
            Assert.IsTrue(Util.IsPrivateHost("::"));
            Assert.IsTrue(Util.IsPrivateHost("::ffff:127.0.0.1"));   // IPv4-mapped loopback
            Assert.IsTrue(Util.IsPrivateHost("::ffff:10.0.0.1"));   // IPv4-mapped private
            Assert.IsTrue(Util.IsPrivateHost("fd12:3456::1"));
            Assert.IsTrue(Util.IsPrivateHost("fe80::1"));
            Assert.IsTrue(Util.IsPrivateHost("ff02::1"));
            Assert.IsTrue(Util.IsPrivateHost("2001:db8::1"));
            Assert.IsTrue(Util.IsPrivateHost("64:ff9b::a00:1"));   // NAT64 of 10.0.0.1
        }

        [TestMethod]
        public void IsPrivateHost_PublicIpv6_ReturnsFalse()
        {
            Assert.IsFalse(Util.IsPrivateHost("2606:4700:4700::1111"));
            Assert.IsFalse(Util.IsPrivateHost("::ffff:8.8.8.8"));
            Assert.IsFalse(Util.IsPrivateHost("64:ff9b::808:808"));   // NAT64 of 8.8.8.8
        }

        [TestMethod]
        public void IsPrivateHost_PublicEdgeRanges_ReturnFalse()
        {
            Assert.IsFalse(Util.IsPrivateHost("100.63.255.255"));
            Assert.IsFalse(Util.IsPrivateHost("100.128.0.1"));
            Assert.IsFalse(Util.IsPrivateHost("172.32.0.1"));
            Assert.IsFalse(Util.IsPrivateHost("192.169.0.1"));
            Assert.IsFalse(Util.IsPrivateHost("223.255.255.255"));
        }

        [TestMethod]
        public void GuessDomainFromTitle_SimpleName_ReturnsWithCom()
        {
            string result = Util.GuessDomainFromTitle("example");
            Assert.AreEqual("example.com", result);
        }

        [TestMethod]
        public void GuessDomainFromTitle_WithUrl_ReturnsAsIs()
        {
            string result = Util.GuessDomainFromTitle("https://example.com");
            Assert.AreEqual("https://example.com", result);
        }

        [TestMethod]
        public void GuessDomainFromTitle_InternalSuffix_ReturnsNull()
        {
            string result = Util.GuessDomainFromTitle("myapp-internal");
            Assert.IsNull(result);
        }

        [TestMethod]
        public void GuessDomainFromTitle_Empty_ReturnsNull()
        {
            string result = Util.GuessDomainFromTitle("");
            Assert.IsNull(result);
        }

        [TestMethod]
        public void IsValidImage_ValidPng_ReturnsTrue()
        {
            // PNG file header: 89 50 4E 47 0D 0A 1A 0A
            // Create a minimal valid PNG (1x1 pixel)
            byte[] minimalPng = new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG signature
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // IHDR chunk
                0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, // 1x1 pixel
                0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
                0xDE, // IHDR CRC
                0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, 0x54, // IDAT chunk
                0x08, 0xD7, 0x63, 0xF8, 0x0F, 0x00, 0x00, 0x01,
                0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D, 0xB4, // IDAT data + CRC
                0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, // IEND chunk
                0xAE, 0x42, 0x60, 0x82 // IEND CRC
            };
            
            bool result = Util.IsValidImage(minimalPng);
            Assert.IsTrue(result, "Minimal valid PNG should be recognized as valid image");
        }

        [TestMethod]
        public void IsValidImage_Null_ReturnsFalse()
        {
            Assert.IsFalse(Util.IsValidImage(null));
        }

        [TestMethod]
        public void IsValidImage_TooShort_ReturnsFalse()
        {
            byte[] data = new byte[] { 0x01, 0x02, 0x03 };
            Assert.IsFalse(Util.IsValidImage(data));
        }
    }
}
