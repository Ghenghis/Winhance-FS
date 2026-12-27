using System;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>
/// What a project's last restore check was made with, as it is now (see <see cref="IEvidenceInputSource"/>): <c>copy</c>
/// is the list of files that were copied. It still holds while the project has exactly those files and the copy has them
/// too. While the drive with the copy is away that cannot be told. Files are listed, not read.
/// </summary>
public sealed class CopyInputs(IVolumeIdentityService volumes, IEvidenceStore evidence, string? folder = null) : IEvidenceInputSource
{
    /// <summary>The name of the input.</summary>
    public const string Name = "copy";

    private readonly string _folder = folder ?? CopyManifests.DefaultFolder();

    /// <inheritdoc/>
    public bool Reads(string name) => name == Name;

    /// <inheritdoc/>
    public string? Read(ProjectLocation at, string name)
    {
        ArgumentNullException.ThrowIfNull(at);
        var receipt = evidence.Of(at.Project.Id).FirstOrDefault(r => r.CheckId == CopyManifests.RestoreCheck);
        var now = volumes.Current();
        if (at.Path is not { } project || receipt?.Inputs.FirstOrDefault(i => i.Name == Name)?.Fingerprint is not { } digest
            || CopyManifests.Load(_folder, receipt.LocalRefs.FirstOrDefault(), digest) is not { Target: not null } manifest
            || VolumeRef.Resolve(now, manifest.Target) is not { } copy)
        {
            return null;
        }

        try
        {
            return !manifest.Files.All(f => new FileInfo(ExactPath.For(Path.Combine(copy, f.Path))) is { Exists: true } file && file.Length == f.Size) ? EvidenceChecks.Missing
                : CopyPlanner.IsAsListed(now, project, manifest) ? digest
                : "changed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
