namespace TinyHarness.Tests;

public class TestTempDirTests
{
    [Test]
    [Platform("Win")]
    public async Task RunStrictAsync_PreservesBodyAndLockedFileCleanupFailures()
    {
        var primary = new InvalidOperationException("Test body failed.");
        FileStream? handle = null;
        string? root = null;
        try
        {
            var error = await TestAssert.ThrowsAsync<AggregateException>(() => TestTempDir.RunStrictAsync(dir =>
            {
                root = dir.Root;
                handle = File.Open(Path.Combine(root, "locked"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                throw primary;
            }));
            Assert.That(error.InnerExceptions, Has.Count.EqualTo(2));
            Assert.That(error.InnerExceptions[0], Is.SameAs(primary));
            Assert.That(error.InnerExceptions[1], Is.TypeOf<IOException>());
            Assert.That(error.InnerExceptions[1].Message, Does.Contain(root!));
        }
        finally
        {
            handle?.Dispose();
            if (root is not null && Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
