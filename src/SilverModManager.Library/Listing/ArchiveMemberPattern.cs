using System.Text;
using System.Text.RegularExpressions;

namespace SilverModManager.Library.Listing;

/// <summary>
/// The path pattern <c>library members</c> takes. It is compared with the path of a member inside its archive, ignoring
/// case and treating <c>\</c> and <c>/</c> alike. <c>*</c> matches any run of characters (including separators) and
/// <c>?</c> one character other than a separator; everything else is literal.
/// </summary>
/// <remarks>
/// The pattern may start anywhere in the path as long as it starts at a folder boundary, so <c>fomod/ModuleConfig.xml</c>
/// finds <c>Data/fomod/ModuleConfig.xml</c> but not <c>Data/notfomod/ModuleConfig.xml</c>. That also makes a leading
/// <c>*/</c> optional: <c>*/fomod/ModuleConfig.xml</c> finds the member at the top of the archive too. The expression is
/// non-backtracking, so a pattern with many <c>*</c> takes time in proportion to the path, never exponential time.
/// </remarks>
internal sealed class ArchiveMemberPattern
{
    private readonly Regex _regex;

    private ArchiveMemberPattern(Regex regex) => _regex = regex;

    /// <summary>Compiles <paramref name="pattern"/>.</summary>
    /// <exception cref="ArchiveMemberException">The pattern is empty or ends in a separator, so it names no file.</exception>
    public static ArchiveMemberPattern Parse(string? pattern)
    {
        var normalized = Normalize(pattern ?? string.Empty).TrimStart('/');
        // The expression below already allows any folders in front, so one leading wildcard folder adds nothing. Only
        // one is dropped: `*/*/x` still asks for at least two folders above x.
        if (normalized.StartsWith("**/", StringComparison.Ordinal)) normalized = normalized[3..];
        else if (normalized.StartsWith("*/", StringComparison.Ordinal)) normalized = normalized[2..];

        if (normalized.Length == 0 || normalized.EndsWith('/'))
            throw new ArchiveMemberException($"The pattern '{pattern}' names no file. End it with a file name or a glob such as fomod/*.xml.");

        var expression = new StringBuilder("^(?:.*/)?");
        foreach (var character in normalized)
        {
            expression.Append(character switch
            {
                '*' => ".*",
                '?' => "[^/]",
                _ => Regex.Escape(character.ToString()),
            });
        }
        expression.Append('$');

        return new ArchiveMemberPattern(new Regex(expression.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking));
    }

    /// <summary>Whether the member path (as the library stores it, with <c>/</c>) matches.</summary>
    public bool IsMatch(string memberPath) => _regex.IsMatch(Normalize(memberPath));

    /// <summary>The path with <c>/</c> for every separator, the form members are compared in.</summary>
    public static string Normalize(string path) => path.Replace('\\', '/');
}
