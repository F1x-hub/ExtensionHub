// Named mutexes of the hub. The order is fixed: the hub gate first, then
// product mutexes sorted by product id. Never the other way round.
//
// A mutex belongs to the thread that took it, so every lock here is taken and
// released inside one synchronous method.
internal sealed class HeldMutex : IDisposable
{
    private readonly Mutex mutex;
    public bool Held { get; private set; }

    private HeldMutex(Mutex mutex, bool held)
    {
        this.mutex = mutex;
        Held = held;
    }

    public static HeldMutex Take(string name, TimeSpan wait)
    {
        var mutex = new Mutex(false, name);
        bool held;
        try { held = mutex.WaitOne(wait); }
        // The previous owner was killed while it held the lock; it is ours now.
        catch (AbandonedMutexException) { held = true; }
        return new HeldMutex(mutex, held);
    }

    public void Dispose()
    {
        if (Held)
        {
            Held = false;
            mutex.ReleaseMutex();
        }
        mutex.Dispose();
    }
}

internal sealed class HeldLocks : IDisposable
{
    private readonly List<HeldMutex> held = [];
    public bool Held { get; private set; } = true;

    public bool Add(HeldMutex mutex)
    {
        held.Add(mutex);
        if (!mutex.Held) Held = false;
        return mutex.Held;
    }

    public void Dispose()
    {
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
        held.Clear();
    }
}

internal static partial class Program
{
    internal static string GateMutexName => $@"Global\ExtensionHub.Gate{Env.NameTag}.{Env.UserSid}";
    internal static string ProductMutexName(Product product) => $"{product.MutexName}{Env.NameTag}.{Env.UserSid}";

    internal static HeldMutex TakeGate(TimeSpan wait) => HeldMutex.Take(GateMutexName, wait);
    internal static HeldMutex TakeProduct(Product product, TimeSpan wait) => HeldMutex.Take(ProductMutexName(product), wait);
    internal static HeldMutex TryProduct(Product product) => TakeProduct(product, TimeSpan.Zero);

    // The gate and one product, for anything that changes that product's setup
    // or starts replacing its folder.
    internal static HeldLocks TakeGateAndProduct(Product product, TimeSpan gateWait, TimeSpan productWait)
    {
        var locks = new HeldLocks();
        if (locks.Add(TakeGate(gateWait))) locks.Add(TakeProduct(product, productWait));
        return locks;
    }

    // The gate and every product: self-update, migration and uninstall.
    internal static HeldLocks TakeEverything(TimeSpan gateWait, TimeSpan productWait)
    {
        var locks = new HeldLocks();
        if (!locks.Add(TakeGate(gateWait))) return locks;
        foreach (var product in Products.All)
            if (!locks.Add(TakeProduct(product, productWait))) break;
        return locks;
    }
}
