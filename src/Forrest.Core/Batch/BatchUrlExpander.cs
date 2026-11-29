using System.Globalization;
using System.Text.RegularExpressions;

namespace Forrest.Core.Batch;

public enum BatchPatternMode
{
    Numeric,
    Alphabetic
}

public sealed record BatchExpansionRule
{
    public BatchPatternMode Mode { get; init; } = BatchPatternMode.Numeric;
    public int FromNumber { get; init; } = 1;
    public int ToNumber { get; init; } = 10;
    public int Step { get; init; } = 1;
    public int ZeroPadWidth { get; init; }
    public char FromChar { get; init; } = 'a';
    public char ToChar { get; init; } = 'z';
    public int MaxResults { get; init; } = 10_000;
}

/// <summary>
/// Expands IDM-style wildcard (*) and inline bracket range ([001-020], [a-f]) batch URL templates.
/// </summary>
public static partial class BatchUrlExpander
{
    public const int DefaultMaxResults = 10_000;

    [GeneratedRegex(@"\[(?<from>\d+)-(?<to>\d+)(?::(?<step>\d+))?\]|\[(?<cfrom>[a-zA-Z])-(?<cto>[a-zA-Z])\]", RegexOptions.CultureInvariant)]
    private static partial Regex InlineRangeRegex();

    public static IReadOnlyList<string> ExpandInlineRanges(string templateUrl, int maxResults = DefaultMaxResults)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateUrl);
        if (maxResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "MaxResults must be positive.");
        }

        Match match = InlineRangeRegex().Match(templateUrl);
        if (!match.Success)
        {
            throw new ArgumentException("Template URL does not contain a valid inline range (e.g. [001-020] or [a-f]).", nameof(templateUrl));
        }

        List<string> tokens;
        if (match.Groups["from"].Success)
        {
            string fromStr = match.Groups["from"].Value;
            string toStr = match.Groups["to"].Value;
            string stepStr = match.Groups["step"].Value;

            int from = int.Parse(fromStr, CultureInfo.InvariantCulture);
            int to = int.Parse(toStr, CultureInfo.InvariantCulture);
            int step = string.IsNullOrEmpty(stepStr) ? 1 : int.Parse(stepStr, CultureInfo.InvariantCulture);

            int padWidth = (fromStr.Length > 1 && fromStr[0] == '0') || (toStr.Length > 1 && toStr[0] == '0')
                ? Math.Max(fromStr.Length, toStr.Length)
                : 0;

            tokens = GenerateNumericTokens(from, to, step, padWidth, maxResults);
        }
        else
        {
            char fromChar = match.Groups["cfrom"].Value[0];
            char toChar = match.Groups["cto"].Value[0];
            tokens = GenerateAlphabeticTokens(fromChar, toChar, maxResults);
        }

        var results = new List<string>(tokens.Count);
        string prefix = templateUrl[..match.Index];
        string suffix = templateUrl[(match.Index + match.Length)..];

        foreach (string token in tokens)
        {
            string candidate = prefix + token + suffix;
            if (InlineRangeRegex().IsMatch(candidate))
            {
                IReadOnlyList<string> nested = ExpandInlineRanges(candidate, maxResults - results.Count);
                if (results.Count + nested.Count > maxResults)
                {
                    throw new InvalidOperationException($"Batch expansion exceeds safety limit of {maxResults} URLs.");
                }
                results.AddRange(nested);
            }
            else
            {
                if (results.Count + 1 > maxResults)
                {
                    throw new InvalidOperationException($"Batch expansion exceeds safety limit of {maxResults} URLs.");
                }
                results.Add(candidate);
            }
        }

        return results;
    }

    public static IReadOnlyList<string> ExpandPattern(string templateUrl, BatchExpansionRule rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateUrl);
        ArgumentNullException.ThrowIfNull(rule);

        if (rule.MaxResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "MaxResults must be positive.");
        }

        if (!templateUrl.Contains('*', StringComparison.Ordinal))
        {
            throw new ArgumentException("Wildcard template URL must contain '*'.", nameof(templateUrl));
        }

        List<string> tokens = rule.Mode switch
        {
            BatchPatternMode.Numeric => GenerateNumericTokens(rule.FromNumber, rule.ToNumber, rule.Step, rule.ZeroPadWidth, rule.MaxResults),
            BatchPatternMode.Alphabetic => GenerateAlphabeticTokens(rule.FromChar, rule.ToChar, rule.MaxResults),
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.Mode, "Unsupported batch mode.")
        };

        var results = new List<string>(tokens.Count);
        foreach (string token in tokens)
        {
            results.Add(templateUrl.Replace("*", token, StringComparison.Ordinal));
        }

        return results;
    }

    private static List<string> GenerateNumericTokens(int from, int to, int step, int zeroPadWidth, int maxResults)
    {
        if (step <= 0)
        {
            throw new ArgumentException("Step must be greater than zero.", nameof(step));
        }

        if (from > to)
        {
            throw new ArgumentException($"Invalid numeric bounds: {from} > {to}.");
        }

        if (from < 0)
        {
            throw new ArgumentException("Negative numbers are not supported in batch expansion.", nameof(from));
        }

        long count = ((long)to - from) / step + 1;
        if (count > maxResults)
        {
            throw new InvalidOperationException($"Batch expansion of {count} URLs exceeds safety limit of {maxResults}.");
        }

        var list = new List<string>((int)count);
        for (long v = from; v <= to; v += step)
        {
            string formatted = zeroPadWidth > 0
                ? v.ToString($"D{zeroPadWidth}", CultureInfo.InvariantCulture)
                : v.ToString(CultureInfo.InvariantCulture);
            list.Add(formatted);
        }

        return list;
    }

    private static List<string> GenerateAlphabeticTokens(char fromChar, char toChar, int maxResults)
    {
        bool fromLower = char.IsAsciiLetterLower(fromChar);
        bool toLower = char.IsAsciiLetterLower(toChar);
        bool fromUpper = char.IsAsciiLetterUpper(fromChar);
        bool toUpper = char.IsAsciiLetterUpper(toChar);

        if (!((fromLower && toLower) || (fromUpper && toUpper)))
        {
            throw new ArgumentException("Alphabetic bounds must both be lowercase or both be uppercase ASCII letters.");
        }

        if (fromChar > toChar)
        {
            throw new ArgumentException($"Invalid alphabetic bounds: '{fromChar}' > '{toChar}'.");
        }

        int count = toChar - fromChar + 1;
        if (count > maxResults)
        {
            throw new InvalidOperationException($"Batch expansion of {count} URLs exceeds safety limit of {maxResults}.");
        }

        var list = new List<string>(count);
        for (char c = fromChar; c <= toChar; c++)
        {
            list.Add(c.ToString());
        }

        return list;
    }
}
