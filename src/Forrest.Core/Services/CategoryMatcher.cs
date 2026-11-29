using Forrest.Core.Models;

namespace Forrest.Core.Services;

/// <summary>
/// Matches filenames to IDM-style download categories by extension, falling back to General.
/// </summary>
public static class CategoryMatcher
{
    public static Category Match(string fileName, IEnumerable<Category> categories)
    {
        ArgumentNullException.ThrowIfNull(categories);

        List<Category> ordered = categories
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToList();

        if (ordered.Count == 0)
        {
            throw new InvalidOperationException("At least one category must exist.");
        }

        string ext = Path.GetExtension(fileName).TrimStart('.').Trim();

        if (!string.IsNullOrEmpty(ext))
        {
            foreach (Category category in ordered)
            {
                if (string.IsNullOrWhiteSpace(category.Extensions))
                {
                    continue;
                }

                string[] tokens = category.Extensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (string token in tokens)
                {
                    string normalized = token.TrimStart('.');
                    if (normalized != "*" && string.Equals(normalized, ext, StringComparison.OrdinalIgnoreCase))
                    {
                        return category;
                    }
                }
            }
        }

        return ordered.FirstOrDefault(c => c.IsDefault)
            ?? ordered.FirstOrDefault(c => c.Extensions.Split(';').Any(t => t.Trim() == "*"))
            ?? ordered.FirstOrDefault(c => string.Equals(c.Name, "General", StringComparison.OrdinalIgnoreCase))
            ?? ordered[^1];
    }
}
