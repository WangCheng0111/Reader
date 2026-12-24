using Reader.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Reader.Services;

public sealed class EpubParseResult
{
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string OpfPath { get; set; } = "";
    public string CoverPath { get; set; } = "";
    public List<BookChapter> Chapters { get; set; } = new();
}

public static class EpubParser
{
    private const long MaxExtractedBytes = 512L * 1024 * 1024;
    private const int MaxEntries = 10000;

    private sealed class ManifestItem
    {
        public string Id { get; set; } = "";
        public string Href { get; set; } = "";
        public string MediaType { get; set; } = "";
        public string Properties { get; set; } = "";
        public string FullPath { get; set; } = "";
    }

    private static string L(string key) => LocalizationService.Instance[key];

    private static ZipArchive OpenArchive(string epubPath)
    {
        try
        {
            return ZipFile.OpenRead(epubPath);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(L("Epub.ErrorInvalidArchive"), ex);
        }
    }

    public static EpubParseResult ParseAndExtract(string epubPath, string extractRoot)
    {
        using var archive = OpenArchive(epubPath);
        ValidateArchive(archive);

        var containerEntry = FindEntry(archive, "META-INF/container.xml")
            ?? throw new InvalidDataException(L("Epub.ErrorMissingContainer"));
        var containerXml = LoadXml(containerEntry, "container.xml");
        var rootFileElement = containerXml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "rootfile" && e.Attribute("full-path") != null)
            ?? throw new InvalidDataException(L("Epub.ErrorMissingRootfile"));
        var opfPath = NormalizeZipPath(rootFileElement.Attribute("full-path")!.Value);
        if (string.IsNullOrEmpty(opfPath))
        {
            throw new InvalidDataException(L("Epub.ErrorInvalidOpfPath"));
        }

        var opfEntry = FindEntry(archive, opfPath)
            ?? throw new InvalidDataException(L("Epub.ErrorMissingOpf"));

        if (FindEntry(archive, "META-INF/encryption.xml") is { } encryptionEntry)
        {
            ValidateNotDrm(encryptionEntry);
        }

        var opfXml = LoadXml(opfEntry, opfPath);
        var opfDir = GetDirectory(opfPath);

