using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>Makes storage plans (see <see cref="IStoragePlanner"/>).</summary>
public sealed class StoragePlanner(
    IDuplicateFinderService duplicates,
    IForensicsService forensics,
    IVolumeIdentityService volumes,
    IStorageMeter meter,
    IModelProgramProbe programs,
    StoragePlanStore store,
    IWorkCoverage? coverage = null,
    IVolumeLeases? leases = null,
    ReadPace? pace = null) : IStoragePlanner
{
    private readonly IDuplicateFinderService _duplicates = duplicates;
    private readonly IVolumeIdentityService _volumes = volumes;
    private readonly IWorkCoverage? _coverage = coverage;
    private readonly IStorageMeter _meter = meter;
    private readonly IModelProgramProbe _programs = programs;
    private readonly StoragePlanStore _store = store;

    /// <inheritdoc/>
    public Task<StoragePlan> MakeAsync(StorageRequest request, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(
            () => DriveWork.ReadAsync(leases, request.Roots.Select(_volumes.VolumeIdOf), "Storage plan", token => new Run(this, request, progress, token).MakeAsync(), cancellationToken, pace),
            cancellationToken);
    }

    /// <inheritdoc/>
    public StoragePlan? Load(string planId) => _store.Load(planId);

    /// <inheritdoc/>
    public IEnumerable<StorageOmission> Omissions(string planId, int skip = 0) => _store.Omissions(planId, skip);

    /// <inheritdoc/>
    public StorageReceipt? Receipt(string planId) => _store.Receipt(planId);

    /// <summary>One plan in the making.</summary>
    private sealed class Run(StoragePlanner owner, StorageRequest request, IAgentJobProgress? progress, CancellationToken stop)
    {
        private const int MaxDownloads = 10_000;
        private const int MB = 1 << 20;

        private static readonly Verdict OnlineOnly = new(StorageClass.Protected, "only in the cloud: it takes no room here, and deleting it here deletes it there") { OnlineOnly = true };
        private static readonly Verdict WindowsFile = new(StorageClass.System, "belongs to Windows") { Stays = true };
        private static readonly Verdict Running = new(StorageClass.Protected, "a download that may still be running");
        private static readonly Verdict Unfinished = new(StorageClass.Protected, "a copy of Winhance-FS that is not finished; go on with it or take it back under Repairs");
        private static readonly Verdict ExactCopy = new(StorageClass.VerifiedElsewhere, "exact copies of files that are kept");
        private static readonly Verdict UnprovenWeights = new(StorageClass.Unknown, "AI model weights; nothing proves that they can be downloaded again");
        private static readonly string[] WindowsFiles = { "pagefile.sys", "swapfile.sys", "hiberfil.sys", "DumpStack.log.tmp" };

        private readonly ModelShelf _shelf = new();
        private readonly Dictionary<string, OllamaStore> _ollama = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CheckoutCoverage?> _checkouts = new(StringComparer.OrdinalIgnoreCase);
        private readonly PriorityQueue<Compared, long> _compare = new();
        private readonly List<(Compared File, StorageCandidateKind Kind, string Reason)> _downloads = new();
        private IReadOnlyList<StoragePlace> _places = Array.Empty<StoragePlace>();
        private HashSet<StoredFileId>? _roots;
        private StorageTally _tally = null!;
        private IReadOnlyList<string> _running = Array.Empty<string>();
        private IReadOnlyList<string> _lmFolders = Array.Empty<string>();
        private IReadOnlyList<string> _pinned = Array.Empty<string>();
        private bool _compareCut;
        private long _downloadsNotListed;
        private long _nested;
        private long _nextLook;
        private long _nextReport;

        public async Task<StoragePlan> MakeAsync()
        {
            _places = Places();
            _running = owner._programs.Running();
            _lmFolders = owner._programs.LmStudioFolders();
            _pinned = Pinned();
            var id = StoragePlanStore.NewId();
            using var ledger = owner._store.StartLedger(id);
            _tally = new StorageTally(request.Goal, ledger.Write);
            foreach (var place in _places)
            {
                await WalkAsync(place.Path).ConfigureAwait(false);
            }

            var models = Models();
            if (request.Goal == StorageGoal.Inspect)
            {
                var copies = await CompareAsync().ConfigureAwait(false);
                foreach (var (file, kind, reason) in _downloads.Where(d => !copies.Contains(d.File.Path)))
                {
                    _tally.Offer(new StorageCandidate(0, kind, Path.GetFileName(file.Path), new[] { file.Item }, file.Bytes, reason));
                }
            }

            _tally.Finish();
            stop.ThrowIfCancellationRequested();
            LookAtPlaces();
            var plan = Finished(id, models);
            ledger.Finish();
            owner._store.Save(plan);
            return plan;
        }

        /// <summary>The folders the user pinned as projects. One without an engine or a repository shows in no other way that its
        /// files are used where they are.</summary>
        private List<string> Pinned()
        {
            var now = owner._volumes.Current();
            return now.Projects.Select(p => now.Volumes.FirstOrDefault(v => v.Id == p.VolumeId)?.Root is { } root ? Path.Combine(root, p.RelativePath) : null).OfType<string>().ToList();
        }

        /// <summary>The folders to look at: real ones, each once, none inside another.</summary>
        private List<StoragePlace> Places()
        {
            var now = owner._volumes.Current();
            var full = request.Roots.Select(r => Path.GetFullPath(r)).Select(p => Path.GetPathRoot(p) == p ? p : p.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (full.Count == 0)
            {
                throw new ArgumentException("No folder was given.", nameof(request));
            }

            foreach (var path in full)
            {
                if (!Directory.Exists(path))
                {
                    throw new DirectoryNotFoundException($"{path} is not there.");
                }

                for (var at = path; Path.GetDirectoryName(at) is { } above; at = above)
                {
                    if (File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint) && owner._meter.IsLink(at))
                    {
                        throw new InvalidOperationException($"{at} is a link to another place. Choose the real folder.");
                    }
                }
            }

            var outer = full.Where(p => !full.Any(o => o.Length < p.Length && ChangeProposalRules.IsSameOrInside(p, o))).ToList();
            _nested = full.Count - outer.Count;
            if (outer.Count > 1)
            {
                // The same folder under two letters is one folder.
                _roots = new HashSet<StoredFileId>();
                outer = outer.Where(p => owner._meter.FolderId(p) is not { } id || _roots.Add(id)).ToList();
            }

            return outer.Select(p => now.Volumes.FirstOrDefault(v => v.Id == owner._volumes.VolumeIdOf(p)) is { } v ? new StoragePlace(p, v.Id, v.Generation) : new StoragePlace(p, null, 0)).ToList();
        }

        /// <summary>Stops the plan when a drive went away or another took its place: what was read would be of two drives.</summary>
        private void LookAtPlaces()
        {
            var now = owner._volumes.Current();
            foreach (var place in _places)
            {
                if (!Directory.Exists(place.Path) || (place.VolumeId != null && !now.Volumes.Any(v => v.Id == place.VolumeId && v.IsOnline && v.Generation == place.Generation)))
                {
                    throw new DriveNotFoundException($"The drive of {place.Path} was removed or changed while it was read. Nothing was planned.");
                }
            }
        }

        private async Task WalkAsync(string root)
        {
            var pending = new Stack<(FolderFacts Above, string? Name)>();
            pending.Push((FolderFacts.At(root, _lmFolders), null));
            while (pending.TryPop(out var next))
            {
                stop.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= _nextLook)
                {
                    LookAtPlaces();
                    _nextLook = Environment.TickCount64 + 2_000;
                }

                var at = next.Name == null ? next.Above : next.Above.Enter(next.Name);
                if (next.Name != null && _roots != null && owner._meter.FolderId(at.Path) is { } id && _roots.Contains(id))
                {
                    _nested++; // another root, looked at on its own
                    continue;
                }

                if (at is { InProject: false, Whole: null } && _pinned.Any(p => ChangeProposalRules.IsSameOrInside(at.Path, p)))
                {
                    at = at with { InProject = true };
                }

                if (at.Ollama is { } ollama)
                {
                    _ollama.TryAdd(ollama.Folder, ollama);
                }

                if (at.Checkout is { } checkout && !_checkouts.ContainsKey(checkout))
                {
                    _checkouts[checkout] = await AskAsync(checkout).ConfigureAwait(false);
                }

                _tally.Folders++;
                try
                {
                    foreach (var item in List(at.Path))
                    {
                        stop.ThrowIfCancellationRequested();
                        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) && owner._meter.IsLink(at.Join(item.Name)))
                        {
                            _tally.Link(at.Join(item.Name));
                        }
                        else if (!item.IsFolder)
                        {
                            Look(at, item);
                        }
                        else if (ExactPath.IsOnlineOnly(item.Attributes))
                        {
                            _tally.CloudFolder(at.Join(item.Name));
                        }
                        else
                        {
                            pending.Push((at, item.Name));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LookAtPlaces();
                    _tally.Problem(at.Path, ex.Message, at);
                }
            }
        }

        /// <summary>
        /// Asks once whether the work of a checkout exists elsewhere. That compares whole repositories, so it is left out where
        /// it decides nothing: when a plan only inspects, a project's files are never offered.
        /// </summary>
        private async Task<CheckoutCoverage?> AskAsync(string checkout)
        {
            if (owner._coverage == null || request.Goal == StorageGoal.Inspect)
            {
                return null;
            }

            try
            {
                return new CheckoutCoverage(checkout, await owner._coverage.CheckAsync(checkout, cancellationToken: stop).ConfigureAwait(false), StaysWithout);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LookAtPlaces();
                return null; // not known, so its files are kept
            }
        }

        /// <summary>
        /// Whether a copy is still there when the places of the plan are not: it lies in none of them, whatever path leads there.
        /// A backup is for the day the drive fails, so there it has to be on another drive too.
        /// </summary>
        private bool StaysWithout(string copy)
        {
            var places = _places.Select(p => owner._meter.FolderId(p.Path)).ToList();
            if (places.Contains(null) || owner._meter.FolderId(copy) is not { } there || (request.Goal == StorageGoal.Backup && places.Any(p => p!.Value.Volume == there.Volume)))
            {
                return false;
            }

            for (var at = copy; at != null; at = Path.GetDirectoryName(at))
            {
                if (owner._meter.FolderId(at) is not { } id || places.Contains(id))
                {
                    return false;
                }
            }

            return true;
        }

        private static IEnumerable<Listed> List(string folder) => new FileSystemEnumerable<Listed>(
            ExactPath.For(folder),
            (ref FileSystemEntry e) => new Listed(e.FileName.ToString(), e.IsDirectory, e.Attributes, e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcDateTime),
            new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false });

        private void Look(FolderFacts at, Listed item)
        {
            var path = at.Join(item.Name);
            var windows = at.IsDrive && WindowsFiles.Contains(item.Name, StringComparer.OrdinalIgnoreCase);
            StoredFile stored;
            try
            {
                stored = windows ? new StoredFile(item.Length, item.Length) : owner._meter.Measure(path, item.Attributes, item.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _tally.Problem(path, ex.Message, at);
                return;
            }

            var online = ExactPath.IsOnlineOnly(item.Attributes);
            var bytes = _tally.Count(stored, online);
            if (Environment.TickCount64 >= _nextReport)
            {
                progress?.Report(_tally.Files, 0, "files");
                _nextReport = Environment.TickCount64 + 250;
            }

            if (at.Whole is { } whole)
            {
                _tally.Place(path, stored, bytes, whole, at.Unit);
                return;
            }

            var covered = online ? OnlineOnly : windows ? WindowsFile : CopyManifests.IsPart(item.Name) ? Unfinished : at.Checkout is { } checkout ? _checkouts.GetValueOrDefault(checkout)?.Of(path, stored) : null;
            if (at.Rebuilt is { } rebuilt)
            {
                var kept = covered is { Class: not StorageClass.VerifiedElsewhere } ? covered
                    : at.Made(item.Name) ? null
                    : StorageRules.ProtectedKind(item.Name) ?? new Verdict(StorageClass.Unknown, StorageRules.NotFromTool);
                if (kept is { } own)
                {
                    _tally.PlaceKept(path, stored, bytes, own, at);
                }
                else
                {
                    _tally.Place(path, stored, bytes, rebuilt, at.Unit);
                }

                return;
            }

            var file = new Compared(path, stored, bytes, item.ModifiedUtc, at.InDownloads);
            if (covered == null && StorageRules.IsModel(item.Name) && !StorageRules.IsTraining(item.Name) && at.Ollama == null && !at.Runtime && (at.LmModels != null || !at.InLmStudio) && at.Around == null
                && _shelf.Add(new ShelfFile(path, stored, bytes, item.ModifiedUtc, at.LmModels, at.Needed || at.InModels, at.InDownloads)))
            {
                return; // judged with the rest of its model
            }

            var verdict = covered ?? Judge(at, item, file);
            var weights = at.InModels && item.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
            Place(at, file, verdict, removable: !at.Needed && !weights && verdict.Class is StorageClass.Unknown or StorageClass.Redistributable);
        }

        private Verdict Judge(FolderFacts at, Listed item, Compared file)
        {
            if (CopyManifests.IsPart(item.Name))
            {
                return Unfinished;
            }

            if (StorageRules.IsPartial(item.Name) && (at.InDownloads || at.Ollama != null || at.LmModels != null) && owner._meter.IsBeingWritten(file.Path))
            {
                return Running;
            }

            if (at.Ollama is { } ollama)
            {
                return Weights(file.Path, ollama.Judge(file.Path, file.Stored, _running.Contains("Ollama")));
            }

            if (at.LmModels is { } library)
            {
                return _shelf.Beside(library, file.Path, _running.Contains("LM Studio"));
            }

            if (at.Runtime)
            {
                return new Verdict(StorageClass.Protected, "program files that run models");
            }

            if (at.InLmStudio)
            {
                return new Verdict(StorageClass.Protected, "LM Studio's own settings, chats and databases");
            }

            if (StorageRules.ProtectedKind(item.Name) is { } kind)
            {
                return kind;
            }

            if (at.Relied is { } relied)
            {
                return relied;
            }

            if (at.InDownloads && StorageRules.IsPartial(item.Name))
            {
                return new Verdict(StorageClass.Redistributable, "downloads that did not finish");
            }

            if (at.InDownloads && StorageRules.IsInstaller(item.Name) && owner.InternetHost(file.Path) is { } host)
            {
                file.Host = host;
                return new Verdict(StorageClass.Redistributable, "installers from the internet; they can be downloaded again if they are still offered (not checked)");
            }

            return StorageRules.IsModel(item.Name) ? new Verdict(StorageClass.Protected, ModelShelf.MayBeOwn)
                : new Verdict(StorageClass.Unknown, at.InProject ? StorageRules.PartOfProject : StorageRules.NoOtherCopy);
        }

        /// <summary>A model's name suggests where it came from but proves nothing, so a backup or a move takes its weights along.</summary>
        private Verdict Weights(string path, Verdict verdict) =>
            request.Goal != StorageGoal.Inspect && verdict.Class == StorageClass.Redistributable && !StorageRules.IsPartial(Path.GetFileName(path)) ? UnprovenWeights : verdict;

        private void Place(FolderFacts? at, Compared file, Verdict verdict, bool removable)
        {
            if (at?.Around is { } around)
            {
                _tally.PlaceKept(file.Path, file.Stored, file.Bytes, verdict, around);
            }
            else
            {
                _tally.Place(file.Path, file.Stored, file.Bytes, verdict);
            }

            if (request.Goal != StorageGoal.Inspect || verdict.OnlineOnly || verdict.Class == StorageClass.System)
            {
                return;
            }

            file.Verdict = verdict;
            var partial = StorageRules.IsPartial(Path.GetFileName(file.Path));
            if (verdict.Class == StorageClass.Redistributable && (partial || file.Host != null))
            {
                if (_downloads.Count >= MaxDownloads)
                {
                    _downloadsNotListed++;
                }
                else if (file.Stored.Links == 1)
                {
                    _downloads.Add((file, partial ? StorageCandidateKind.PartialDownload : StorageCandidateKind.Download,
                        partial ? "Only if you do not want to finish it: " + verdict.Reason + "." : $"Only if you can get it again: it came from {file.Host} (not checked)."));
                }

                if (partial)
                {
                    return;
                }
            }

            if (file.Stored.Length < Math.Max(request.MinCompareBytes, 1))
            {
                return;
            }

            file.Removable = removable && file.Stored is { Links: 1, HasOwnStreams: false };
            _compare.Enqueue(file, file.Stored.Length);
            if (_compare.Count > request.MaxCompare)
            {
                _compare.Dequeue();
                _compareCut = true;
            }
        }

        /// <summary>The models, now that everything beside them was seen.</summary>
        private List<StorageModel> Models()
        {
            var models = new List<StorageModel>();
            foreach (var model in _ollama.Values.SelectMany(s => s.Describe()))
            {
                models.Add(model);
                if (model.FreesBytes > 0)
                {
                    OfferModel(model, Array.Empty<StorageCandidateItem>(), OllamaStore.Command("rm", model.Name) is { } command ? $"Remove it in Ollama itself: {command}" : "Remove it in Ollama itself.");
                }
            }

            foreach (var (model, files, verdict) in _shelf.Describe())
            {
                models.Add(model);
                foreach (var file in files)
                {
                    var own = verdict.Reason == ModelShelf.MayBeOwn && file.Library == null && file.Head?.Type != "adapter";
                    Place(null, new Compared(file.Path, file.Stored, file.Allocated, file.ModifiedUtc, file.InDownloads), Weights(file.Path, verdict), removable: own && !file.Needed);
                }

                if (model.FreesBytes > 0)
                {
                    OfferModel(model, files.Select(f => new Compared(f.Path, f.Stored, f.Allocated, f.ModifiedUtc, false).Item).ToList(), _running.Contains("LM Studio") ? "LM Studio is running. Close it and make the plan again." : null);
                }
            }

            return models.OrderByDescending(m => m.Bytes).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void OfferModel(StorageModel model, IReadOnlyList<StorageCandidateItem> items, string? blocked)
        {
            if (request.Goal == StorageGoal.Inspect)
            {
                _tally.Offer(new StorageCandidate(0, StorageCandidateKind.Model, model.Name, items, model.FreesBytes, $"Only if you can get it again: {model.Replacement} (not checked).") { Blocked = blocked });
            }
        }

        /// <summary>Compares files of the same size in full. Of each group one copy is kept, the best placed one.</summary>
        private async Task<HashSet<string>> CompareAsync()
        {
            var copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new Dictionary<string, Compared>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in _compare.UnorderedItems.Select(i => i.Element).GroupBy(f => f.Stored.Length).Where(g => g.Count() > 1 && g.Any(f => f.Removable)).SelectMany(g => g))
            {
                files.TryAdd(file.Path, file);
            }

            if (files.Count == 0)
            {
                return copies;
            }

            var result = await owner._duplicates.ScanForDuplicatesAsync(
                files.Keys,
                new DuplicateScanOptions { IncludeHiddenFiles = true, IncludeSystemFiles = true, ScanSubfolders = false },
                new Relay(progress),
                stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            LookAtPlaces();
            foreach (var group in result.Groups)
            {
                var same = group.Files.Select(f => files.GetValueOrDefault(f.Path)).OfType<Compared>()
                    .OrderBy(f => f.Removable).ThenBy(f => f.InDownloads).ThenBy(f => f.ModifiedUtc).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
                if (same.Count < 2 || !IsUnchanged(owner._meter, same[0].Item))
                {
                    continue;
                }

                var kept = same[0];
                foreach (var copy in same.Skip(1).Where(f => f.Removable && ChangeProposalRules.ProtectedSource(f.Path) == null && IsUnchanged(owner._meter, f.Item)))
                {
                    var gain = StorageRules.Reclaimable(new SpaceFacts(copy.Bytes, copy.Stored.Links == 1, VerifiedKeep: true));
                    if (gain > 0)
                    {
                        _tally.Move(copy.Verdict, ExactCopy, copy.Path, gain, verified: true);
                        _tally.Offer(new StorageCandidate(0, StorageCandidateKind.ExactCopy, Path.GetFileName(copy.Path), new[] { copy.Item }, gain, "Same content as the copy that is kept, compared in full.") { KeptCopy = kept.Path });
                        copies.Add(copy.Path);
                    }
                }
            }

            return copies;
        }

        private StoragePlan Finished(string id, List<StorageModel> models)
        {
            var totals = _tally.Totals();
            var copying = request.Goal != StorageGoal.Inspect;
            var candidates = _tally.Candidates();
            var copies = candidates.Where(c => c.KeptCopy != null).ToLookup(c => c.KeptCopy!, c => c.Items[0].Path, StringComparer.OrdinalIgnoreCase);
            return new StoragePlan(id, request.Goal, _places, DateTime.UtcNow)
            {
                Totals = totals,
                Reasons = _tally.Reasons(),
                Candidates = candidates.Select(c => Checked(c, copies)).ToList(),
                CandidatesNotListed = _tally.CandidatesNotListed + _downloadsNotListed,
                Models = models,
                ModelProgramsRunning = _running,
                OmittedFiles = _tally.OmittedFiles,
                OmittedBytes = _tally.OmittedBytes,
                OmissionLines = _tally.OmissionLines,
                IncludedFiles = copying ? _tally.IncludedFiles : 0,
                DestinationBytes = copying ? _tally.DestinationBytes : 0,
                ProblemCount = _tally.ProblemCount,
                Problems = _tally.Problems,
                Notes = Notes(totals, models).ToList(),
            };
        }

        /// <summary>Says beforehand what must not go: the copy that is kept for another candidate, and what the proposal queue
        /// would refuse (a drive without a Recycle Bin, a program's folder...).</summary>
        /// <param name="copies">The copies that may go, by the one that is kept for them.</param>
        private static StorageCandidate Checked(StorageCandidate candidate, ILookup<string, string> copies)
        {
            if (candidate.Blocked != null)
            {
                return candidate;
            }

            var paths = candidate.Items.Select(i => i.Path).ToList();
            return candidate with
            {
                Blocked = paths.SelectMany(p => copies[p]).FirstOrDefault() is { } copy ? $"It is the copy that stays when {copy} goes."
                    : paths.Select(p => ChangeProposalRules.CheckItem(ProposedChangeKind.Recycle, p, null).Problem).FirstOrDefault(p => p != null) is { } problem ? $"It cannot go to the Recycle Bin from here: {problem}."
                    : null,
            };
        }

        private IEnumerable<string> Notes(StorageTotals totals, List<StorageModel> models)
        {
            if (_tally.ProblemCount > 0)
            {
                yield return $"Places that could not be read: {_tally.ProblemCount:N0}. The plan is not complete.";
            }

            if (totals.ThinFiles > 0)
            {
                yield return $"Files that take less room than they hold (sparse or compressed): {totals.ThinFiles:N0}. Only the room they take is counted.";
            }

            if (totals.ExtraNames > 0)
            {
                yield return $"Further names (hard links) of files that are counted already: {totals.ExtraNames:N0}. Removing one of them frees nothing.";
            }

            if (totals.OnlineOnlyFiles > 0)
            {
                yield return $"Files that are only in the cloud: {totals.OnlineOnlyFiles:N0}. They were not fetched.";
            }

            if (totals.LinksNotFollowed > 0)
            {
                yield return $"Links to other places, not followed: {totals.LinksNotFollowed:N0}.";
            }

            if (_nested > 0)
            {
                yield return "Some of the chosen folders overlap. Each file is counted once.";
            }

            if (request.Goal == StorageGoal.Inspect)
            {
                if (totals.RecycleBinBytes > 0)
                {
                    yield return "What is in the Recycle Bin already is in none of the savings.";
                }

                if (_checkouts.Count > 0 && owner._coverage != null)
                {
                    yield return "Whether a project exists in another place too is only checked for a backup, a move or when you retire a place.";
                }

                yield return $"Files under {(request.MinCompareBytes >= MB ? $"{request.MinCompareBytes / MB:N0} MB" : $"{request.MinCompareBytes:N0} bytes")} were not compared for copies.";
                if (_compareCut)
                {
                    yield return $"Only the {request.MaxCompare:N0} largest files were compared for copies.";
                }

                if (_tally.CandidatesNotListed + _downloadsNotListed is > 0 and var more)
                {
                    yield return $"Smaller items that could go too: {more:N0}. They are in the numbers but not in the list.";
                }
            }

            if (request.Goal == StorageGoal.Relocate)
            {
                yield return "Moving within one drive frees nothing. The likely number comes free only after the copy on another drive was verified and the originals were removed.";
            }

            foreach (var ollama in _ollama.Values.Where(o => o.Unreadable != null))
            {
                yield return $"{ollama.Unreadable} is not a model list Ollama can use, so none of its models are offered.";
            }

            if (_running.Count > 0 && models.Count > 0)
            {
                yield return $"{string.Join(" and ", _running)} {(_running.Count == 1 ? "is" : "are")} running and may be using a model.";
            }
        }
    }

    /// <summary>Whether a file is still the one the plan saw.</summary>
    internal static bool IsUnchanged(IStorageMeter meter, StorageCandidateItem item)
    {
        try
        {
            var file = new FileInfo(ExactPath.For(item.Path));
            if (!file.Exists || ExactPath.IsOnlineOnly(file.Attributes) || file.LastWriteTimeUtc != item.ModifiedUtc)
            {
                return false;
            }

            var now = meter.Measure(item.Path, file.Attributes, file.Length);
            return now.Length == item.Length && now.Id?.ToString() == item.Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The site a file was downloaded from, by Windows' mark on it; null without one.</summary>
    private string? InternetHost(string path) =>
        forensics.ReadZoneIdentifier(path) is { ZoneId: 3 } zone && Uri.TryCreate(zone.HostUrl ?? zone.ReferrerUrl, UriKind.Absolute, out var url) && url.Host.Length > 0 ? url.Host : null;

    private readonly record struct Listed(string Name, bool IsFolder, FileAttributes Attributes, long Length, DateTime ModifiedUtc);

    /// <summary>A file that may turn out to be a copy of another.</summary>
    private sealed class Compared(string path, StoredFile stored, long bytes, DateTime modifiedUtc, bool inDownloads)
    {
        public string Path { get; } = path;

        public StoredFile Stored { get; } = stored;

        public long Bytes { get; } = bytes;

        public DateTime ModifiedUtc { get; } = modifiedUtc;

        public bool InDownloads { get; } = inDownloads;

        public Verdict Verdict { get; set; }

        public bool Removable { get; set; }

        /// <summary>Gets or sets the site it was downloaded from.</summary>
        public string? Host { get; set; }

        public StorageCandidateItem Item => new(Path, false, 1, Stored.Length, Stored.Id?.ToString(), ModifiedUtc);
    }

    private sealed class Relay(IAgentJobProgress? progress) : IProgress<DuplicateScanProgress>
    {
        public void Report(DuplicateScanProgress value) => progress?.Report(value.FilesProcessed, value.TotalFiles, "files compared");
    }
}
