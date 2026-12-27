using System.ComponentModel;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Mcp;

/// <summary>
/// Ready-made workflows (HP-09): each chains tools of this server from the question to what the user decides. A step
/// whose tool is off or not in this version is left out, and so is a prompt with no step left.
/// <see cref="AgentSwitch"/> turns each prompt off by its name.
/// </summary>
internal static class AgentPrompts
{
    private const int MostGiven = 400;

    private const string Rule =
        "Rule: these tools change none of the user's files and settings. A change is only ever a proposal; the user reviews it, approves it and can undo it in the " +
        "Winhance-FS app. Say so, wait for the answer, and never make the same change another way.";

    private const string Ids = "requestId is an id you choose for each call. When a reply has status queued, ask job_status with its jobId every few seconds.";

    /// <summary>The tools a client can call, each with the arguments it must give.</summary>
    private static readonly IReadOnlyDictionary<string, string> Tools = typeof(AgentPrompts).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Select(m => (IsAgent: typeof(IAgentTools).IsAssignableFrom(t), Method: m, m.GetCustomAttribute<McpServerToolAttribute>()?.Name)))
        .Where(t => t.Name != null && !(t.IsAgent && AgentSwitch.IsOff(t.Name)))
        .ToDictionary(t => t.Name!, t => string.Join(", ", t.Method.GetParameters().Where(p => !p.HasDefaultValue && p.GetCustomAttribute<DescriptionAttribute>() != null).Select(p => p.Name)), StringComparer.Ordinal);

    private static readonly IReadOnlyList<(string Name, MethodInfo Method)> All = typeof(AgentPrompts).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Select(m => (m.GetCustomAttribute<McpServerPromptAttribute>()?.Name, Method: m)).Where(p => p.Name != null && !AgentSwitch.IsOff(p.Name) && HasSteps(p.Method))
        .Select(p => (p.Name!, p.Method)).ToList();

    /// <summary>Gets the prompts a client can ask for.</summary>
    public static IReadOnlyList<string> On => All.Select(p => p.Name).ToList();

    public static IMcpServerBuilder WithAgentPrompts(this IMcpServerBuilder builder)
    {
        foreach (var (_, method) in All)
        {
            builder.Services.AddSingleton(services => McpServerPrompt.Create(method, target: null, new McpServerPromptCreateOptions { Services = services }));
        }

        return builder;
    }

    [McpServerPrompt(Name = "start_work", Title = "Start work on a project")]
    [Description("Before the first change in a pinned project: where it is now, who works on what, and which checks still hold.")]
    private static string StartWork([Description("The project's name or projectId. Empty: ask the user.")] string? project = null) => Text(
        $"Start work on {Named(project, "the project the user names")}. Do this before you read or change a file of it.",
        new("volume_list", "scope all. Find the project and its projectId. If it is not there, ask the user to pin it in Winhance-FS > File Manager > Projects > Drive library, and stop."),
        new("project_brief", "detail summary. Work only in the path it returns, never in one you remember. If it gives none, tell the user what it says is in the way, and stop."),
        new("work_board", "See what is open, who has it and which files are taken. Do not touch files another agent has: ask for them in HermesProof, or ask the user. Where hermesProof is true, claim your task and lock its files there before you edit; this server gives no locks."),
        new("evidence_lookup", "For each check you will need (knownChecks in its reply names them). reuse: do not run it again. join: follow the running one. rerun_affected: run it when your change is ready."),
        new(null, "Tell the user in a few lines: the folder and branch, what others work on, which results still hold, and what you do first."));

    [McpServerPrompt(Name = "before_running_checks", Title = "Before running a build or test")]
    [Description("Find out whether a build, test or scan has to run at all, and whether its tools are the right ones.")]
    private static string BeforeRunningChecks(
        [Description("The project's name or projectId. Empty: ask the user.")] string? project = null,
        [Description("The check, for example test or build. Empty: the ones you are about to run.")] string? check = null) => Text(
        $"Before you run {Named(check, "a build, test or scan")} of {Named(project, "the project")}, find out whether it has to run.",
        new("volume_list", "scope all. Find the project's projectId."),
        new("project_brief", "detail summary. No path: the project's drive is away or not certain, so nothing may run."),
        new("evidence_lookup", "checkId as in knownChecks of its reply. reuse: give the user that result and stop. join: follow the jobId instead of starting a second run."),
        new("toolchain_check", "Only when it has to run. conflicts and missing say which tool is not the one the project asks for: tell the user before the run, not after it failed."),
        new(null, "Run it once, in the path the project has now. If it fails, look at the failure; do not run it again unchanged."));

    [McpServerPrompt(Name = "file_will_not_save", Title = "A file cannot be saved, moved or opened")]
    [Description("Find out why one file or folder cannot be read, written, renamed or moved, and take the least disruptive way out.")]
    private static string FileWillNotSave([Description("The full path of the file or folder. Empty: ask the user.")] string? path = null) => Text(
        $"Find out why {Named(path, "the file the user names")} cannot be used. Do not retry, delete it, change its rights or end a program first.",
        new("volume_list", "scope connected. Write the path as targetRef: the volumeId of its drive, a colon, and the rest with forward slashes."),
        new("access_diagnose", "operation is what failed: read, write, rename or move. cause says why and nextStep what to do first."),
        new("propose_repair", "Only when the diagnosis gave a planId, with the planOperation beside it. The user decides on the Repairs page."),
        new(null, "Tell the user the cause in one sentence and the next step. When a program holds the file, name it and ask the user to save and close it there."));

    [McpServerPrompt(Name = "move_project_to_another_drive", Title = "Move a project to another drive")]
    [Description("Move a pinned project safely: what is only here, what must come along, a checked copy, and the settings that still name the old folder.")]
    private static string MoveProject(
        [Description("The project's name or projectId. Empty: ask the user.")] string? project = null,
        [Description("The drive or folder it goes to. Empty: ask the user.")] string? destination = null) => Text(
        $"Move {Named(project, "the project the user names")} to {Named(destination, "the drive the user names")}. The original stays until the user has checked the copy.",
        new("volume_list", "scope connected. Both drives must have match unique; health says whether they may be used. With watch or stop, tell the user first."),
        new("project_inventory", "rootRef is the projectId. unprotected lists work that is only in this copy: the user should commit or push it before anything moves."),
        new("storage_plan", "goal relocate, with copyTo the new folder as volumeId:folder. Tell the user what comes along, what is left out and why."),
        new("propose_repair", "operation copy_verified with the planId of that plan. The user starts the copy; every file is compared afterwards."),
        new(null, "When the copy is done and checked, ask the user to pin the new folder in Winhance-FS > File Manager > Projects > Drive library, and to open and build the project there."),
        new("propose_recycle", "The old folder, only after the user said that the project works at the new place. On a drive without a Recycle Bin the user gives the folder another name instead."),
        new("path_audit", "For the newly pinned project, once the old folder is gone: before that nothing shows that it moved. It finds the editors, shortcuts, settings and backups that still name the old folder."),
        new("propose_repair", "operation patch_refs with the planId of the audit, if there is one. List what the user has to change by hand."),
        new(null, "Tell the user where the project is now, what was changed, and that the old folder can be brought back until the Recycle Bin is emptied."));

    [McpServerPrompt(Name = "free_space_safely", Title = "Free space without losing anything")]
    [Description("Find out what takes the space on a drive or folder and propose only what can go without loss.")]
    private static string FreeSpaceSafely([Description("The drive or folder, for example D:\\ or D:\\Projects. Empty: ask the user.")] string? place = null) => Text(
        $"Find room on {Named(place, "the drive or folder the user names")} without losing anything.",
        new("volume_list", "scope connected. Take the rootRef of the drive; for a folder put its path behind it, with forward slashes."),
        new("storage_plan", "goal inspect. Only verifiedBytes is certain to be safe. conditionalBytes depends on the reason it names. Never offer what is protected."),
        new("find_duplicates", "When the plan names copies the user wants to see one by one."),
        new("propose_recycle", "Only for what the user agreed to by name, with the reason in a sentence. It proposes the Recycle Bin, never a deletion for good."),
        new("proposal_status", "Learn what the user decided. The room is only free once the Recycle Bin is emptied, which is up to the user."),
        new(null, "Tell the user how much can go for certain, what would have to be true for the rest, and what must stay."));

    [McpServerPrompt(Name = "check_a_game_build", Title = "Check a game build")]
    [Description("Judge a game from its own test results, replays and the user's feedback before more work goes into it.")]
    private static string CheckAGameBuild([Description("The project's name or projectId. Empty: ask the user.")] string? project = null) => Text(
        $"Check how {Named(project, "the game the user names")} stands before you work on it further.",
        new("volume_list", "scope all. Find the project's projectId."),
        new("project_brief", "detail summary. Work only in the path it returns."),
        new("toolchain_check", "Which editor the project needs, and whether each export can start. Never start an export whose state is stop or unknown."),
        new("gate_summary", "hold_art: fix controls, camera, collision and the core loop before anything about looks. reopen_affected: only the parts it names. provisional_continue is not an approval."),
        new("evidence_lookup", "For each gate that is stale or missing: whether its test has to run again."),
        new(null, "Run only the tests that are needed, in the engine itself, then ask for the summary once more. Feedback stays pending until the user decides in the app."),
        new(null, "Tell the user which gates pass, which do not and what that rests on. Never call it finished on your own word."));

    [McpServerPrompt(Name = "hand_over_to_another_pc", Title = "Hand a project over to another PC")]
    [Description("Get a pinned project ready to go on with on another PC: nothing left only here, and a packet without secrets.")]
    private static string HandOver([Description("The project's name or projectId. Empty: ask the user.")] string? project = null) => Text(
        $"Get {Named(project, "the project the user names")} ready to go on with on another PC.",
        new("volume_list", "scope all. Find the project's projectId."),
        new("project_brief", "detail summary. No path: say what is in the way, and stop."),
        new("project_inventory", "rootRef is the projectId. unprotected lists work that is only on this PC. The user commits and pushes it; you do not without being asked."),
        new("work_board", "Tasks and files that are still taken here have to be finished or given back first."),
        new("evidence_lookup", "For the checks the other PC will ask about. What does not hold any more is written down as open."),
        new("agent_handoff", "Read the packet with the user: what is done, what is open, what blocks a release. It names no folders, people or keys of this PC."),
        new(null, "Nothing is sent. The user exports the packet in Winhance-FS > File Manager > Projects > Evidence and jobs and takes it along."));

    /// <summary>What the prompt is told, always in quotes and on one line: a name can hold anything, and it stands in the
    /// middle of what the assistant is asked to do.</summary>
    private static string Named(string? given, string otherwise)
    {
        var text = OutsideText.Line(given ?? string.Empty).Trim().Replace('"', '\'');
        return text.Length == 0 ? otherwise : $"\"{(text.Length > MostGiven ? text[..MostGiven] + "..." : text)}\"";
    }

    private static string Text(string goal, params Step[] steps)
    {
        var here = steps.Where(s => s.Tool == null || Tools.ContainsKey(s.Tool)).ToList();
        var lines = here.Select((s, i) => $"{i + 1}. " + (s.Tool == null ? s.What : $"Call `{s.Tool}`{(Tools[s.Tool].Length > 0 ? $" ({Tools[s.Tool]})" : string.Empty)}: {s.What}"));
        return string.Join("\n", new[] { goal, string.Empty }.Concat(lines).Append(string.Empty).Append(Tools.ContainsKey("job_status") ? Ids : string.Empty).Append(Rule));
    }

    /// <summary>Whether a prompt still calls a tool of this server.</summary>
    private static bool HasSteps(MethodInfo prompt) => ((string)prompt.Invoke(null, new object?[prompt.GetParameters().Length])!).Contains("Call `", StringComparison.Ordinal);

    /// <param name="Tool">Null for something the assistant does without a tool.</param>
    private sealed record Step(string? Tool, string What);
}
