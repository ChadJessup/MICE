using System.Collections.Concurrent;

namespace MICE.Common.SaveStates
{
    /// <summary>
    /// Section tags: a 32-bit FNV-1a hash of the section's name, written before each component's state.
    /// </summary>
    internal static class StateSection
    {
        private static readonly ConcurrentDictionary<string, uint> Tags = new();

        public static uint GetTag(string name) => Tags.GetOrAdd(name, Hash);

        private static uint Hash(string name)
        {
            var hash = 2166136261u;
            foreach (var c in name)
            {
                hash = (hash ^ c) * 16777619u;
            }

            return hash;
        }
    }
}