        var metadata = opfXml.Descendants().FirstOrDefault(e => e.Name.LocalName == "metadata");
        var title = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value.Trim() ?? "";
        var author = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "creator")?.Value.Trim() ?? "";

        if (IsFixedLayout(metadata))
        {
            throw new InvalidDataException(L("Epub.ErrorFixedLayout"));
        }

        var manifest = new Dictionary<string, ManifestItem>(StringComparer.Ordinal);
        var manifestElement = opfXml.Descendants().FirstOrDefault(e => e.Name.LocalName == "manifest");
        if (manifestElement != null)
        {
            foreach (var itemElement in manifestElement.Elements().Where(e => e.Name.LocalName == "item"))
            {
                var id = itemElement.Attribute("id")?.Value;
                var href = itemElement.Attribute("href")?.Value;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href))
                {
                    continue;
                }

                var resolved = ResolveHref(opfDir, href);
                if (resolved == null)
                {
                    continue;
                }

                manifest[id] = new ManifestItem
                {
                    Id = id,
                    Href = href,
                    MediaType = itemElement.Attribute("media-type")?.Value ?? "",
                    Properties = itemElement.Attribute("properties")?.Value ?? "",
                    FullPath = resolved.Value.Path
                };
            }
        }

        var spineElement = opfXml.Descendants().FirstOrDefault(e => e.Name.LocalName == "spine")
            ?? throw new InvalidDataException(L("Epub.ErrorMissingSpine"));
        var spineItems = new List<ManifestItem>();
        var spineIndexByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var itemRef in spineElement.Elements().Where(e => e.Name.LocalName == "itemref"))
        {
            var idRef = itemRef.Attribute("idref")?.Value;
            if (idRef != null && manifest.TryGetValue(idRef, out var item))
            {
                spineIndexByPath[item.FullPath] = spineItems.Count;
                spineItems.Add(item);
            }
        }

        if (spineItems.Count == 0)
        {
            throw new InvalidDataException(L("Epub.ErrorEmptySpine"));
        }

        var coverPath = FindCoverPath(metadata, manifest);

        var chapters = ParseNavToc(archive, manifest, opfDir, spineIndexByPath);
        if (chapters.Count == 0)
        {
            chapters = ParseNcxToc(archive, manifest, spineElement, spineIndexByPath);
        }
        if (chapters.Count == 0)
        {
            chapters = BuildFallbackChapters(spineItems);
        }

        ExtractAll(archive, extractRoot);

        return new EpubParseResult
        {
            Title = title,
            Author = author,
            OpfPath = opfPath,
            CoverPath = coverPath,
            Chapters = chapters
        };
    }

    private static void ValidateArchive(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries)
        {
            throw new InvalidDataException(L("Epub.ErrorTooManyEntries"));
        }

        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var normalized = entry.FullName.Replace('\\', '/');
            if (!IsSafeRelativePath(normalized))
            {
                throw new InvalidDataException(L("Epub.ErrorUnsafePath"));
            }

            total += entry.Length;
            if (total > MaxExtractedBytes)
            {
                throw new InvalidDataException(L("Epub.ErrorTooLarge"));
            }
        }
    }

    private static void ValidateNotDrm(ZipArchiveEntry encryptionEntry)
    {
        try
        {
            var xml = LoadXml(encryptionEntry, "encryption.xml");
            foreach (var method in xml.Descendants().Where(e => e.Name.LocalName == "EncryptionMethod"))
            {
                var algorithm = method.Attribute("Algorithm")?.Value ?? "";
                if (algorithm.Contains("embedding", StringComparison.OrdinalIgnoreCase) ||
                    algorithm.Contains("pdf/enc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (xml.Descendants().Any(e => e.Name.LocalName == "CipherData"))
                {
                    throw new InvalidDataException(L("Epub.ErrorDrm"));
                }
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch
        {
        }
    }

    private static bool IsFixedLayout(XElement? metadata)
    {
        if (metadata == null)
        {
            return false;
        }

        foreach (var meta in metadata.Elements().Where(e => e.Name.LocalName == "meta"))
        {
            var property = meta.Attribute("property")?.Value;
            if (string.Equals(property, "rendition:layout", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(meta.Value.Trim(), "pre-paginated", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var name = meta.Attribute("name")?.Value;
            var content = meta.Attribute("content")?.Value;
            if (string.Equals(name, "fixed-layout", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(content, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string FindCoverPath(XElement? metadata, Dictionary<string, ManifestItem> manifest)
    {
        var coverItem = manifest.Values.FirstOrDefault(i =>
            i.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(p => string.Equals(p, "cover-image", StringComparison.OrdinalIgnoreCase)));
        if (coverItem != null)
        {
            return coverItem.FullPath;
        }

        if (metadata != null)
        {
            foreach (var meta in metadata.Elements().Where(e => e.Name.LocalName == "meta"))
            {
                if (string.Equals(meta.Attribute("name")?.Value, "cover", StringComparison.OrdinalIgnoreCase))
                {
                    var id = meta.Attribute("content")?.Value;
                    if (id != null && manifest.TryGetValue(id, out var item))
                    {
                        return item.FullPath;
                    }
                }
            }
        }

        return "";
    }

    private static List<BookChapter> ParseNavToc(
        ZipArchive archive,
        Dictionary<string, ManifestItem> manifest,
        string opfDir,
        Dictionary<string, int> spineIndexByPath)
    {
        var chapters = new List<BookChapter>();
        var navItem = manifest.Values.FirstOrDefault(i =>
            i.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(p => string.Equals(p, "nav", StringComparison.OrdinalIgnoreCase)));
        if (navItem == null)
        {
            return chapters;
        }

        var navEntry = FindEntry(archive, navItem.FullPath);
        if (navEntry == null)
        {
            return chapters;
        }

        XDocument navXml;
        try
        {
            navXml = LoadXml(navEntry, navItem.FullPath);
        }
        catch
        {
            return chapters;
        }

        var navs = navXml.Descendants().Where(e => e.Name.LocalName == "nav").ToList();
        var tocNav = navs.FirstOrDefault(n => n.Attributes().Any(a =>
            a.Name.LocalName == "type" &&
            a.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(v => string.Equals(v, "toc", StringComparison.OrdinalIgnoreCase))));
        tocNav ??= navs.FirstOrDefault();
        if (tocNav == null)
        {
            return chapters;
        }

        var navDir = GetDirectory(navItem.FullPath);
        var firstList = tocNav.Descendants().FirstOrDefault(e => e.Name.LocalName == "ol");
        if (firstList != null)
        {
            ParseNavList(firstList, navDir, spineIndexByPath, chapters);
        }

        return chapters;
    }

    private static void ParseNavList(
        XElement list,
        string baseDir,
        Dictionary<string, int> spineIndexByPath,
        List<BookChapter> chapters)
    {
        foreach (var li in list.Elements().Where(e => e.Name.LocalName == "li"))
        {
            var labelElement = li.Elements().FirstOrDefault(e => e.Name.LocalName == "a" || e.Name.LocalName == "span");
            var href = labelElement?.Attribute("href")?.Value;
            if (!string.IsNullOrWhiteSpace(href))
            {
                AddTocChapter(href, labelElement?.Value, baseDir, spineIndexByPath, chapters);
            }

            foreach (var nestedList in li.Elements().Where(e => e.Name.LocalName == "ol"))
            {
                ParseNavList(nestedList, baseDir, spineIndexByPath, chapters);
            }
        }
    }

    private static List<BookChapter> ParseNcxToc(
        ZipArchive archive,
        Dictionary<string, ManifestItem> manifest,
        XElement spineElement,
        Dictionary<string, int> spineIndexByPath)
    {
        var chapters = new List<BookChapter>();
        var tocId = spineElement.Attribute("toc")?.Value;
        ManifestItem? ncxItem = null;
        if (!string.IsNullOrEmpty(tocId))
        {
            manifest.TryGetValue(tocId, out ncxItem);
        }
        ncxItem ??= manifest.Values.FirstOrDefault(i =>
            string.Equals(i.MediaType, "application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase));
        if (ncxItem == null)
        {
            return chapters;
        }

        var ncxEntry = FindEntry(archive, ncxItem.FullPath);
        if (ncxEntry == null)
        {
            return chapters;
        }

        XDocument ncxXml;
        try
        {
            ncxXml = LoadXml(ncxEntry, ncxItem.FullPath);
        }
        catch
        {
            return chapters;
        }

        var navMap = ncxXml.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
        if (navMap == null)
        {
            return chapters;
        }

        var ncxDir = GetDirectory(ncxItem.FullPath);
        foreach (var navPoint in navMap.Elements().Where(e => e.Name.LocalName == "navPoint"))
        {
            ParseNcxPoint(navPoint, ncxDir, spineIndexByPath, chapters);
        }

        return chapters;
    }

    private static void ParseNcxPoint(
        XElement navPoint,
        string baseDir,
        Dictionary<string, int> spineIndexByPath,
        List<BookChapter> chapters)
    {
        var label = navPoint.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "navLabel")?
            .Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value;
        var src = navPoint.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "content")?
            .Attribute("src")?.Value;
        if (!string.IsNullOrWhiteSpace(src))
        {
            AddTocChapter(src, label, baseDir, spineIndexByPath, chapters);
        }

        foreach (var child in navPoint.Elements().Where(e => e.Name.LocalName == "navPoint"))
        {
            ParseNcxPoint(child, baseDir, spineIndexByPath, chapters);
        }
    }

    private static void AddTocChapter(
        string href,
        string? label,
        string baseDir,
        Dictionary<string, int> spineIndexByPath,
        List<BookChapter> chapters)
    {
        var resolved = ResolveHref(baseDir, href);
        if (resolved == null)
        {
            return;
        }

        var title = NormalizeWhitespace(label);
        if (title.Length == 0)
        {
            title = Path.GetFileNameWithoutExtension(resolved.Value.Path);
        }

        spineIndexByPath.TryGetValue(resolved.Value.Path, out var spineIndex);
        chapters.Add(new BookChapter
        {
            Title = title,
            Href = resolved.Value.Path,
            Anchor = resolved.Value.Anchor,
            SpineIndex = spineIndexByPath.ContainsKey(resolved.Value.Path) ? spineIndex : -1
        });
    }

    private static List<BookChapter> BuildFallbackChapters(List<ManifestItem> spineItems)
    {
        var chapters = new List<BookChapter>();
        for (int i = 0; i < spineItems.Count; i++)
        {
            var item = spineItems[i];
            var title = Path.GetFileNameWithoutExtension(item.FullPath);
            chapters.Add(new BookChapter
            {
                Title = string.IsNullOrWhiteSpace(title) ? $"第 {i + 1} 章" : title,
                Href = item.FullPath,
                SpineIndex = i
            });
        }
        return chapters;
    }

    private static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        return string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    private static XDocument LoadXml(ZipArchiveEntry entry, string displayName)
    {
        try
        {
            using var stream = entry.Open();
            return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                string.Format(L("Epub.ErrorInvalidXml"), displayName, ex.Message), ex);
        }
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var normalized = NormalizeZipPath(path);
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase));
        return entry;
    }

    private static string NormalizeZipPath(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    private static string GetDirectory(string path)
    {
        var index = path.LastIndexOf('/');
        return index > 0 ? path.Substring(0, index) : "";
    }

    private static (string Path, string Anchor)? ResolveHref(string baseDir, string href)
    {
        var hash = href.IndexOf('#');
        var anchor = "";
        var pathPart = href;
        if (hash >= 0)
        {
            anchor = Uri.UnescapeDataString(href.Substring(hash + 1));
            pathPart = href.Substring(0, hash);
        }

        var query = pathPart.IndexOf('?');
        if (query >= 0)
        {
            pathPart = pathPart.Substring(0, query);
        }

        if (string.IsNullOrWhiteSpace(pathPart))
        {
            return null;
        }

        pathPart = Uri.UnescapeDataString(pathPart).Replace('\\', '/');
        var combined = pathPart.StartsWith("/", StringComparison.Ordinal)
            ? pathPart.TrimStart('/')
            : (string.IsNullOrEmpty(baseDir) ? pathPart : baseDir + "/" + pathPart);

        var segments = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }

        if (segments.Count == 0)
        {
            return null;
        }

        return (string.Join("/", segments), anchor);
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        if (path.Length >= 2 && path[1] == ':')
        {
            return false;
        }

        var depth = 0;
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                depth--;
                if (depth < 0)
                {
                    return false;
                }
                continue;
            }
            depth++;
        }

        return true;
    }

    private static void ExtractAll(ZipArchive archive, string extractRoot)
    {
        Directory.CreateDirectory(extractRoot);
        var rootFull = Path.GetFullPath(extractRoot);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = NormalizeZipPath(entry.FullName);
            if (!IsSafeRelativePath(relative))
            {
                throw new InvalidDataException(L("Epub.ErrorUnsafePath"));
            }

            var destination = Path.GetFullPath(Path.Combine(extractRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(L("Epub.ErrorUnsafePath"));
            }

            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            entry.ExtractToFile(destination, overwrite: true);
        }
    }
}
