using System.IO.Compression;
using Rxdk.Engine.Bootstrap;
using Xunit;

namespace Rxdk.Engine.Tests;

/// <summary>
/// Which files of the RXDK-Tools release zip the installer writes, and where: everything in its
/// tools/ folder, keeping subfolders such as the CMake toolchain's cmake/Platform/.
/// </summary>
public sealed class HostToolsInstallerTests
{
    [Theory]
    [InlineData("rxdk-managed-win-x64/tools/Rxdk.Cli.exe", "Rxdk.Cli.exe")]
    [InlineData("dist/rxdk-managed-linux-x64/tools/imagebld", "imagebld")]
    [InlineData("tools/xbcp.exe", "xbcp.exe")]
    [InlineData("rxdk-managed-win-x64/tools/cmake/RxdkToolchain.cmake", "cmake/RxdkToolchain.cmake")]
    [InlineData("rxdk-managed-win-x64/tools/cmake/Platform/XboxOG.cmake", "cmake/Platform/XboxOG.cmake")]
    [InlineData(@"rxdk-managed-win-x64\tools\cmake\RxdkTitle.cmake", "cmake/RxdkTitle.cmake")]
    [InlineData("rxdk-managed-win-x64/install-dotnet-runtime.ps1", null)]
    [InlineData("rxdk-managed-win-x64/runtime/dotnet-runtime.exe", null)]
    public void ToolsArchiveTarget(string entry, string? expected)
    {
        Assert.Equal(expected, HostToolsInstaller.ToolsArchiveTarget(entry));
    }

    [Fact]
    public void Extract_DatesTheFileNow_NotWithTheZipEntryTime()
    {
        using var zip = new MemoryStream();
        using (var writer = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = writer.CreateEntry("tools/XboxOG.cmake");
            entry.LastWriteTime = DateTimeOffset.Now.AddDays(1);
            using var stream = entry.Open();
            stream.WriteByte((byte)'x');
        }

        var target = Path.Combine(Path.GetTempPath(), $"rxdk-extract-{Guid.NewGuid():N}.cmake");
        try
        {
            var before = DateTime.UtcNow.AddMinutes(-1);
            using var reader = new ZipArchive(zip, ZipArchiveMode.Read);
            HostToolsInstaller.ExtractOverwriteResilient(reader.Entries[0], target);

            Assert.InRange(File.GetLastWriteTimeUtc(target), before, DateTime.UtcNow.AddMinutes(1));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void ResolveTarget_KeepsSubfoldersUnderTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "rxdk-tools-root");
        Assert.Equal(
            Path.Combine(root, "cmake", "Platform", "XboxOG.cmake"),
            HostToolsInstaller.ResolveTarget(root, "cmake/Platform/XboxOG.cmake"));
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("cmake/../../evil.exe")]
    public void ResolveTarget_RefusesEntriesOutsideTheRoot(string relative)
    {
        var root = Path.Combine(Path.GetTempPath(), "rxdk-tools-root");
        Assert.Throws<InvalidOperationException>(() => HostToolsInstaller.ResolveTarget(root, relative));
    }
}
