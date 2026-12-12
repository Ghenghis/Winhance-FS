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

    /// <summary>
    /// Turns the alert of a saved search on or off (plan D13): with it on, a new file that matches the query raises a
    /// notice. Returns false when the query is not saved or the change could not be written.
    /// </summary>
    bool SetAlert(string query, bool alert);
}

/// <summary>A pinned search: what Quick Access shows, and the query it runs.</summary>
public sealed record SavedSearch(string Name, string Query)
{
    /// <summary>Gets a value indicating whether a new file that matches the query raises a notice (off unless the
    /// user turns it on).</summary>
    public bool Alert { get; init; }
}
