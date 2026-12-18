namespace Dependencies;

// API-set contracts can share a host, and a single name can resolve to different paths.
public readonly record struct ModuleCacheKey
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public string Name { get; }
    public string Filepath { get; }

    public ModuleCacheKey(string name, string filepath)
    {
        Name = name;
        Filepath = filepath == null ? null : Path.GetFullPath(filepath);
    }

    public bool Equals(ModuleCacheKey other) =>
        Comparer.Equals(Name, other.Name) && Comparer.Equals(Filepath, other.Filepath);

    public override int GetHashCode() =>
        (Comparer.GetHashCode(Name ?? string.Empty), Comparer.GetHashCode(Filepath ?? string.Empty)).GetHashCode();

    // The CLI uses these strings as keys in its JSON module dictionary.
    public override string ToString() => $"({Name}, {Filepath})";
}
