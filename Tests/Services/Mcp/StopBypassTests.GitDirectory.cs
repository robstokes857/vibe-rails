using Xunit;

namespace Tests.Services.Mcp;

public sealed partial class StopBypassTests
{
    [Fact]
    public async Task AKnownGitDirectoryReadsTheExceptionWithoutAskingGit()
    {
        // VIBE-375: the hooks' shared capture already found the git directory, so the exception
        // read starts no git. A path git cannot open proves no git ran for the second read.
        await Approve();
        var saved = (await store.ReadAsync(root, Ct))!;
        var missing = Path.Combine(root, "not-a-checkout");
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(missing, Ct));

        var read = (await store.ReadAsync(missing, Ct, Path.Combine(root, ".git")))!;

        Assert.Equal((saved.Id, "approved"), (read.Id, read.Status));
        Assert.Equal(saved.Scope.StagedTree, read.Approval!.Scope.StagedTree);
    }
}
