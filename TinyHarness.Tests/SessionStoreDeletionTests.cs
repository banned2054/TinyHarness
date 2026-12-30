using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

[TestFixture]
public sealed class SessionStoreDeletionTests
{
    [Test]
    public async Task Delete_HoldsWriterLockAndRefusesOccupiedSession()
    {
        using var temp = new TestTempDir();
        var workspace = temp.CreateDirectory("workspace");
        var store = temp.CreateDirectory("sessions");
        var id = Guid.NewGuid().ToString("N");
        var logPath = Path.Combine(store, id + SessionLogFormat.LogFileSuffix);
        await SeedSessionAsync(store, workspace, id);

        using (new FileStream(Path.Combine(store, id + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                              FileShare.None))
        {
            await Assert.ThrowsAsync<SessionStoreException>(async () =>
                await SessionStoreDeletion.DeleteAsync(store, workspace, id, CancellationToken.None));
            Assert.That(File.Exists(logPath), Is.True, "writer 占用时不得删除日志。");
        }

        await SessionStoreDeletion.DeleteAsync(store, workspace, id, CancellationToken.None);
        Assert.That(File.Exists(logPath), Is.False);
    }

    [Test]
    public async Task Delete_RejectsStoreInsideWorkspaceWithoutChangingLog()
    {
        using var temp = new TestTempDir();
        var workspace = temp.CreateDirectory("workspace");
        var store = temp.CreateDirectory(Path.Combine("workspace", "sessions"));
        var id = Guid.NewGuid().ToString("N");
        var logPath = Path.Combine(store, id + SessionLogFormat.LogFileSuffix);
        await SeedSessionAsync(store, workspace, id);

        await Assert.ThrowsAsync<SessionStoreException>(async () =>
            await SessionStoreDeletion.DeleteAsync(store, workspace, id, CancellationToken.None));
        Assert.That(File.Exists(logPath), Is.True);
    }

    private static Task SeedSessionAsync(string store, string workspace, string id)
    {
        var session = new ChatSession(id, workspace,
                                      new SessionModelIdentity("offline", "https://offline.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        return new LegacyJsonlFixture(store, id).CommitAsync(session, new ConversationContext(),
                                                             CancellationToken.None);
    }
}
