// Entry point of the hub tests. Everything runs against temporary folders, a
// private registry subtree and a local feed server: the real installation,
// the real HKCU keys of the hub and the network are never touched.
internal static class TestMain
{
    private static int Main(string[] args)
    {
#if HUB_MAC
        // Another process that holds a lock file until it is killed.
        if (args is ["--hold", var file])
        {
            using var held = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Console.WriteLine("held");
            Thread.Sleep(Timeout.Infinite);
        }
#endif
        FeedServer.Start();
        try
        {
#if !HUB_TEST_CHANNEL && !HUB_MAC
            // The checks of hub 1.2.2 name the release hosts, ids and the media player.
            using (var world = new TestWorld())
                LegacyChecks.Run();
#endif
            HubTests.Run();
            return 0;
        }
        finally
        {
            FeedServer.Stop();
            TestWorld.RemoveRegistryRoot();
        }
    }
}
