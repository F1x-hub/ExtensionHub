// Entry point of the hub tests. Everything runs against temporary folders, a
// private registry subtree and a local feed server: the real installation,
// the real HKCU keys of the hub and the network are never touched.
internal static class TestMain
{
    private static int Main()
    {
        FeedServer.Start();
        try
        {
            using (var world = new TestWorld())
                LegacyChecks.Run();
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
