using System.Text;
using LAP.APP.Services;

namespace LAP.Context.Tests;

[TestClass]
[TestCategory("WindowsOnly")]
public sealed class WindowsDpapiApiKeyStoreTests
{
    [TestMethod]
    public async Task SaveThenLoad_ReturnsOriginalKey()
    {
        await WithStore(async (store, path) =>
        {
            await store.SaveAsync("dpapi-test-key-roundtrip");
            Assert.AreEqual("dpapi-test-key-roundtrip", await store.LoadAsync());
            byte[] data = await File.ReadAllBytesAsync(path);
            Assert.IsFalse(Encoding.UTF8.GetString(data).Contains("dpapi-test-key-roundtrip", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public async Task SaveAgain_ReplacesExistingKey()
    {
        await WithStore(async (store, _) =>
        {
            await store.SaveAsync("dpapi-test-key-old");
            await store.SaveAsync("dpapi-test-key-new");
            Assert.AreEqual("dpapi-test-key-new", await store.LoadAsync());
        });
    }

    [TestMethod]
    public async Task Delete_RemovesKey()
    {
        await WithStore(async (store, path) =>
        {
            await store.SaveAsync("dpapi-test-key-delete");
            await store.DeleteAsync();
            Assert.IsFalse(File.Exists(path));
            Assert.IsNull(await store.LoadAsync());
        });
    }

    [TestMethod]
    public async Task Load_WhenFileMissing_ReturnsNull()
    {
        await WithStore(async (store, path) =>
        {
            Assert.IsFalse(File.Exists(path));
            Assert.IsNull(await store.LoadAsync());
        });
    }

    [TestMethod]
    public async Task Load_WhenCiphertextCorrupt_ThrowsSafeError()
    {
        await WithStore(async (store, path) =>
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4, 5]);
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => store.LoadAsync());
            StringAssert.Contains(error.Message, "расшифровать");
            Assert.IsFalse(error.Message.Contains("dpapi-test-key", StringComparison.Ordinal));
        });
    }

    private static async Task WithStore(Func<WindowsDpapiApiKeyStore, string, Task> action)
    {
        string dir = Path.Combine(Path.GetTempPath(), "LAP-DPAPI-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "test-key.dat");
        try
        {
            await action(new WindowsDpapiApiKeyStore(file), file);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
