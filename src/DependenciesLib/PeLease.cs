using System;
using System.Threading;
using Dependencies.ClrPh;

namespace Dependencies;

/// <summary>
/// A lookup owns one reference to the mapping. A cache holds its own reference
/// until shutdown, so even a background lookup still in progress can finish safely.
/// </summary>
public sealed class PeLease : IDisposable
{
    private sealed class Mapping(PE module)
    {
        public PE Module { get; } = module;
        public int References = 1;
    }

    private Mapping mapping;

    internal static PeLease Missing { get; } = new(ModuleSearchStrategy.NOT_FOUND);
    internal static PeLease WithoutHost { get; } = new(ModuleSearchStrategy.ApiSetWithoutHost);

    public ModuleSearchStrategy Strategy { get; }
    public PE Module => mapping?.Module;

    private PeLease(ModuleSearchStrategy strategy, Mapping mapping = null)
    {
        Strategy = strategy;
        this.mapping = mapping;
    }

    internal static PeLease Open(string path, bool verifyChecksums, ModuleSearchStrategy strategy)
    {
        var module = new PE(path);
        if (module.Load(verifyChecksums))
            return new(strategy, new Mapping(module));

        module.Dispose();
        return Missing;
    }

    // The caller must own the source lease for the duration of this call.
    internal PeLease Borrow(ModuleSearchStrategy strategy)
    {
        Interlocked.Increment(ref mapping.References);
        return new(strategy, mapping);
    }

    public void Dispose()
    {
        var owned = Interlocked.Exchange(ref mapping, null);
        if (owned != null && Interlocked.Decrement(ref owned.References) == 0)
            owned.Module.Dispose();
    }
}
