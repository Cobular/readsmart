using System.Text.Json;
using Readsmart.Data;

namespace Readsmart.Search;

public sealed record SqlFragment(string Text, (string Name, object? Value)[] Args);

/// <summary>Reader's locations, plus the pseudo-location for highlights that came from elsewhere.</summary>
public static class Locations
{
    public const string Readwise = "readwise";

    public static readonly string[] Reader = ["new", "later", "shortlist", "archive", "feed"];
    public static readonly string[] All = [.. Reader, Readwise];

    /// <summary>Readwise's update API takes these. It has no value for Shortlist.</summary>
    public static readonly string[] Writable = ["new", "later", "archive", "feed"];

    public static string Label(string location) => location switch
    {
        "new" => "Inbox",
        "later" => "Later",
        "shortlist" => "Shortlist",
        "archive" => "Archive",
        "feed" => "Feed",
        Readwise => "Kindle and other highlights",
        "" => "Unfiled",
        _ => location,
    };

    /// <summary>"inbox" is what people say; "new" is what the API says.</summary>
    public static string Normalize(string location)
    {
        var name = location.Trim().ToLowerInvariant();
        return name == "inbox" ? "new" : name;
    }

    /// <summary>The scope as a person would name it: "Library + Feed", "Archive + Later".</summary>
    public static string Describe(IReadOnlyCollection<string> locations)
    {
        var set = locations.Count == 0 ? All : locations;
        var library = Reader.Where(l => l != "feed").ToArray();
        var parts = new List<string>();
        if (library.All(set.Contains)) parts.Add("Library");
        else parts.AddRange(library.Where(set.Contains).Select(Label));
        if (set.Contains("feed")) parts.Add("Feed");
        if (set.Contains(Readwise)) parts.Add(Label(Readwise));
        return string.Join(" + ", parts);
    }
}

public sealed record SearchFilter
{
    public static readonly SearchFilter None = new();

    public IReadOnlyList<string> Locations { get; init; } = [];
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Author { get; init; }
    public string? Site { get; init; }
    public DateTimeOffset? SavedAfter { get; init; }
    public DateTimeOffset? SavedBefore { get; init; }
    public DateTimeOffset? PublishedAfter { get; init; }
    public DateTimeOffset? PublishedBefore { get; init; }
    public DateTimeOffset? OpenedAfter { get; init; }
    public DateTimeOffset? OpenedBefore { get; init; }
    public bool? Opened { get; init; }
    public bool? Finished { get; init; }
    public bool? HasHighlights { get; init; }

    public bool IsEmpty => Describe().Count == 0;

    /// <summary>Conditions on <c>documents d</c>, always starting with whose documents they are.</summary>
    public SqlFragment ToSql(string userId)
    {
        var where = new List<string> { "d.user_id = $u" };
        var args = new List<(string, object?)> { ("$u", userId) };

        void In(string column, IReadOnlyList<string> values, string name)
        {
            if (values.Count == 0) return;
            where.Add($"{column} IN (SELECT value FROM json_each({name}))");
            args.Add((name, JsonSerializer.Serialize(values)));
        }

        void Like(string column, string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            where.Add($"{column} LIKE {name} ESCAPE '\\'");
            args.Add((name, "%" + value.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }

        void Date(string column, string op, DateTimeOffset? value, string name)
        {
            if (value is not { } date) return;
            where.Add($"{column} {op} {name}");
            args.Add((name, date.ToStored()));
        }

        In("d.location", Locations, "$f_loc");
        In("d.category", Categories, "$f_cat");
        for (var i = 0; i < Tags.Count; i++)
        {
            where.Add($"EXISTS (SELECT 1 FROM json_each(d.tags) t WHERE lower(t.value) = $f_tag{i})");
            args.Add(($"$f_tag{i}", Tags[i].Trim().ToLowerInvariant()));
        }

        Like("d.author", Author, "$f_author");
        if (!string.IsNullOrWhiteSpace(Site))
        {
            // The site's name or its address: people say either.
            Like("d.site", Site, "$f_site");
            where[^1] = "(d.site LIKE $f_site ESCAPE '\\' OR d.source_url LIKE $f_site ESCAPE '\\')";
        }

        Date("d.saved_at", ">=", SavedAfter, "$f_saved_a");
        Date("d.saved_at", "<", SavedBefore, "$f_saved_b");
        Date("d.published_at", ">=", PublishedAfter, "$f_pub_a");
        Date("d.published_at", "<", PublishedBefore, "$f_pub_b");
        Date("d.last_opened_at", ">=", OpenedAfter, "$f_open_a");
        Date("d.last_opened_at", "<", OpenedBefore, "$f_open_b");
        if (Opened is { } opened) where.Add($"d.first_opened_at IS {(opened ? "NOT " : "")}NULL");
        if (Finished is { } finished) where.Add(finished ? "d.reading_progress >= 0.95" : "d.reading_progress < 0.95");
        if (HasHighlights is { } highlighted) where.Add(highlighted ? "d.highlight_count > 0" : "d.highlight_count = 0");

        return new SqlFragment(string.Join(" AND ", where), [.. args]);
    }

    /// <summary>The filters in force, in words, for a response that has to say what it searched.</summary>
    public List<string> Describe()
    {
        var parts = new List<string>();
        if (Locations.Count > 0) parts.Add("locations: " + string.Join(", ", Locations));
        if (Categories.Count > 0) parts.Add("category: " + string.Join(", ", Categories));
        if (Tags.Count > 0) parts.Add("tags: " + string.Join(", ", Tags));
        if (!string.IsNullOrWhiteSpace(Author)) parts.Add("author: " + Author);
        if (!string.IsNullOrWhiteSpace(Site)) parts.Add("site: " + Site);

        void Range(string name, DateTimeOffset? after, DateTimeOffset? before)
        {
            if (after is { } a) parts.Add($"{name} from {a:yyyy-MM-dd}");
            if (before is { } b) parts.Add($"{name} before {b:yyyy-MM-dd}");
        }

        Range("saved", SavedAfter, SavedBefore);
        Range("published", PublishedAfter, PublishedBefore);
        Range("opened", OpenedAfter, OpenedBefore);
        if (Opened is { } opened) parts.Add(opened ? "opened" : "never opened");
        if (Finished is { } finished) parts.Add(finished ? "finished" : "not finished");
        if (HasHighlights is { } highlighted) parts.Add(highlighted ? "has highlights" : "no highlights");
        return parts;
    }
}
