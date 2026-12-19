namespace Dependencies;

public static class DependencyTraversal
{
    public const int UnlimitedDepth = 0;

    /// <summary>
    /// Yields each file to analyze before reading its children, so callers can resolve imports on demand.
    /// Depth 1 visits only the starting file and discovers its direct imports. Zero means unlimited.
    /// </summary>
    public static IEnumerable<T> BreadthFirst<T>(T start, int depth, Func<T, string> getFilepath,
        Func<T, IEnumerable<T>> getChildren, IEnumerable<string> ancestors = null, CancellationToken cancellationToken = default)
    {
        // Different API-set contracts can share one host file. Expand it on its shortest path only.
        var visited = new HashSet<string>(ancestors ?? [], StringComparer.OrdinalIgnoreCase) { getFilepath(start) };
        var pending = new Queue<(T Node, int Level)>();
        pending.Enqueue((start, 0));
        while (pending.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item.Node;

            var nextLevel = item.Level + 1;
            if (depth > 0 && nextLevel >= depth)
                continue;

            foreach (var child in getChildren(item.Node))
            {
                if (getFilepath(child) is { } path && visited.Add(path))
                    pending.Enqueue((child, nextLevel));
            }
        }
    }
}
