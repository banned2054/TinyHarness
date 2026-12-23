namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>验证 R1-B 正文同源共享、异源隔离、换行/空串/缺失值保真、3 条未启动调用差异及外部附件不可变性、身份与路径安全。</para>
///     <para>Verifies R1-B same-source content sharing, cross-source isolation, verbatim newline/empty/null preservation, 3 not-started call differences, and external attachment immutability, identity, and path safety.</para>
/// </summary>
public sealed class R1BContentAndAttachmentTests
{
    private const string SessionA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SessionB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly byte[] MinimalPng  = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01, 0x02, 0x03];
    private static readonly byte[] MinimalPng2 = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x09, 0x08, 0x07];

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r1b-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void SameSourceShares_WhileCrossInvocationCrossSessionAndCrossScopeNeverMerge()
    {
        var store = new ContentBlobContractStore();
        const string identicalText = "{\"path\":\"src/Program.cs\"}\r\n";

        var protoArg = store.PutOrShare(SessionA, ContentSourceScope.ToolArguments, "run:r1:inv:inv-1", identicalText);
        var uiArg    = store.PutOrShare(SessionA, ContentSourceScope.ToolArguments, "run:r1:inv:inv-1", identicalText);
        Assert.That(protoArg, Is.EqualTo(uiArg));
        Assert.That(store.TotalBlobCount, Is.EqualTo(1));

        var otherInvArg = store.PutOrShare(SessionA, ContentSourceScope.ToolArguments, "run:r1:inv:inv-2", identicalText);
        Assert.That(otherInvArg, Is.Not.EqualTo(protoArg));

        var otherSessionArg = store.PutOrShare(SessionB, ContentSourceScope.ToolArguments, "run:r1:inv:inv-1", identicalText);
        Assert.That(otherSessionArg, Is.Not.EqualTo(protoArg));

        var auditSummary = store.PutOrShare(SessionA, ContentSourceScope.AuditSummary, "run:r1:inv:inv-1", identicalText);
        Assert.That(auditSummary, Is.Not.EqualTo(protoArg));
        Assert.That(store.TotalBlobCount, Is.EqualTo(4));

        var ex = Assert.Throws<ContractViolationException>(() =>
            store.ReadForProtocolRecovery(SessionA, auditSummary!.Value));
        Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        var crossSessionEx = Assert.Throws<ContractViolationException>(() =>
            store.Read(SessionB, protoArg));
        Assert.That(crossSessionEx!.Kind, Is.EqualTo(ContractErrorKind.UnknownSessionOrRun));
    }

    [Test]
    public void PreservesRawNewlinesEmptyVsNullAndThreeNotStartedCallDifferences()
    {
        var store = new ContentBlobContractStore();

        var crlf = store.PutOrShare(SessionA, ContentSourceScope.ToolStdout, "run:r1:inv:inv-1", "line1\r\nline2\r\n");
        var lf   = store.PutOrShare(SessionA, ContentSourceScope.ToolStdout, "run:r1:inv:inv-1", "line1\nline2\n");
        Assert.That(crlf, Is.Not.EqualTo(lf));
        Assert.That(store.Read(SessionA, crlf)!.BodyText, Is.EqualTo("line1\r\nline2\r\n"));
        Assert.That(store.Read(SessionA, lf)!.BodyText, Is.EqualTo("line1\nline2\n"));

        var emptyRef = store.PutOrShare(SessionA, ContentSourceScope.ToolStderr, "run:r1:inv:inv-1", string.Empty);
        var nullRef  = store.PutOrShare(SessionA, ContentSourceScope.ToolStderr, "run:r1:inv:inv-1", null);
        Assert.That(emptyRef, Is.Not.Null);
        Assert.That(store.Read(SessionA, emptyRef)!.ByteLength, Is.Zero);
        Assert.That(nullRef, Is.Null);

        var (execProto, execUi) = store.PutToolResults(SessionA, "r1", "inv-exec", "ok output", "ok output");
        Assert.That(execProto, Is.EqualTo(execUi));

        for (var i = 1; i <= 3; i++)
        {
            var (notStartedProto, notStartedUi) = store.PutToolResults(
                SessionA, "r1", $"inv-ns-{i}",
                "Tool call was not started because the run stopped.",
                uiResultText : null);
            Assert.That(notStartedProto, Is.Not.Null);
            Assert.That(notStartedUi, Is.Null);
            Assert.That(store.ReadForProtocolRecovery(SessionA, notStartedProto!.Value),
                        Does.Contain("not started"));
        }
    }

    [Test]
    public void AttachmentLifecycle_CoversSaveRollbackMissingTamperedOrphanAndTombstoneDeletion()
    {
        var dir = CreateTempDir();
        try
        {
            var attachments = new SessionAttachmentContractStore(dir);
            var inputId     = "10000000000000000000000000000001";
            var attId1      = "20000000000000000000000000000001";
            var attId2      = "20000000000000000000000000000002";

            Assert.Throws<IOException>(() =>
                attachments.SaveAttachment(SessionA, inputId, attId1, "image/png", MinimalPng, simulateDbCommitFailure : true));
            Assert.That(File.Exists(attachments.GetAttachmentFullPath(SessionA, attId1)), Is.False);
            Assert.That(attachments.FindOrphanFiles(), Is.Empty);

            var saved = attachments.SaveAttachment(SessionA, inputId, attId1, "image/png", MinimalPng);
            Assert.That(saved.RelativePath, Does.StartWith(Path.Combine("content-v2", "images")));
            Assert.That(attachments.ReadVerified(SessionA, attId1), Is.EqualTo(MinimalPng));

            var path1    = attachments.GetAttachmentFullPath(SessionA, attId1);
            var tampered = (byte[])MinimalPng.Clone();
            tampered[^1] ^= 0xFF;
            File.WriteAllBytes(path1, tampered);
            var tamperEx = Assert.Throws<StorageContractException>(() => attachments.ReadVerified(SessionA, attId1));
            Assert.That(tamperEx!.Category, Is.EqualTo(StorageErrorCategory.AttachmentMissingOrDamaged));

            File.WriteAllBytes(path1, MinimalPng);
            Assert.That(attachments.ReadVerified(SessionA, attId1), Is.EqualTo(MinimalPng));
            File.Delete(path1);
            var missingEx = Assert.Throws<StorageContractException>(() => attachments.ReadVerified(SessionA, attId1));
            Assert.That(missingEx!.Category, Is.EqualTo(StorageErrorCategory.AttachmentMissingOrDamaged));

            var orphanOriginal = attachments.GetAttachmentFullPath(SessionA, attId2);
            File.WriteAllBytes(orphanOriginal, MinimalPng);
            var orphanPending = Path.Combine(Path.GetDirectoryName(orphanOriginal)!, "leftover.pending");
            File.WriteAllBytes(orphanPending, [1, 2, 3]);
            var orphans = attachments.FindOrphanFiles();
            Assert.That(orphans, Has.Count.EqualTo(2));

            attachments.DeleteSessionWithTombstone(SessionA);
            Assert.That(Directory.Exists(Path.GetDirectoryName(orphanOriginal)!), Is.False);
            Assert.Throws<StorageContractException>(() => attachments.ReadVerified(SessionA, attId1));
            Assert.Throws<ContractViolationException>(() =>
                attachments.SaveAttachment(SessionA, inputId, attId2, "image/png", MinimalPng));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public void P1_06_AttachmentImmutabilityIdempotencyAndPathTraversalGuards()
    {
        var dir = CreateTempDir();
        try
        {
            var attachments = new SessionAttachmentContractStore(dir);
            var inputId1    = "10000000000000000000000000000001";
            var inputId2    = "10000000000000000000000000000002";
            var attId1      = "20000000000000000000000000000001";
            var attIdPre    = "20000000000000000000000000000009";

            // 1. 路径穿越与非法身份格式在入口直接拒绝（含 Save / Read / Delete / RelativePath 解析）。
            Assert.Throws<StorageContractException>(() =>
                attachments.SaveAttachment("../escape", inputId1, attId1, "image/png", MinimalPng));
            Assert.Throws<StorageContractException>(() =>
                attachments.DeleteSessionWithTombstone("..\\escape"));
            Assert.Throws<StorageContractException>(() =>
                AttachmentPathGuard.ResolveContainedRelativePath(dir, "..\\outside.original"));
            Assert.Throws<StorageContractException>(() =>
                AttachmentPathGuard.ResolveContainedRelativePath(dir, Path.Combine(dir, "abs.original")));

            // 2. 同身份同内容重复保存幂等返回；同身份不同内容或不同 InputId 冲突拒绝且不覆盖原记录。
            var first  = attachments.SaveAttachment(SessionA, inputId1, attId1, "image/png", MinimalPng);
            var replay = attachments.SaveAttachment(SessionA, inputId1, attId1, "image/png", MinimalPng);
            Assert.That(replay, Is.EqualTo(first));

            var diffContentEx = Assert.Throws<StorageContractException>(() =>
                attachments.SaveAttachment(SessionA, inputId1, attId1, "image/png", MinimalPng2));
            Assert.That(diffContentEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

            var diffInputEx = Assert.Throws<StorageContractException>(() =>
                attachments.SaveAttachment(SessionA, inputId2, attId1, "image/png", MinimalPng));
            Assert.That(diffInputEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(attachments.ReadVerified(SessionA, attId1), Is.EqualTo(MinimalPng));

            // 3. 磁盘已有未登记同名文件但字节不匹配：拒绝覆盖且拒绝登记新元数据，原文件不被删除。
            var prePath = attachments.GetAttachmentFullPath(SessionA, attIdPre);
            Directory.CreateDirectory(Path.GetDirectoryName(prePath)!);
            File.WriteAllBytes(prePath, MinimalPng2);

            var preMismatchEx = Assert.Throws<StorageContractException>(() =>
                attachments.SaveAttachment(SessionA, inputId1, attIdPre, "image/png", MinimalPng));
            Assert.That(preMismatchEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(File.ReadAllBytes(prePath), Is.EqualTo(MinimalPng2));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }
}
