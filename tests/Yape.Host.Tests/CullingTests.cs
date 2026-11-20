using Microsoft.Extensions.Logging.Abstractions;
using NetVips;
using Yape.Host.Culling;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class CullingTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    static string Texture(string path, double blur = 0, int shift = 0, int seed = 1, double brightness = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var noise = Image.Gaussnoise(1200, 800, sigma: 40, mean: 128 + brightness, seed: seed);
        using var gradient = Image.Xyz(1200, 800)[0] * (60.0 / 1200);
        using var scene = (noise + gradient).Cast(Enums.BandFormat.Uchar);
        using var moved = shift == 0 ? scene.Copy() : scene.Embed(shift, 0, 1200, 800, extend: Enums.Extend.Copy);
        using var soft = blur > 0 ? moved.Gaussblur(blur) : moved.Copy();
        using var rgb = soft.Bandjoin(soft, soft).Copy(interpretation: Enums.Interpretation.Srgb);
        rgb.Jpegsave(path, q: 92);
        return path;
    }

    [Fact]
    public void A_blurred_frame_measures_softer()
    {
        var sharp = Analyzer.Analyze(Texture(_dir.File("sharp.jpg")));
        var soft = Analyzer.Analyze(Texture(_dir.File("soft.jpg"), blur: 3));

        Assert.True(soft.Sharpness < sharp.Sharpness * 0.5, $"{soft.Sharpness} vs {sharp.Sharpness}");
    }

    [Fact]
    public void Blown_highlights_and_crushed_shadows_are_measured()
    {
        var white = Analyzer.Analyze(Texture(_dir.File("white.jpg"), brightness: 400));
        var black = Analyzer.Analyze(Texture(_dir.File("black.jpg"), brightness: -400));
        var normal = Analyzer.Analyze(Texture(_dir.File("normal.jpg")));

        Assert.True(white.ClipHigh > 0.9);
        Assert.True(black.ClipLow > 0.9);
        Assert.True(normal.ClipHigh < 0.01 && normal.ClipLow < 0.01);
    }

    [Fact]
    public void Burst_frames_hash_alike_unrelated_photos_do_not()
    {
        var a = Analyzer.Analyze(Fixtures.Jpeg(_dir.File("a.jpg"), 1200, 800, seed: 3));
        var a2 = Analyzer.Analyze(Fixtures.Jpeg(_dir.File("a2.jpg"), 1200, 800, seed: 4)); // same scene, slightly different
        var other = Analyzer.Analyze(Fixtures.Jpeg(_dir.File("b.jpg"), 800, 1200, orientation: 6, seed: 90));

        Assert.True(Analyzer.Distance(a.DHash, a2.DHash) <= Bursts.MaxDistance);
        Assert.True(Analyzer.Distance(a.DHash, other.DHash) > Bursts.MaxDistance);
    }

    static Photo P(long id, string at, double? sharp = 100, double? clipHigh = 0, string? hash = "0000000000000000", string camera = "X-T5") =>
        new(id, 1, "", $"{id}.jpg", "jpeg", 3000, 2000, at, camera, null, null, null, null, null, $"fp{id}", 0, 0, null,
            sharp, clipHigh, 0, hash, null);

    [Fact]
    public void Frames_seconds_apart_that_look_alike_form_a_burst_with_a_suggestion()
    {
        var views = Bursts.Annotate([
            P(1, "2026-08-14T10:00:00", sharp: 120),
            P(2, "2026-08-14T10:00:01", sharp: 300, clipHigh: 0.2),  // sharpest but blown out
            P(3, "2026-08-14T10:00:02", sharp: 250),
            P(4, "2026-08-14T10:00:03", sharp: 90),
            P(5, "2026-08-14T10:00:30", sharp: 10),                  // half a minute later: on its own
            P(6, "2026-08-14T10:00:31", hash: "ffffffffffffffff"),   // a second later, but a different picture
        ]);

        Assert.All(views.Take(4), v => Assert.Equal((1L, 4), (v.Burst!.Id, v.Burst.Size)));
        Assert.True(views[2].Burst!.Best);
        Assert.Equal(["soft"], views[3].Hints);   // 90 < 300 / 2
        Assert.Contains("clipped", views[1].Hints);
        Assert.Null(views[4].Burst);
        Assert.Empty(views[4].Hints);              // no burst to compare with: never "soft"
        Assert.Null(views[5].Burst);
    }

    [Fact]
    public void Different_cameras_never_share_a_burst()
    {
        var views = Bursts.Annotate([P(1, "2026-08-14T10:00:00"), P(2, "2026-08-14T10:00:00", camera: "Canon EOS R6")]);

        Assert.All(views, v => Assert.Null(v.Burst));
    }

    [Fact]
    public void Sidecar_round_trips_marks_and_keeps_stars_of_a_rejected_photo()
    {
        var path = _dir.File("a.jpg.xmp");

        Sidecars.Write(path, new Marks(3, 1, "Red"));
        Assert.Equal(new Marks(3, 1, "Red"), Sidecars.Read(path));

        Sidecars.Write(path, new Marks(4, -1, null));
        Assert.Equal(new Marks(4, -1, null), Sidecars.Read(path));
        Assert.Contains("xmp:Rating=\"-1\"", File.ReadAllText(path)); // what Lightroom / darktable read as rejected
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]); // no UTF-8 BOM: some XMP readers choke on one
    }

    [Fact]
    public void Sidecar_of_another_tool_is_merged_not_replaced()
    {
        var path = _dir.File("b.jpg.xmp");
        File.WriteAllText(path, """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:darktable="http://darktable.sf.net/"
                 darktable:xmp_version="5">
               <xmp:Rating>1</xmp:Rating>
               <darktable:history><rdf:Seq><rdf:li darktable:operation="exposure"/></rdf:Seq></darktable:history>
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            """);

        Assert.Equal(new Marks(1, 0, null), Sidecars.Read(path));
        Sidecars.Write(path, new Marks(5, 0, "Green"));

        var text = File.ReadAllText(path);
        Assert.Contains("darktable:operation=\"exposure\"", text);
        Assert.Contains("darktable:xmp_version=\"5\"", text);
        Assert.DoesNotContain("<xmp:Rating>", text); // the element form was replaced, not duplicated
        Assert.Equal(new Marks(5, 0, "Green"), Sidecars.Read(path));
    }

    [Fact]
    public void No_sidecar_for_a_photo_with_nothing_to_say()
    {
        var path = _dir.File("c.jpg.xmp");

        Sidecars.Write(path, new Marks(0, 0, null));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Marks_apply_and_report_before_and_after_and_a_scan_seeds_them_from_a_sidecar()
    {
        var catalog = new Catalog(_dir.File("yape.db"));
        var store = new LibraryStore(catalog);
        var events = new Events(NullLogger<Events>.Instance);
        var scanner = new Scanner(catalog, store, events, new Thumbnails(store, events, NullLogger<Thumbnails>.Instance, _dir.File("cache")),
            new Analyzer(catalog, events, NullLogger<Analyzer>.Instance), NullLogger<Scanner>.Instance);
        var a = Fixtures.Jpeg(_dir.File("photos/a.jpg"));
        Fixtures.Jpeg(_dir.File("photos/b.jpg"), seed: 1);
        Sidecars.Write(Sidecars.PathFor(a), new Marks(4, 1, "Blue")); // left by another tool / an earlier install
        var folder = store.Add(_dir.File("photos")).Folder!;
        scanner.Scan(folder.Id);
        var photos = store.Photos(folder.Id);
        var pa = photos.Single(p => p.Name == "a.jpg");
        var pb = photos.Single(p => p.Name == "b.jpg");
        Assert.Equal((4, 1, "Blue"), (pa.Rating, pa.Flag, pa.Label));

        var marks = new MarksStore(catalog);
        var (before, after) = marks.Apply([new MarkChange([pa.Id, pb.Id], Rating: 2, Flag: null, Label: "")]);

        Assert.Contains(new PhotoMarks(pa.Id, 4, 1, "Blue"), before);
        Assert.Contains(new PhotoMarks(pa.Id, 2, 1, null), after);
        Assert.Contains(new PhotoMarks(pb.Id, 2, 0, null), after);
        Assert.NotNull(MarksStore.Validate(new MarkChange([1], 6, null, null)));
        Assert.NotNull(MarksStore.Validate(new MarkChange([1], null, null, "Pink")));
    }
}
