namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>Whether a process may be ended or a service stopped (plan G2). Unknown is never shown as safe.</summary>
public enum SafetyVerdict
{
    /// <summary>Not in the knowledge base: nothing is claimed.</summary>
    Unknown,

    /// <summary>Nothing is lost; it starts again when needed.</summary>
    Safe,

    /// <summary>Open work or a feature is lost until it starts again.</summary>
    Caution,

    /// <summary>Windows, sign-in, the network or its protection needs it.</summary>
    Never,
}

/// <summary>Where an answer came from.</summary>
public enum KnowledgeSource
{
    /// <summary>The knowledge base shipped with the app (or a newer one placed beside it).</summary>
    KnowledgeBase,

    /// <summary>Only the description Windows or the program file gives; no verdict.</summary>
    Description,

    /// <summary>Nothing known.</summary>
    None,
}

/// <summary>What a process or service is, who makes it, whether ending it is safe, what breaks and how to undo it.</summary>
public sealed record KnowledgeEntry(
    string Name,
    string WhatItIs,
    string? Publisher,
    SafetyVerdict Verdict,
    string Effect,
    string Undo,
    KnowledgeSource Source);

/// <summary>
/// Plan G2: a knowledge base of common processes and Windows services, shipped with the app and updatable by placing a
/// newer file in the app's data folder. Read only; no network.
/// </summary>
public interface IProgramKnowledgeService
{
    /// <summary>Gets the number of processes the knowledge base describes.</summary>
    int ProcessCount { get; }

    /// <summary>Gets the number of services the knowledge base describes.</summary>
    int ServiceCount { get; }

    /// <summary>Gets the versions of the process and service files in use.</summary>
    (int Processes, int Services) Versions { get; }

    /// <summary>Describes a process by its file name, with the program file's own description and company as fallback.</summary>
    KnowledgeEntry DescribeProcess(string name, string? fileDescription = null, string? company = null);

    /// <summary>Describes a service by its name (per-user services with or without their suffix).</summary>
    KnowledgeEntry DescribeService(string name, string? displayName = null, string? description = null);
}
