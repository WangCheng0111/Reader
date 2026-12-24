using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace Reader.Models;

public class Book
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string EncodingName { get; set; } = "utf-8";
    public BookFormat Format { get; set; } = BookFormat.Txt;
    public string Author { get; set; } = "";
    public string ContentRoot { get; set; } = "";
    public string OpfPath { get; set; } = "";
    public string CoverPath { get; set; } = "";
    public List<BookChapter> Chapters { get; set; } = new();
    public int CurrentChapterIndex { get; set; }
    public int CurrentParagraphIndex { get; set; }
    public double? CurrentTxtParagraphOffset { get; set; }
    public double CurrentEpubScrollRatio { get; set; }
    public string CurrentEpubAnchorPath { get; set; } = "";
    public double CurrentEpubAnchorOffset { get; set; }
    public DateTime LastReadAt { get; set; }

    [JsonIgnore]
    public string FileName => Path.GetFileName(FilePath);
}
