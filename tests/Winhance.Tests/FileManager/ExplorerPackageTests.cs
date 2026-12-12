using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plans D7 and D1: the sparse package of the Setup install. Nothing here installs a package, a certificate or a
/// registry entry: the manifest is checked against the code, the package is built and signed in a temporary folder
/// (when the Windows SDK's makeappx is on this PC), and the certificate store is a fake.
/// </summary>
public class ExplorerPackageTests
{
    private static readonly string Repo = FindRepo();

    private static readonly XNamespace Foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

    private static XDocument Manifest() => XDocument.Load(Path.Combine(Repo, "extras", "explorer", "AppxManifest.xml"));

    [Fact]
    public void The_Manifest_Names_The_Package_The_Code_Signs_And_Registers()
    {
        var doc = Manifest();
        var identity = doc.Root!.Element(Foundation + "Identity")!;
        identity.Attribute("Name")!.Value.Should().Be(ExplorerPackage.Name);
        identity.Attribute("Publisher")!.Value.Should().Be(ExplorerPackage.Publisher);
        var app = doc.Descendants(Foundation + "Application").Single();
        app.Attribute("Id")!.Value.Should().Be(ExplorerPackage.ApplicationId);
        app.Attribute("Executable")!.Value.Should().Be("Winhance.exe");
        doc.Root.Descendants().Where(e => e.Name.LocalName == "Capability").Select(e => e.Attribute("Name")!.Value)
            .Should().Contain(new[] { "runFullTrust", "systemAIModels" });
        doc.Root.Descendants().Single(e => e.Name.LocalName == "AllowExternalContent").Value.Should().Be("true");
    }

    [Fact]
    public void The_App_Manifest_Asks_For_The_Identity_Of_This_Package()
    {
        // Winhance.exe gets package identity (D1) only when its own manifest names the registered package.
        var doc = XDocument.Load(Path.Combine(Repo, "src", "Winhance.WPF", "App.manifest"));
        var msix = doc.Descendants().Single(e => e.Name.LocalName == "msix");
        msix.Name.NamespaceName.Should().Be("urn:schemas-microsoft-com:msix.v1");
        msix.Attribute("publisher")!.Value.Should().Be(ExplorerPackage.Publisher);
        msix.Attribute("packageName")!.Value.Should().Be(ExplorerPackage.Name);
        msix.Attribute("applicationId")!.Value.Should().Be(ExplorerPackage.ApplicationId);
    }

    [Fact]
    public void Every_Menu_Verb_Has_A_Com_Class_The_Handler_Serves()
    {
        var doc = Manifest();
        var verbs = doc.Descendants().Where(e => e.Name.LocalName == "Verb").Select(e => e.Attribute("Clsid")!.Value.ToUpperInvariant()).Distinct().ToList();
        var classes = doc.Descendants().Where(e => e.Name.LocalName == "Class").ToList();
        verbs.Should().HaveCount(3);
        classes.Select(c => c.Attribute("Id")!.Value.ToUpperInvariant()).Should().BeEquivalentTo(verbs);
        classes.Should().OnlyContain(c => c.Attribute("Path")!.Value == "winhance_shell.dll");

        // The handler (Rust, src/nexus_shell) has the same three class ids.
        var handler = File.ReadAllText(Path.Combine(Repo, "src", "nexus_shell", "src", "lib.rs")).ToUpperInvariant();
        foreach (var clsid in verbs)
        {
            handler.Should().Contain(clsid.Replace("-", "_", StringComparison.Ordinal), $"lib.rs serves {clsid}");
        }

        doc.Descendants().Where(e => e.Name.LocalName == "ItemType").Select(e => e.Attribute("Type")!.Value)
            .Should().BeEquivalentTo(new[] { "Directory", @"Directory\Background" });
    }

    [Fact]
    public void A_Certificate_Is_Self_Signed_For_Code_Signing_With_The_Publisher_As_Subject()
    {
        var now = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        using var cert = ExplorerPackage.CreateCertificate(now);

        cert.Subject.Should().Be(ExplorerPackage.Publisher);
        cert.Issuer.Should().Be(ExplorerPackage.Publisher);
        cert.HasPrivateKey.Should().BeTrue();
        cert.NotAfter.Should().BeAfter(now.AddYears(9).UtcDateTime);
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>()
            .Select(o => o.Value).Should().Equal("1.3.6.1.5.5.7.3.3");
        cert.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.Should().BeFalse();
    }

