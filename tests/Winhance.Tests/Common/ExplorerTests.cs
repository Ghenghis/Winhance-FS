using System.IO;
using FluentAssertions;
using Winhance.WPF.Features.Common.Utilities;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Winhance never asks Explorer for a place that is gone ("Location is not available").</summary>
public class ExplorerTests
{
    [Fact]
    public void A_Missing_Folder_Falls_Back_To_The_Nearest_Folder_That_Is_There()
    {
        var root = Directory.CreateTempSubdirectory("wfs-explorer-").FullName;
        try
        {
            Explorer.NearestFolder(root).Should().Be(root);
            Explorer.NearestFolder(Path.Combine(root, "Reports", "deeper")).Should().Be(root);
            Explorer.NearestFolder(@"Q:\no\such\drive").Should().BeNull();
            Explorer.NearestFolder(null).Should().BeNull();
            Explorer.Select("  ").Should().BeFalse();
            Explorer.OpenFolder(@"Q:\no\such\drive").Should().BeFalse("nothing is opened when no folder is left");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
