using System.Text;

namespace Winhance.Infrastructure.Common;

/// <summary>Builds PowerShell single-quoted string literals from untrusted text (file and folder names).</summary>
public static class PowerShellQuoting
{
    /// <summary>
    /// Returns <paramref name="value"/> as a single-quoted PowerShell literal, e.g. <c>'C:\it''s here'</c>.
    /// PowerShell treats the typographic quotes ‘ ’ ‚ ‛ (U+2018–U+201B) as single quotes too, so every one of
    /// them is doubled, not only the ASCII apostrophe; otherwise a name such as <c>x’; Start-Process calc; #</c>
    /// could end the literal and run a command.
    /// </summary>
    public static string Literal(string? value)
    {
        var text = value ?? string.Empty;
        var sb = new StringBuilder(text.Length + 2);
        sb.Append('\'');
        foreach (var c in text)
        {
            sb.Append(c);
            if (IsSingleQuote(c))
            {
                sb.Append(c);
            }
        }

        sb.Append('\'');
        return sb.ToString();
    }

    /// <summary>True for every character PowerShell accepts as a single-quote delimiter.</summary>
    public static bool IsSingleQuote(char c) => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';
}