    [Fact]
    public void Prepare_Signs_A_Copy_And_Trusts_Only_The_Public_Certificate()
    {
        var dir = Directory.CreateTempSubdirectory("wfs-pkg-");
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(dir.FullName, ExplorerPackage.Folder));
            File.WriteAllText(Path.Combine(folder.FullName, ExplorerPackage.UnsignedFile), "unsigned");
            var store = new FakeStore();
            string? signedPath = null;
            var setup = new ExplorerPackageSetup(store, sign: (cert, path) =>
            {
                cert.HasPrivateKey.Should().BeTrue();
                signedPath = path;
            });

            setup.Prepare(dir.FullName, new StringBuilder()).Should().Be(0);

            signedPath.Should().Be(Path.Combine(folder.FullName, ExplorerPackage.SignedFile));
            File.ReadAllText(signedPath!).Should().Be("unsigned", "the shipped package is copied, then signed");
            store.Removed.Should().Equal(ExplorerPackage.Publisher);
            store.Added.Should().ContainSingle().Which.HasPrivateKey.Should().BeFalse();
            store.Added[0].Subject.Should().Be(ExplorerPackage.Publisher);

            setup.Remove(new StringBuilder()).Should().Be(0);
            store.Removed.Should().HaveCount(2);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Prepare_Does_Nothing_Without_A_Package()
    {
        var dir = Directory.CreateTempSubdirectory("wfs-pkg-");
        try
        {
            var store = new FakeStore();
            new ExplorerPackageSetup(store, sign: (_, _) => throw new InvalidOperationException("not signed"))
                .Prepare(dir.FullName, new StringBuilder()).Should().Be(0);
            store.Added.Should().BeEmpty();
            store.Removed.Should().BeEmpty();
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Only_The_Explorer_Package_Switch_Is_Handled_Before_The_App_Starts()
    {
        ExplorerPackageSetup.RunIfAsked(Array.Empty<string>(), ".").Should().BeNull();
        ExplorerPackageSetup.RunIfAsked(new[] { "--open", @"C:\" }, ".").Should().BeNull();
    }

    /// <summary>
    /// Builds the real package (makeappx from the Windows SDK, as the release workflow does) in a temporary folder
    /// and signs it with a certificate made here, kept in memory: the signature in the package names the publisher.
    /// Nothing is trusted or registered. Skipped (passes) on a PC without the Windows SDK.
    /// </summary>
    [Fact]
    public void The_Package_Builds_And_Signs_With_A_Certificate_Made_Here()
    {
        var makeappx = FindMakeAppx();
        if (makeappx == null)
        {
            return;
        }

        var dir = Directory.CreateTempSubdirectory("wfs-pkg-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(dir.FullName, "content"));
            var source = Path.Combine(Repo, "extras", "explorer");
            File.WriteAllText(
                Path.Combine(content.FullName, "AppxManifest.xml"),
                File.ReadAllText(Path.Combine(source, "AppxManifest.xml")).Replace("Version=\"0.0.0.0\"", "Version=\"2.3.0.0\"", StringComparison.Ordinal));
            Directory.CreateDirectory(Path.Combine(content.FullName, "Assets"));
            foreach (var png in Directory.GetFiles(Path.Combine(source, "Assets"), "*.png"))
            {
                File.Copy(png, Path.Combine(content.FullName, "Assets", Path.GetFileName(png)));
            }

            var package = Path.Combine(dir.FullName, ExplorerPackage.UnsignedFile);
            var pack = Process.Start(new ProcessStartInfo(makeappx, $"pack /o /nv /d \"{content.FullName}\" /p \"{package}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var output = pack.StandardOutput.ReadToEnd() + pack.StandardError.ReadToEnd();
            pack.WaitForExit();
            pack.ExitCode.Should().Be(0, output);
            ExplorerPackage.SignerSubject(package).Should().BeNull("makeappx packs it unsigned");

            using var cert = ExplorerPackage.CreateCertificate(DateTimeOffset.UtcNow);
            ExplorerPackage.Sign(package, cert);

            ExplorerPackage.SignerSubject(package).Should().Be(ExplorerPackage.Publisher);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    internal static string? FindMakeAppx()
    {
        var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
        if (!Directory.Exists(kits))
        {
            return null;
        }

        return Directory.GetDirectories(kits, "10.*")
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
            .Select(d => Path.Combine(d, "x64", "makeappx.exe"))
            .FirstOrDefault(File.Exists);
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Winhance.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    private sealed class FakeStore : ITrustedPeopleStore
    {
        public List<X509Certificate2> Added { get; } = new();

        public List<string> Removed { get; } = new();

        public void Add(X509Certificate2 certificate) => Added.Add(X509CertificateLoader.LoadCertificate(certificate.RawData));

        public int RemoveBySubject(string subject)
        {
            Removed.Add(subject);
            return 0;
        }
    }
}
