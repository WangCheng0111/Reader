namespace Reader.Models;

public class BookChapter
{
    public string Title { get; set; } = "";
    public long ByteOffset { get; set; }
    public long LineNumber { get; set; }
    public string Href { get; set; } = "";
    public string Anchor { get; set; } = "";
    public int SpineIndex { get; set; } = -1;
}
