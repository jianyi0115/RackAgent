using RackAgent.Abstractions;
using Xunit;

namespace RackAgent.Tests;

public class ToolInvocationContextTests
{
    private sealed class StubResolver : IToolImageResolver
    {
        private readonly Dictionary<string, string> _map;

        public StubResolver(Dictionary<string, string> map) => _map = map;

        public bool TryResolve(string reference, out string fullPath)
        {
            return _map.TryGetValue(reference, out fullPath!);
        }
    }

    [Fact]
    public void DefaultsAreFalseAndNull()
    {
        Assert.False(ToolInvocationContext.AllowExternalFileAccess);
        Assert.Null(ToolInvocationContext.ImageResolver);
        Assert.False(ToolInvocationContext.TryResolveImageReference("knowledgeqa-image://x", out _));
    }

    [Fact]
    public async Task UseRestoresValuesAndFlowsIntoAsyncCalls()
    {
        var resolverA = new StubResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://a"] = "C:\\a.png",
        });
        var resolverB = new StubResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://b"] = "C:\\b.png",
        });

        using (ToolInvocationContext.Use(true, resolverA))
        {
            Assert.True(ToolInvocationContext.AllowExternalFileAccess);
            Assert.Same(resolverA, ToolInvocationContext.ImageResolver);
            Assert.True(ToolInvocationContext.TryResolveImageReference("knowledgeqa-image://a", out var path));
            Assert.Equal("C:\\a.png", path);

            await Task.Yield();
            Assert.True(ToolInvocationContext.AllowExternalFileAccess);
            Assert.Same(resolverA, ToolInvocationContext.ImageResolver);

            using (ToolInvocationContext.Use(false, resolverB))
            {
                Assert.False(ToolInvocationContext.AllowExternalFileAccess);
                Assert.Same(resolverB, ToolInvocationContext.ImageResolver);
                Assert.True(ToolInvocationContext.TryResolveImageReference("knowledgeqa-image://b", out _));
                Assert.False(ToolInvocationContext.TryResolveImageReference("knowledgeqa-image://a", out _));
            }

            Assert.True(ToolInvocationContext.AllowExternalFileAccess);
            Assert.Same(resolverA, ToolInvocationContext.ImageResolver);
        }

        Assert.False(ToolInvocationContext.AllowExternalFileAccess);
        Assert.Null(ToolInvocationContext.ImageResolver);
    }

    [Fact]
    public async Task ScopeIsIsolatedBetweenConcurrentFlows()
    {
        var resolver = new StubResolver(new Dictionary<string, string>
        {
            ["knowledgeqa-image://a"] = "C:\\a.png",
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scoped = Task.Run(async () =>
        {
            using (ToolInvocationContext.Use(true, resolver))
            {
                entered.SetResult();
                await release.Task.ConfigureAwait(false);
                return ToolInvocationContext.AllowExternalFileAccess &&
                       ReferenceEquals(ToolInvocationContext.ImageResolver, resolver);
            }
        });

        await entered.Task.ConfigureAwait(false);
        Assert.False(ToolInvocationContext.AllowExternalFileAccess);
        Assert.Null(ToolInvocationContext.ImageResolver);
        release.SetResult();
        Assert.True(await scoped.ConfigureAwait(false));
    }

    [Fact]
    public void DisposeIsIdempotent()
    {
        var resolver = new StubResolver(new Dictionary<string, string>());
        var scope = ToolInvocationContext.Use(true, resolver);
        scope.Dispose();
        scope.Dispose();
        Assert.False(ToolInvocationContext.AllowExternalFileAccess);
        Assert.Null(ToolInvocationContext.ImageResolver);
    }
}
