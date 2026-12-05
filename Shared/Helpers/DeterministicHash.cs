namespace Shared.Helpers
{
    /// <summary>
    /// Runtime-independent deterministic 32-bit FNV-1a hash over UTF-16 code units.
    /// Unlike <see cref="string.GetHashCode()"/>, which is randomized per process on .NET CoreCLR
    /// (including oni-moono / .NET 10), this produces identical values across Mono, CoreCLR,
    /// processes, OSes, and CPU architectures.
    /// </summary>
    public static class DeterministicHash
    {
        private const uint FnvOffsetBasis = 2166136261u;
        private const uint FnvPrime = 16777619u;

        public static int Hash32(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return 0;

            unchecked
            {
                uint hash = FnvOffsetBasis;
                for (int i = 0; i < value!.Length; i++)
                {
                    char c = value[i];
                    hash ^= (byte)(c & 0xFF);
                    hash *= FnvPrime;
                    hash ^= (byte)(c >> 8);
                    hash *= FnvPrime;
                }
                return (int)hash;
            }
        }
    }
}
