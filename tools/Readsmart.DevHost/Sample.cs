using System.Text.Json.Nodes;
using Readsmart.Fakes;

namespace Readsmart.DevHost;

/// <summary>A small library in which every document, person and site is made up.</summary>
internal static class Sample
{
    private sealed record Doc(string Title, string Author, string Site, string Location, string Category, string Tags, double Age, double? Opened, double Progress, string Summary, string[] Text, string[]? Highlights = null, string Note = "");

    private static readonly Doc[] Docs =
    [
        new("The lighthouse keeper's ledger", "Orla Venn", "saltpapers.example", "later", "article", "history,sea", 1.2, 0.4, 0.35,
            "What forty years of weather notes say about one stretch of coast.",
            ["## The first winter", "The ledger opens in a hard November. The keeper wrote down the wind twice a day, the oil once a week, and visitors never, because there were none.",
             "By spring the entries had grown longer. A gull with a broken wing gets a full page. So does the day the supply boat came late and the lamp was lit with cooking fat.",
             "## What the numbers show", "Read end to end, the notes are a climate record. Fog arrives about nine days earlier in the last decade of the book than in the first."],
            ["A gull with a broken wing gets a full page.", "Read end to end, the notes are a climate record."]),
        new("Why your sourdough is flat", "Mara Quill", "crumbjournal.example", "archive", "article", "cooking", 12, 11, 1,
            "Under-proofed, over-proofed, or just cold: how to tell.",
            ["## Temperature first", "Most flat loaves are cold loaves. A starter that doubles in four hours at 26 degrees can take ten at 19, and the recipe never mentions it.",
             "## The poke test", "Press a floured finger into the dough. If it springs back at once, wait. If it doesn't come back at all, you waited too long."],
            ["Most flat loaves are cold loaves."], "Try the 26 degree proof next weekend"),
        new("A short history of invented alphabets", "Tobias Fenn", "glyphnotes.example", "new", "article", "language,history", 0.3, null, 0,
            "From secret diaries to stage props, the scripts people made up and why.",
            ["Some invented alphabets were meant to hide things. Others were meant to be found.", "One stage designer drew forty letters for a single play, and the audience never saw more than six.",
             "She kept using them for shopping lists."]),
        new("Notes on a quiet database", "Ines Okoro", "smallsystems.example", "shortlist", "article", "programming,databases", 4, 3, 0.8,
            "One file, one writer, and very few pages in the night.",
            ["## One writer is plenty", "People reach for a server because they expect contention. Measure first. A single writer that batches its work can commit thousands of rows a second on a modest disk.",
             "## Write-ahead logging", "Readers keep reading while the writer appends to the log. The checkpoint folds the log back in later, when nobody is looking."],
            ["Measure first."]),
        new("The orchard that forgot winter", "P. Lorne", "slowfields.example", "later", "article", "gardening,climate", 6, null, 0,
            "Apple trees need cold. What happens when they don't get it?",
            ["An apple tree counts cold hours. Without about a thousand of them it wakes confused, flowers over six weeks instead of one, and sets hardly any fruit.",
             "Growers are grafting low-chill varieties onto old trunks and hoping the bees notice."]),
        new("Kettles, ranked", "The Hob", "hobletter.example", "feed", "rss", "", 0.1, null, 0, "Eleven kettles, one winner, a lot of limescale.",
            ["We boiled eleven kettles two hundred times each. The quietest was also the slowest, which nobody in the office minded."]),
        new("Night trains are back, sort of", "Jun Abara", "platformnine.example", "feed", "rss", "", 0.6, null, 0, "New sleeper routes, old carriages.",
            ["Four new sleeper routes opened this year. The carriages are forty years old and the blankets are new. Bookings filled within an hour."]),
        new("A field guide to office chairs", "Remy Castellan", "sitwell.example", "feed", "rss", "", 2, 1.5, 1, "Lumbar support and other promises.",
            ["No chair fixes a ten hour day. The good ones let you fidget."]),
        new("Teaching a robot to fold shirts", "Hana Whitlock", "benchtop.example", "new", "article", "robotics", 1.9, null, 0, "Cloth is harder than chess.",
            ["Cloth has no fixed shape, so a robot can't plan around it. The team filmed nine thousand shirts and let the machine learn what a sleeve tends to do.",
             "It now folds one shirt in forty seconds, about the speed of a distracted teenager."]),
        new("Letters from the seed vault", "Orla Venn", "slowfields.example", "archive", "email", "gardening", 45, 44, 1, "A newsletter about keeping things alive.",
            ["This month we thawed barley from 1983. Six in ten seeds sprouted, which is better than most of us manage."], ["Six in ten seeds sprouted, which is better than most of us manage."]),
        new("How tides are predicted", "Noor Hallström", "saltpapers.example", "archive", "pdf", "sea,maths", 90, 80, 0.6, "Brass wheels, then computers, and the same sums.",
            ["Before computers, tide tables came from a machine of brass wheels, one for each pull of the sun and moon. Adding the wheels gave the height of the water at any harbour, years ahead."]),
        new("The case for boring software", "Ines Okoro", "smallsystems.example", "archive", "article", "programming", 30, 29, 1, "Choose tools whose failures you already know.",
            ["Old tools fail in ways that are written down. New ones fail in ways you get to discover, usually on a holiday."], ["Old tools fail in ways that are written down."]),
    ];

