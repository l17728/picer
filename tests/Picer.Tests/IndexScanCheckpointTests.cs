using Picer.Core.Indexing;
using Picer.Core.Models;

namespace Picer.Tests;

public sealed class IndexScanCheckpointTests
{
    [Fact]
    public void ResumeUsesOnlyRemainingSourcesThatAreStillConfigured()
    {
        var root = Path.Combine(Path.GetTempPath(), "scan-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "scan.json");
            var finished = new SourceFolder { Id = 1, Path = Path.Combine(root, "finished") };
            var pending = new SourceFolder { Id = 2, Path = Path.Combine(root, "pending") };
            var removed = new SourceFolder { Id = 3, Path = Path.Combine(root, "removed") };
            var store = new IndexScanCheckpointStore(path);
            store.Save([finished, pending, removed]);
            store.Save([pending, removed]);

            var restarted = new IndexScanCheckpointStore(path);
            var replacement = new SourceFolder { Id = removed.Id, Path = Path.Combine(root, "replacement") };
            Assert.Same(pending, Assert.Single(restarted.Load([finished, pending, replacement])));
            restarted.Clear();
            Assert.Empty(store.Load([pending]));
        }
        finally { Directory.Delete(root, true); }
    }
}
