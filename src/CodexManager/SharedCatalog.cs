namespace CodexManager;

// Catalogs repeat across sessions, but selection and auth state do not. Keep only
// weak references to bounded, read-only copies of identical catalogs.
internal static class SharedCatalog<T> where T : notnull
{
    private static readonly WeakReference<IReadOnlyList<T>>?[] Buckets = new WeakReference<IReadOnlyList<T>>[256];

    public static IReadOnlyList<T> Get(IEnumerable<T> values)
    {
        var entries = values.ToArray();
        if (entries.Length == 0) return Array.Empty<T>();
        var hash = new HashCode();
        foreach (var entry in entries) hash.Add(entry);
        var bucket = (int)((uint)hash.ToHashCode() % Buckets.Length);
        lock (Buckets)
        {
            if (Buckets[bucket]?.TryGetTarget(out var existing) == true && entries.SequenceEqual(existing)) return existing;
            var catalog = Array.AsReadOnly(entries);
            Buckets[bucket] = new(catalog);
            return catalog;
        }
    }
}
