using System.Linq;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// The name an assistant gives itself, in one form wherever it is kept or compared: a plan made for a client is that
/// client's again when it comes back, and nobody passes for another by a space or a control character.
/// </summary>
public static class ClientName
{
    /// <summary>Most characters kept of a name.</summary>
    public const int MaxLength = 100;

    /// <summary>What to call a client; null when it gives no name.</summary>
    /// <param name="title">Its name for people. Many clients give one beside their name for programs.</param>
    public static string? Of(string? title, string? name) => Clean(title) ?? Clean(name);

    /// <summary>The name without control characters, spaces around it and what is past <see cref="MaxLength"/>; null when nothing is left.</summary>
    public static string? Clean(string? name)
    {
        var text = name == null ? string.Empty : new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length > MaxLength)
        {
            // Never half of a character that takes two, and no space at the new end: cleaned again it stays the same.
            text = text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }
}
