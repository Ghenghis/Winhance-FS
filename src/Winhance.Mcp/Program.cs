using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Mcp;

var Version = (System.Reflection.Assembly.GetExecutingAssembly()
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0] ?? "1.6.0";

if (args.Any(a => a is "--version" or "-v"))
{
    Console.WriteLine($"Winhance-FS MCP Server {Version}");
    return 0;
}

if (BackupGuardCommand.Run(args) is { } answer)
{
    return answer; // Agent contract WF-38: the preflight a user put before a backup command.
}

if (args.Any(a => a is "--help" or "-h" or "/?" or "--config") || !Console.IsInputRedirected)
{
    // Started by hand (double-click or a terminal): explain how to connect instead of waiting on stdin.
    var exe = Environment.ProcessPath ?? "Winhance-FS-MCP.exe";
    var config = JsonSerializer.Serialize(
        new { mcpServers = new Dictionary<string, object> { ["winhance-fs"] = new { command = exe, args = Array.Empty<string>() } } },
        new JsonSerializerOptions { WriteIndented = true });
    Console.WriteLine($"""
        Winhance-FS MCP Server {Version}

        A read-only Model Context Protocol server that lets AI assistants (Claude Desktop, Claude Code, VS Code,
        Windsurf, Cursor...) search your drives instantly and inspect files with Winhance-FS's tools. It never
        changes, moves or deletes your files. An assistant can only PROPOSE moves, renames and deletes to the
        Recycle Bin: you approve or reject them in the Winhance-FS app, which can undo what it ran.

        Tools: search_files, search_file_contents, recent_changes, largest_files, folder_sizes,
               file_kinds, largest_of_kind, photos_by_year,
               search_index_status, build_search_index, find_duplicates, hidden_streams, check_file_contents,
               previous_versions, recycle_bin, deleted_files, memory_status,
               propose_moves, propose_renames, propose_recycle, proposal_status,
               {string.Join(", ", AgentToolCatalog.On.Select(t => t.Split('@')[0]))}

        Prompts (ready-made workflows): {string.Join(", ", AgentPrompts.On)}

        Add it to your client's MCP configuration (for Claude Desktop: Settings > Developer > Edit Config):

        {config}

        Claude Code:  claude mcp add winhance-fs -- "{exe}"

        Searching uses the index built in Winhance-FS (File Manager > Search > Build Index), saved in
        {NexusIndexerService.DefaultIndexPath()}
        """);
    return 0;
}

NoErrorBoxes.Set();
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = Microsoft.Extensions.Logging.LogLevel.Trace);
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);

