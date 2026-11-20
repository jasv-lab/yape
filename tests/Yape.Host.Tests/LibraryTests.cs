using Microsoft.Extensions.Logging.Abstractions;
using Yape.Host.Hosting;
using Yape.Host.Library;

namespace Yape.Host.Tests;

public sealed class LibraryTests : IDisposable
{
    readonly TempDir _data = new();
    readonly TempDir _photos = new();
    readonly LibraryStore _store;
    readonly Scanner _scanner;

    public LibraryTests()
    {
        var catalog = new Catalog(_data.File("yape.db"));
        _store = new LibraryStore(catalog);
        var events = new Events(NullLogger<Events>.Instance);
        var thumbs = new Thumbnails(_store, events, NullLogger<Thumbnails>.Instance, _data.File("cache"));
        _scanner = new Scanner(catalog, _store, events, thumbs, new Yape.Host.Culling.Analyzer(catalog, events, NullLogger<Yape.Host.Culling.Analyzer>.Instance), NullLogger<Scanner>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _data.Dispose();
        _photos.Dispose();
    }

    Folder AddFolder(string rel)
    {
        var (folder, error) = _store.Add(_photos.File(rel));
        Assert.Null(error);
        return folder!;
    }

    [Fact]
    public void Scan_finds_JPEGs_and_TIFFs_in_subfolders_and_reads_EXIF()
    {
        Fixtures.Jpeg(_photos.File("trip/a.jpg"), orientation: 6, takenAt: "2026:08:14 18:22:05", exposure: "1/250", fNumber: "28/10");
        Fixtures.Jpeg(_photos.File("trip/day2/b.JPEG"), seed: 1);
        Fixtures.Tiff16(_photos.File("trip/c.tif"));
        File.WriteAllText(_photos.File("trip/notes.txt"), "not a photo");
        Fixtures.Jpeg(_photos.File("trip/.hidden/d.jpg"), seed: 2);

        var folder = AddFolder("trip");
        _scanner.Scan(folder.Id);

        var photos = _store.Photos(folder.Id);
        Assert.Equal(["a.jpg", "b.JPEG", "c.tif"], photos.Select(p => p.Name).Order());
        var a = photos.Single(p => p.Name == "a.jpg");
        Assert.Equal("2026-08-14T18:22:05", a.TakenAt);
        Assert.Equal("1/250", a.Exposure);
        Assert.Equal(2.8, a.Aperture);
        Assert.Equal((400, 600), (a.Width, a.Height)); // orientation 6: shown portrait
        Assert.Equal("day2", photos.Single(p => p.Name == "b.JPEG").Dir);
        Assert.Equal("tiff", photos.Single(p => p.Name == "c.tif").Format);
    }

    [Fact]
    public void A_renamed_or_moved_photo_keeps_its_id()
    {
        Fixtures.Jpeg(_photos.File("one/a.jpg"));
        Fixtures.Jpeg(_photos.File("one/b.jpg"), seed: 1);
        var one = AddFolder("one");
        Directory.CreateDirectory(_photos.File("two"));
        var two = AddFolder("two");
        _scanner.Scan(one.Id);
        var idA = _store.Photos(one.Id).Single(p => p.Name == "a.jpg").Id;
        var idB = _store.Photos(one.Id).Single(p => p.Name == "b.jpg").Id;

        File.Move(_photos.File("one/a.jpg"), _photos.File("one/renamed.jpg"));
        _scanner.Scan(one.Id);
        Assert.Equal(idA, _store.Photos(one.Id).Single(p => p.Name == "renamed.jpg").Id);

        // Moved to another folder of the library: gone here first, found there later.
        File.Move(_photos.File("one/b.jpg"), _photos.File("two/b.jpg"));
        _scanner.Scan(one.Id);
        Assert.DoesNotContain(_store.Photos(one.Id), p => p.Name == "b.jpg");
        _scanner.Scan(two.Id);
        Assert.Equal(idB, _store.Photos(two.Id).Single().Id);
    }

    [Fact]
    public void A_copy_of_a_photo_that_still_exists_is_a_photo_of_its_own()
    {
        Fixtures.Jpeg(_photos.File("one/a.jpg"));
        var one = AddFolder("one");
        _scanner.Scan(one.Id);
        File.Copy(_photos.File("one/a.jpg"), _photos.File("one/a-copy.jpg"));

        _scanner.Scan(one.Id);

        var photos = _store.Photos(one.Id);
        Assert.Equal(2, photos.Count);
        Assert.Equal(2, photos.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void A_deleted_photo_disappears_and_a_restored_one_comes_back_with_its_id()
    {
        var path = Fixtures.Jpeg(_photos.File("one/a.jpg"));
        var one = AddFolder("one");
        _scanner.Scan(one.Id);
        var id = _store.Photos(one.Id).Single().Id;
        var backup = File.ReadAllBytes(path);

        File.Delete(path);
        _scanner.Scan(one.Id);
        Assert.Empty(_store.Photos(one.Id));

        File.WriteAllBytes(path, backup);
        _scanner.Scan(one.Id);
        Assert.Equal(id, _store.Photos(one.Id).Single().Id);
    }

    [Fact]
    public void Folders_never_overlap()
    {
        Directory.CreateDirectory(_photos.File("parent/child"));
        AddFolder("parent");

        Assert.NotNull(_store.Add(_photos.File("parent/child")).Error);
        Assert.Equal(_store.Folders().Single().Id, _store.Add(_photos.File("parent")).Folder!.Id); // same one again: fine
    }

    [Fact]
    public void Removing_a_folder_leaves_the_files_alone()
    {
        var path = Fixtures.Jpeg(_photos.File("one/a.jpg"));
        var one = AddFolder("one");
        _scanner.Scan(one.Id);

        Assert.True(_store.Remove(one.Id));

        Assert.Empty(_store.Folders());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Fingerprint_follows_content_not_name()
    {
        var a = Fixtures.Jpeg(_photos.File("a.jpg"));
        var copy = _photos.File("copy.jpg");
        File.Copy(a, copy);
        var other = Fixtures.Jpeg(_photos.File("b.jpg"), seed: 7);

        Assert.Equal(Fingerprint.Of(a), Fingerprint.Of(copy));
        Assert.NotEqual(Fingerprint.Of(a), Fingerprint.Of(other));
    }
}
