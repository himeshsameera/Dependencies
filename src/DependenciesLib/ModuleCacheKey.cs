using System;
using System.IO;

namespace Dependencies;

// API-set contracts can share a host, and a single name can resolve to different paths.
public readonly struct ModuleCacheKey(string name, string filepath) : IEquatable<ModuleCacheKey>
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public string Name { get; } = name;
    public string Filepath { get; } = filepath == null ? null : Path.GetFullPath(filepath);

    public bool Equals(ModuleCacheKey other) =>
        Comparer.Equals(Name, other.Name) && Comparer.Equals(Filepath, other.Filepath);

    public override bool Equals(object obj) => obj is ModuleCacheKey other && Equals(other);
    public static bool operator ==(ModuleCacheKey left, ModuleCacheKey right) => left.Equals(right);
    public static bool operator !=(ModuleCacheKey left, ModuleCacheKey right) => !left.Equals(right);

    // The CLI uses these strings as keys in its JSON module dictionary.
    public override string ToString() => $"({Name}, {Filepath})";

    public override int GetHashCode() =>
        (Comparer.GetHashCode(Name ?? string.Empty), Comparer.GetHashCode(Filepath ?? string.Empty)).GetHashCode();
}
