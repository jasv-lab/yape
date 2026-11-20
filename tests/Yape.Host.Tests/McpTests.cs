using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using NetVips;
using Yape.Host.Culling;
using Yape.Host.Develop;
using Yape.Host.Hosting;
using Yape.Host.Library;
using Yape.Host.Mcp;

namespace Yape.Host.Tests;

public sealed class McpTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Changes_merge_into_the_current_edit()
    {
        var current = new Recipe { Exposure = 0.5, Look = "teal-orange", Grain = 20 };

        var merged = YapeTools.Merge(current, J("""{"look_amount": 60, "contrast": 15, "grain": null}"""));

        Assert.Equal(0.5, merged.Exposure);          // untouched settings stay
        Assert.Equal("teal-orange", merged.Look);
        Assert.Equal(60, merged.LookAmount);         // snake_case accepted
        Assert.Equal(15, merged.Contrast);
        Assert.Equal(0, merged.Grain);               // null resets
        Assert.Equal(new Recipe { Contrast = 10 }, YapeTools.Merge(current, J("""{"reset": true, "contrast": 10}""")));
        Assert.Equal(new CropRect(0.1, 0.1, 0.5, 0.5), YapeTools.Merge(Recipe.Neutral, J("""{"crop": {"x": 0.1, "y": 0.1, "w": 0.5, "h": 0.5}}""")).Crop);
        var masked = YapeTools.Merge(current, J("""{"masks": [{"kind": "linear", "x1": 0.5, "y1": 0, "x2": 0.5, "y2": 0.45, "exposure": -0.6}]}"""));
        Assert.Equal(-0.6, masked.Masks!.Single().Exposure);
        Assert.Equal(Mask.Linear, masked.Masks!.Single().Kind);
        Assert.Null(YapeTools.Merge(masked, J("""{"masks": null}""")).Masks);
    }

    [Fact]
    public void Unknown_settings_and_looks_are_refused_with_what_is_allowed()
    {
        var bad = Assert.Throws<McpException>(() => YapeTools.Merge(Recipe.Neutral, J("""{"brightness": 10}""")));
        Assert.Contains("exposure", bad.Message);
        var look = Assert.Throws<McpException>(() => YapeTools.Merge(Recipe.Neutral, J("""{"look": "velvia"}""")));
        Assert.Contains("teal-orange", look.Message);
        Assert.Throws<McpException>(() => YapeTools.Merge(Recipe.Neutral, J("""{"masks": [{"kind": "blob"}]}""")));
        var key = Assert.Throws<McpException>(() => YapeTools.Merge(Recipe.Neutral, J("""{"masks": [{"kind": "radial", "brightness": 3}]}""")));
        Assert.Contains("feather", key.Message);
        Assert.Equal(5, YapeTools.Merge(Recipe.Neutral, J("""{"exposure": 99}""")).Exposure); // clamped
    }

    [Fact]
    public void A_contact_sheet_is_one_numbered_grid()
    {
        var jpegs = Enumerable.Range(0, 6).Select(i =>
        {
            using var img = Image.Black(300, 200, bands: 3).NewFromImage(40 * i, 100, 200).Cast(Enums.BandFormat.Uchar);
            return img.JpegsaveBuffer();
        }).ToList();

        using var sheet = Image.NewFromBuffer(ContactSheet.Render(jpegs, 256));

        Assert.Equal((4 * 256, 2 * 256), (sheet.Width, sheet.Height)); // 4 across, 2 rows
        // The label of photo 1 sits in its cell's top-left corner: the top of the "1" stroke is yellow,
        // the box around it dark. (Label at +6, padding 5, 4 px per font pixel, stroke in font column 2.)
        var stroke = sheet.Getpoint(6 + 5 + 2 * 4 + 2, 6 + 5 + 2);
        var box = sheet.Getpoint(6 + 2, 6 + 2);
        Assert.True(stroke[0] > 200 && stroke[1] > 160 && stroke[2] < 140, string.Join(",", stroke));
        Assert.True(box[0] < 60, string.Join(",", box));
    }

    [Fact]
    public void Undoing_Claudes_last_change_puts_marks_and_edits_back()
    {
        var catalog = new Catalog(_dir.File("yape.db"));
        var library = new LibraryStore(catalog);
        var events = new Events(NullLogger<Events>.Instance);
        var thumbs = new Thumbnails(library, events, NullLogger<Thumbnails>.Instance, _dir.File("cache"));
        new Scanner(catalog, library, events, thumbs, new Analyzer(catalog, events, NullLogger<Analyzer>.Instance), NullLogger<Scanner>.Instance)
            .Scan(library.Add(Path.GetDirectoryName(Fixtures.Jpeg(_dir.File("photos/a.jpg")))!).Folder!.Id);
        var id = library.Photos(null).Single().Id;
        var sidecars = new Sidecars(library, catalog, NullLogger<Sidecars>.Instance);
        var marks = new MarksService(new MarksStore(catalog), sidecars, events);
        var develop = new DevelopStore(catalog);
        var recipes = new RecipeService(develop, library, sidecars, events);
        var log = new ClaudeLog(marks, recipes, events);
        marks.Apply([new MarkChange([id], 3, 1, "Green")]);

        var (before, _) = marks.Apply([new MarkChange([id], 1, -1, null)]);
        log.Record("Rejected", 1, beforeMarks: before);
        var beforeRecipes = recipes.Set([new PhotoRecipe(id, new Recipe { Look = "mono-classic" })]);
        log.Record("Edited", 1, beforeRecipes: beforeRecipes);

        Assert.Equal(new Dictionary<long, long> { [id] = 2 }, log.Touched()); // the latest change to it

        Assert.Equal("Edited", log.UndoLast()!.Label);
        Assert.True(develop.Get(id).IsNeutral);
        Assert.Equal(new Dictionary<long, long> { [id] = 1 }, log.Touched());
        Assert.Equal("Rejected", log.UndoLast()!.Label);
        Assert.Empty(log.Touched());
        var p = library.Photos(null).Single();
        Assert.Equal((3, 1, "Green"), (p.Rating, p.Flag, p.Label));
        Assert.Null(log.UndoLast());
    }
}
