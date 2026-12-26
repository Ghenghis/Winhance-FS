using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>A compiler or build tool that is running.</summary>
internal sealed record BuildProcess(int Id, string Name, TimeSpan Cpu, DateTime StartedUtc);

/// <summary>
/// Tells a build from the compilers and build tools that use the processor now (see <see cref="IBuildActivity"/>). Tools
/// that stay in memory between builds do not count while they do nothing. Processes are only looked at.
/// </summary>
public sealed class BuildActivity : IBuildActivity
{
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "msbuild", "vbcscompiler", "csc", "cl", "link", "lib", "ninja", "cmake", "make", "clang", "clang-cl", "gcc", "g++", "lld-link", "cc1plus",
        "cargo", "rustc", "il2cpp", "bee_backend", "netcorerun", "UnityShaderCompiler", "UnrealBuildTool", "ShaderCompileWorker", "javac", "kotlinc", "aapt2",
    };

    private readonly Func<IReadOnlyList<BuildProcess>> _read;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private Dictionary<(int, DateTime), TimeSpan>? _before;
    private DateTime _at;
    private bool _building;

    public BuildActivity()
        : this(ReadProcesses, () => DateTime.UtcNow)
    {
    }

    internal BuildActivity(Func<IReadOnlyList<BuildProcess>> read, Func<DateTime> clock)
    {
        _read = read;
        _clock = clock;
    }

    /// <inheritdoc/>
    public bool IsBuilding()
    {
        lock (_lock)
        {
            var now = _clock();
            var passed = now - _at;
            if (_before != null && passed < Between)
            {
                return _building;
            }

            var seen = _read().Where(p => Names.Contains(p.Name)).ToList();
            var used = TimeSpan.Zero;
            foreach (var process in seen)
            {
                // Of a process seen for the first time only what it used since the last look counts, as far as that is known.
                var before = _before == null ? process.Cpu
                    : _before.TryGetValue((process.Id, process.StartedUtc), out var cpu) ? cpu
                    : process.StartedUtc >= _at ? TimeSpan.Zero : process.Cpu;
                used += process.Cpu - before;
            }

            _building = _before != null && used >= passed * 0.1;
            _before = seen.ToDictionary(p => (p.Id, p.StartedUtc), p => p.Cpu);
            _at = now;
            return _building;
        }
    }

    private static List<BuildProcess> ReadProcesses()
    {
        var found = new List<BuildProcess>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (Names.Contains(process.ProcessName))
                    {
                        found.Add(new BuildProcess(process.Id, process.ProcessName, process.TotalProcessorTime, process.StartTime.ToUniversalTime()));
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // It ended meanwhile, or belongs to another user.
                }
            }
        }

        return found;
    }
}
