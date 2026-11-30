using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// Searches the user pinned (from quick search) so they show in the File Browser's Quick Access. Kept per user;
/// a search is identified by its query text (compared case-insensitively, ignoring surrounding spaces).
/// </summary>
public interface ISavedSearchStore
{
    /// <summary>Raised after the list changed (an add or a remove).</summary>
    event EventHandler? Changed;

    /// <summary>Gets the saved searches, oldest first.</summary>
    IReadOnlyList<SavedSearch> All { get; }

    /// <summary>Whether <paramref name="query"/> is saved.</summary>
    bool Contains(string query);

    /// <summary>Saves a query (its name defaults to the query). Returns false when it is empty or the list is full.</summary>
    bool Add(string query, string? name = null);

    /// <summary>Removes a saved query. Returns false when it was not saved.</summary>
    bool Remove(string query);
}

/// <summary>A pinned search: what Quick Access shows, and the query it runs.</summary>
public sealed record SavedSearch(string Name, string Query);
