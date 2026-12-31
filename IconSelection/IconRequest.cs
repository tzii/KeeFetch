using System;
using System.Threading;

namespace KeeFetch.IconSelection
{
    internal sealed class IconRequest
    {
        public string OriginalUrl { get; set; }
        public string TargetHost { get; set; }
        public string TargetOrigin { get; set; }
        public string CacheKey { get; set; }
        public string TargetPackageName { get; set; }
        public int MaxIconSize { get; set; }
        public int TimeoutMs { get; set; }
        public bool AllowPrivateResponse { get; set; }
        public SameOriginPolicy OriginPolicy { get; set; }
    }

    /// <summary>One URL boundary shared by all parallel requests for the same entry origin.</summary>
    internal sealed class SameOriginPolicy
    {
        private readonly Uri original;
        private int blocked;

        internal SameOriginPolicy(Uri original)
        {
            if (original == null || !original.IsAbsoluteUri ||
                (original.Scheme != Uri.UriSchemeHttp && original.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("Expected an absolute HTTP or HTTPS origin.", "original");
            this.original = original;
        }

        internal bool Blocked { get { return Volatile.Read(ref blocked) != 0; } }

        internal bool Allows(Uri destination)
        {
            if (destination != null && destination.IsAbsoluteUri &&
                destination.Scheme == original.Scheme && destination.Port == original.Port &&
                string.Equals(destination.IdnHost, original.IdnHost, StringComparison.OrdinalIgnoreCase))
                return true;

            Interlocked.Exchange(ref blocked, 1);
            return false;
        }
    }
}