builder.Services.AddSingleton<ILogService, StderrLog>();
builder.Services.AddSingleton<INexusIndexerService>(sp => new NexusIndexerService(sp.GetService<ILogService>()));
builder.Services.AddSingleton<IDuplicateFinderService>(sp => new DuplicateFinderService(sp.GetRequiredService<ILogService>()));
builder.Services.AddSingleton<IForensicsService>(sp => new ForensicsService(sp.GetService<ILogService>()));
builder.Services.AddSingleton<IDeletedFileService>(sp => new DeletedFileService(sp.GetService<ILogService>()));
builder.Services.AddSingleton<IContentSearchService>(sp => new ContentSearchService(sp.GetService<ILogService>()));
builder.Services.AddSingleton<SearchIndexHolder>();
// Drive catalogs (plan Z7): searched, never built here (the app catalogues drives when they are plugged in).
builder.Services.AddSingleton<IDriveCatalogService>(sp => new DriveCatalogService(new DriveCatalogStore(sp.GetService<ILogService>()), new SystemRemovableVolumeSource(), sp.GetService<INexusIndexerService>(), sp.GetService<ILogService>()));
builder.Services.AddSingleton<IMemoryCleanerService, MemoryCleanerService>();
// Plan D8: the proposal queue (WINHANCE_FS_PROPOSALS, else %LOCALAPPDATA%\Winhance\proposals). Only proposals are written.
// The agent contract (drives by identity, projects, evidence...): WINHANCE_FS_AGENT_OFF turns tools off by name, or all.
builder.Services.AddAgentContract(inApp: false);
builder.Services.AddSingleton<IChangeProposalQueue>(sp => new ChangeProposalQueue(guard: AgentSwitch.IsOff("drive_guard") ? null : sp.GetRequiredService<IVolumeIdentityService>()));

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new Implementation { Name = "winhance-fs", Title = "Winhance-FS", Version = Version };
        o.ServerInstructions =
            "Winhance-FS tools for the user's Windows PC. No tool changes, moves or deletes the user's files. All tools are " +
            "read-only except build_search_index, which rewrites the search index file shared with the Winhance-FS app, and the " +
            "propose_ tools, which only add a proposal to the queue the app reads. Plans, jobs and receipts are kept in " +
            "Winhance-FS's own data folder. " +
            "Results can include file names, paths, hashes, original paths of deleted items and download source URLs " +
            "(from Zone.Identifier markers). " +
            "Use search_files to find files or folders by name on whole drives in milliseconds (it uses the index built by the " +
            "Winhance-FS app). search_file_contents finds files by the words inside them (documents, PDFs, code, and pictures or scans read " +
            "with on-device OCR) in the folders the user indexed in the app. recent_changes lists files created, changed, renamed, moved or deleted recently on live drives. " +
            "Use largest_files to see what uses disk space. file_kinds shows what kinds of file (documents, pictures, video...) " +
            "take the space on a drive or folder, largest_of_kind lists the largest files of one kind, and photos_by_year answers " +
            "'where are my photos from 2019' (by modified time). search_files with catalogFile searches an exported catalog " +
            "file (.wfscatalog) read-only. find_duplicates compares content (SHA-256). " +
            "hidden_streams, check_file_contents, previous_versions, recycle_bin and deleted_files are forensic checks: hidden NTFS data and " +
            "download markers, disguised or encrypted (ransomware-like) files, Windows snapshot copies, the Recycle Bin, and " +
            "deleted files still in a drive's file table. " +
            "memory_status shows how memory is used, the programs using the most, hung or suspended programs, stuck services and " +
            "what the Memory Cleaner in Winhance-FS suggests cleaning (it changes nothing; the user cleans in the app). " +
            "To move, rename or delete files to the Recycle Bin, use propose_moves, propose_renames or propose_recycle: they " +
            "change nothing, they write a proposal the user approves or rejects in the Winhance-FS app (only the items the user " +
            "ticks run, with undo); proposal_status reports the outcome. Proposals expire after 24 hours. " +
            "volume_list names every drive by identity, connected or not, and the projects the user pinned on them; a drive letter " +
            "can be another drive after a swap, so call project_brief for a pinned project before working in its folder and use " +
            "only the path it returns. usb_diagnose explains why an external drive is slow. " +
            "The tools for developers below take a requestId you choose and return a small reply with status, warnings and data. Long " +
            "ones answer with a jobId: poll job_status, and job_unsubscribe when you no longer need it (others may). " +
            "Before running a build, test or scan again, ask evidence_lookup whether its last result still holds. " +
            "access_diagnose says why a file operation fails and who holds the file: use it before trying anything else. " +
            "project_inventory finds projects, their copies and work that exists only once; path_audit finds what a moved project " +
            "left behind; storage_plan says what takes the space, what is protected and what may go; toolchain_check says which " +
            "tools and editors a project really gets; gate_summary reads a game's test results, replays and pending feedback, and " +
            "never counts silence as approval. agent_handoff gives a redacted packet for another PC. " +
            "work_board shows what every coding agent does in all pinned projects, who has locked what and what is stuck: look there before you " +
            "start; claim and lock in HermesProof itself. " +
            "propose_repair puts a plan one of them made (planId) before the user, who reviews every step, runs it and can undo it in " +
            "the app; no tool approves or runs anything. " +
            "The prompts of this server are ready-made workflows that chain these tools for one purpose. " +
            "Paths are Windows paths such as C:\\Users\\Name\\Documents.";
    })
    .WithStdioServerTransport()
    .WithTools<SearchTools>()
    .WithTools<CatalogTools>()
    .WithTools<InspectionTools>()
    .WithTools<ContentTools>()
    .WithTools<SystemTools>()
    .WithTools<ProposalTools>()
    .WithAgentTools()
    .WithAgentPrompts();

await builder.Build().RunAsync();
return 0;
