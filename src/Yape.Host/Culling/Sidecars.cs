using System.Threading.Channels;
using System.Xml;
using System.Xml.Linq;
using Yape.Host.Library;

namespace Yape.Host.Culling;

/// <summary>What a sidecar holds for yape: the marks, and the edit (Develop/Recipe.cs JSON) if any.</summary>
public sealed record Marks(int Rating, int Flag, string? Label, string? Recipe = null);

/// <summary>
/// XMP sidecars (docs/design.md §3): your marks next to the photo, in the fields other tools read —
/// xmp:Rating (stars; -1 = rejected, as Lightroom and darktable read it) and xmp:Label (Lightroom's color
/// label names). A pick has no standard field: it's yape:Pick, and a rejected photo's stars are kept in
/// yape:Stars so they come back if the reject is undone elsewhere.
///
/// Named IMG_1234.jpg.xmp (darktable / digiKam style), so a JPEG and a TIFF with the same base name don't
/// share one. An existing sidecar (darktable writes its edit history there) is merged, never replaced:
/// only these few properties are touched. No sidecar is created for a photo with nothing to say.
/// Written a moment after a change (coalesced), on a background queue.
/// </summary>
public sealed class Sidecars(LibraryStore store, Catalog catalog, ILogger<Sidecars> log) : BackgroundService
{
    static readonly XNamespace X = "adobe:ns:meta/";
    static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    static readonly XNamespace Xmp = "http://ns.adobe.com/xap/1.0/";
    static readonly XNamespace Yape = "https://github.com/jasv-lab/yape/ns/1.0/";

    readonly Channel<long> _queue = Channel.CreateUnbounded<long>();

    public static string PathFor(string photo) => photo + ".xmp";

    public void Enqueue(IEnumerable<long> photoIds)
    {
        foreach (var id in photoIds) _queue.Writer.TryWrite(id);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct))
            {
                // Coalesce: holding a key down rates the same photo many times in a row.
                await Task.Delay(500, ct);
                Flush();
            }
        }
        catch (OperationCanceledException)
        {
            Flush(); // on exit: what's queued still gets written
        }
    }

    void Flush()
    {
        var ids = new HashSet<long>();
        while (_queue.Reader.TryRead(out var id)) ids.Add(id);
        foreach (var id in ids)
        {
            if (store.File(id) is not { Path: var path } || MarksOf(id) is not { } marks) continue;
            try
            {
                Write(PathFor(path), marks);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
            {
                log.LogWarning("Couldn't write the sidecar of {File}: {Message}", path, e.Message);
            }
        }
    }

    Marks? MarksOf(long id)
    {
        using var c = catalog.Open();
        using var cmd = c.Command("SELECT rating, flag, label, recipe FROM photos WHERE id = $id", null, ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Marks(r.GetInt32(0), r.GetInt32(1), r.GetStringOrNull(2), r.GetStringOrNull(3)) : null;
    }

    /// <summary>Creates or merges the sidecar. Public for tests.</summary>
    public static void Write(string sidecar, Marks marks)
    {
        var exists = File.Exists(sidecar);
        if (!exists && marks is { Rating: 0, Flag: 0, Label: null, Recipe: null }) return;

        var doc = exists ? XDocument.Load(sidecar, LoadOptions.PreserveWhitespace) : NewDocument();
        var rdf = doc.Descendants(Rdf + "RDF").FirstOrDefault() ?? throw new XmlException("No rdf:RDF in the sidecar");
        var desc = rdf.Elements(Rdf + "Description").FirstOrDefault();
        if (desc is null)
        {
            desc = new XElement(Rdf + "Description", new XAttribute(Rdf + "about", ""));
            rdf.Add(desc);
        }

        Set(desc, Xmp + "Rating", marks.Flag < 0 ? "-1" : marks.Rating.ToString());
        Set(desc, Xmp + "Label", marks.Label);
        Set(desc, Yape + "Pick", marks.Flag > 0 ? "1" : null);
        Set(desc, Yape + "Stars", marks.Flag < 0 && marks.Rating > 0 ? marks.Rating.ToString() : null);
        // The edit travels with the photo: a folder copied to another machine keeps it.
        Set(desc, Yape + "Recipe", marks.Recipe);
        if (desc.GetPrefixOfNamespace(Xmp) is null) desc.Add(new XAttribute(XNamespace.Xmlns + "xmp", Xmp));
        if (desc.GetPrefixOfNamespace(Yape) is null && desc.Attributes().Any(a => a.Name.Namespace == Yape))
            desc.Add(new XAttribute(XNamespace.Xmlns + "yape", Yape));

        // Atomic: a half-written sidecar would lose another tool's data along with ours.
        var tmp = Path.Combine(Path.GetDirectoryName(sidecar)!, "." + Path.GetFileName(sidecar) + ".tmp");
        using (var w = XmlWriter.Create(tmp, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = !exists, Encoding = new System.Text.UTF8Encoding(false) }))
            doc.Save(w);
        File.Move(tmp, sidecar, overwrite: true);
    }

    /// <summary>Marks from a sidecar, if there is one and it says anything.</summary>
    public static Marks? Read(string sidecar)
    {
        if (!File.Exists(sidecar)) return null;
        try
        {
            var desc = XDocument.Load(sidecar).Descendants(Rdf + "Description").FirstOrDefault();
            if (desc is null) return null;
            var rating = int.TryParse(Get(desc, Xmp + "Rating"), out var r) ? r : 0;
            var stars = int.TryParse(Get(desc, Yape + "Stars"), out var s) ? s : 0;
            var flag = rating < 0 ? -1 : Get(desc, Yape + "Pick") == "1" ? 1 : 0;
            var recipe = Develop.Recipe.FromJson(Get(desc, Yape + "Recipe"));
            return new Marks(rating < 0 ? Math.Clamp(stars, 0, 5) : Math.Clamp(rating, 0, 5), flag,
                MarksStore.NormalizeLabel(Get(desc, Xmp + "Label")), recipe is { IsNeutral: false } ? recipe.ToJson() : null);
        }
        catch (Exception e) when (e is IOException or XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static XDocument NewDocument() =>
        new(new XElement(X + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", X),
            new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf),
                new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")))));

    /// <summary>XMP allows a simple property as an attribute or as a child element: replace either form.</summary>
    static void Set(XElement desc, XName name, string? value)
    {
        desc.Elements(name).Remove();
        desc.SetAttributeValue(name, value);
    }

    static string? Get(XElement desc, XName name) => (string?)desc.Attribute(name) ?? (string?)desc.Element(name);
}