    public static FakeLibrary Library()
    {
        var library = new FakeLibrary();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < Docs.Length; i++)
        {
            var d = Docs[i];
            var id = $"01demo{i:00}";
            library.Add(new FakeItem
            {
                Id = id,
                Title = d.Title,
                Author = d.Author,
                Site = d.Site,
                SourceUrl = $"https://{d.Site}/{i}",
                Location = d.Location,
                Category = d.Category,
                Tags = [.. d.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries)],
                Summary = d.Summary,
                Notes = d.Note,
                Progress = d.Progress,
                Html = string.Concat(d.Text.Select(t => t.StartsWith("## ", StringComparison.Ordinal) ? $"<h2>{t[3..]}</h2>" : $"<p>{t}</p>")),
                SavedAt = now.AddDays(-d.Age),
                UpdatedAt = now.AddDays(-d.Age),
                Published = now.AddDays(-d.Age - 3),
                Opened = d.Opened is { } opened ? now.AddDays(-opened) : null,
            });
            foreach (var (text, n) in (d.Highlights ?? []).Select((t, n) => (t, n)))
            {
                library.Add(new FakeItem { Id = $"{id}h{n}", ParentId = id, Category = "highlight", Location = null, Content = text, UpdatedAt = now.AddDays(-d.Age), SavedAt = now.AddDays(-d.Age) });
            }
        }

        // Enough of a Feed to scroll, and to give the embedder something to do.
        string[] subjects = ["harbour", "library", "tram line", "market", "observatory", "bakery", "allotment", "ferry"];
        string[] events = ["reopens after a long repair", "asks for volunteers", "publishes its first map", "loses its clock", "wins a small prize"];
        for (var i = 0; i < 400; i++)
        {
            var subject = subjects[i % subjects.Length];
            var happening = events[i / subjects.Length % events.Length];
            library.Add(new FakeItem
            {
                Id = $"01wire{i:000}",
                Title = $"The {subject} {happening}",
                Author = "Town Wire",
                Site = "townwire.example",
                Location = "feed",
                Category = "rss",
                SourceUrl = $"https://townwire.example/{i}",
                SavedAt = now.AddDays(-3 - i / 6.0),
                UpdatedAt = now.AddDays(-3 - i / 6.0),
                Opened = i % 9 == 0 ? now.AddDays(-2) : null,
                Html = string.Concat(Enumerable.Range(0, 12).Select(p => $"<p>Report {i}.{p}: the {subject} {happening}, and the people nearby had opinions about it. The council will discuss the {subjects[(i + p) % subjects.Length]} next week.</p>")),
            });
        }

        library.Books.Add(new JsonObject
        {
            ["user_book_id"] = 9001,
            ["is_deleted"] = false,
            ["title"] = "Imaginary Orchards",
            ["readable_title"] = "Imaginary Orchards",
            ["author"] = "P. Lorne",
            ["source"] = "kindle",
            ["category"] = "books",
            ["readwise_url"] = "https://readwise.io/bookreview/9001",
            ["book_tags"] = new JsonArray(),
            ["_updated"] = now.AddDays(-20).ToString("o"),
            ["highlights"] = new JsonArray(new JsonObject
            {
                ["id"] = 1,
                ["text"] = "Pruning is a conversation with next year.",
                ["note"] = "",
                ["is_deleted"] = false,
                ["is_discard"] = false,
                ["tags"] = new JsonArray(),
                ["highlighted_at"] = now.AddDays(-20).ToString("o"),
                ["readwise_url"] = "https://readwise.io/open/1",
            }),
        });
        return library;
    }
}
