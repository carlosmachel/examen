using Factory.Core.Domain;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;

namespace Factory.Tests;

public sealed class SafePathGuardAndPersistenceTests : IDisposable
{
    private readonly string _tempRoot;

    public SafePathGuardAndPersistenceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("sub/../../escape.json")]
    public void SafePathGuard_BlocksPathTraversal(string maliciousPath)
    {
        var guard = new SafePathGuard(_tempRoot);

        Assert.Throws<PathTraversalException>(() => guard.ResolvePath(maliciousPath));
    }

    [Fact]
    public void SafePathGuard_BlocksSiblingPrefixConfusion()
    {
        var root = Path.Combine(_tempRoot, "state");
        var guard = new SafePathGuard(root);

        Assert.Throws<PathTraversalException>(() => guard.ResolvePath("../state-evil/item.json"));
    }

    [Theory]
    [InlineData("../WI-001")]
    [InlineData("dir/WI-001")]
    [InlineData("dir\\WI-001")]
    [InlineData("WI..001")]
    public void SafePathGuard_BlocksMaliciousWorkItemIdentifiers(string badId)
    {
        var guard = new SafePathGuard(_tempRoot);

        Assert.Throws<PathTraversalException>(() => guard.ResolveSafeFileName(badId, ".json"));
    }

    [Fact]
    public async Task JsonFileWorkItemStore_PersistsAtomicallyAndRestoresFullState()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-200", "Atomic persistence test");
        item.SubmitForSpecApproval("docs/specs/wi-200.md", "docs/adr/001.md", "carlos");
        item.ApproveSpec("carlos");
        item.BeginVerification("orchestrator");
        item.RecordVerificationSuccess(new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "3 files changed",
            ExecutionOutput: "OK",
            CollectedAtUtc: new DateTimeOffset(2026, 11, 26, 19, 0, 0, TimeSpan.Zero)));

        await store.SaveAsync(item);

        // Save again to verify atomic overwrite leaves no orphaned temp files
        item.Accept("carlos");
        await store.SaveAsync(item);

        Assert.True(await store.ExistsAsync("WI-200"));
        var loaded = await store.LoadAsync("WI-200");

        Assert.NotNull(loaded);
        Assert.Equal(WorkItemState.Accepted, loaded.State);
        Assert.Equal(item.TransitionHistory.Count, loaded.TransitionHistory.Count);
        Assert.True(loaded.Evidence?.IsSufficientForAcceptance);

        var tempFiles = Directory.GetFiles(_tempRoot, "*.tmp");
        Assert.Empty(tempFiles);
    }

    [Fact]
    public async Task JsonFileWorkItemStore_SerializesFailedAttemptCountAndRoundTrips()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-201", "Failed attempt counter persistence", maxAttempts: 3);
        item.SubmitForSpecApproval("docs/specs/wi-201.md", "docs/adr/001.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure("Build error CS0103");

        await store.SaveAsync(item);

        var json = await File.ReadAllTextAsync(Path.Combine(_tempRoot, "WI-201.json"));
        Assert.Contains("\"failedAttemptCount\": 1", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"attemptCount\"", json, StringComparison.Ordinal);

        var loaded = await store.LoadAsync("WI-201");
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded.FailedAttemptCount);
        Assert.Equal(WorkItemState.Implementing, loaded.State);
    }
}
