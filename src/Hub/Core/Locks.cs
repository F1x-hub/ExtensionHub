// Locks of the hub, seen by every process of the user. The order is fixed: the
// hub gate first, then product locks sorted by product id. Never the other way
// round. Every lock is taken and released inside one synchronous method.
internal sealed class HeldLocks : IDisposable
{
    private readonly List<HeldLock> held = [];
    public bool Held { get; private set; } = true;

    public bool Add(HeldLock taken)
    {
        held.Add(taken);
        if (!taken.Held) Held = false;
        return taken.Held;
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

    internal static HeldLock TakeGate(TimeSpan wait) => Platform.Current.TakeLock(GateMutexName, wait);
    internal static HeldLock TakeProduct(Product product, TimeSpan wait) => Platform.Current.TakeLock(ProductMutexName(product), wait);
    internal static HeldLock TryProduct(Product product) => TakeProduct(product, TimeSpan.Zero);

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
