using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reader.Models;
using Reader.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Reader.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public Services.LocalizationService Loc => LocalizationService.Instance;

    public string CurrentBookTitle => BookLibrary.Instance.CurrentBook?.Title ?? Loc["AppTitle.Text"];
    public string EmptyHintText => Loc["Content.EmptyHint"];
    public string ParsingText => Loc["Import.Parsing"];
    public string SearchBoxPlaceholder => Loc["SearchBox.PlaceholderText"];
    public string SidebarEmptyHint => Loc["Sidebar.EmptyHint"];
    public bool HasCurrentBook => BookLibrary.Instance.CurrentBook != null;
    public bool ShowEmptyState => !HasCurrentBook;
    public bool HasChapters => Chapters.Count > 0;
    public bool ShowSidebarEmpty => !HasChapters;

    public string ChapterPositionText
    {
        get
        {
            var book = BookLibrary.Instance.CurrentBook;
            if (book == null || book.Chapters.Count == 0) return "";
            return string.Format(Loc["Reader.ChapterPosition"], book.CurrentChapterIndex + 1, book.Chapters.Count);
        }
    }

    public string ReadingPercentText
    {
        get
        {
            var book = BookLibrary.Instance.CurrentBook;
            if (book is { Format: BookFormat.Epub } && book.Chapters.Count > 0)
            {
                var chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
                var chapterRatio = double.IsFinite(book.CurrentEpubScrollRatio)
                    ? Math.Clamp(book.CurrentEpubScrollRatio, 0.0, 1.0)
                    : 0.0;
                var overall = (chapterIndex + chapterRatio) / book.Chapters.Count;
                return $"{(int)Math.Clamp(overall * 100.0, 0.0, 100.0)}%";
            }

            if (Paragraphs.Count == 0) return "0%";
            var index = Math.Clamp(CurrentParagraphIndex, 0, Paragraphs.Count - 1);
            return $"{(int)((double)index / Paragraphs.Count * 100)}%";
        }
    }

    public void RefreshReadingProgress()
    {
        OnPropertyChanged(nameof(ReadingPercentText));
    }

    public ObservableCollection<ReaderParagraph> Paragraphs { get; } = new();
    public ObservableCollection<BookChapter> Chapters { get; } = new();
    public ObservableCollection<Book> Books => BookLibrary.Instance.Books;

    private List<BookChapter> _allChapters = new();
    private bool _nextChapterStartsAtEnd;
    private bool _currentChapterStartsAtEnd;

    public MainViewModel()
    {
        LocalizationService.Instance.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentBookTitle));
            OnPropertyChanged(nameof(EmptyHintText));
            OnPropertyChanged(nameof(ParsingText));
            OnPropertyChanged(nameof(SearchBoxPlaceholder));
            OnPropertyChanged(nameof(SidebarEmptyHint));
            OnPropertyChanged(nameof(ChapterPositionText));
        };

        BookLibrary.Instance.CurrentBookChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentBookTitle));
            OnPropertyChanged(nameof(HasCurrentBook));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ChapterPositionText));
            OnPropertyChanged(nameof(ReadingPercentText));
            RefreshChapters();
        };

        Paragraphs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ReadingPercentText));
        };

        RefreshChapters();
    }

    public SettingsViewModel Settings { get; } = new();

    [ObservableProperty]
    public partial bool IsSidebarExpanded { get; set; } = false;

    [ObservableProperty]
    public partial bool IsSettingsOpen { get; set; }

    [ObservableProperty]
    public partial bool IsBooksOpen { get; set; }

    [ObservableProperty]
    public partial bool IsImporting { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial BookChapter? SelectedChapter { get; set; }

    [ObservableProperty]
    public partial int CurrentParagraphIndex { get; set; }

    public bool IsProgrammaticChapterSelection { get; internal set; }

    partial void OnSearchTextChanged(string value)
    {
        ApplyChapterFilter();
    }

    partial void OnCurrentParagraphIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ReadingPercentText));
    }

    partial void OnSelectedChapterChanged(BookChapter? value)
    {
        if (value == null) return;

        var book = BookLibrary.Instance.CurrentBook;
        if (book == null) return;

        var index = book.Chapters.IndexOf(value);
        if (index >= 0)
        {
            if (index != book.CurrentChapterIndex)
            {
                var startAtEnd = _nextChapterStartsAtEnd;
                book.CurrentChapterIndex = index;
                book.CurrentParagraphIndex = 0;
                book.CurrentTxtParagraphOffset = null;
                book.CurrentEpubScrollRatio = startAtEnd ? 1 : 0;
                book.CurrentEpubAnchorPath = "";
                book.CurrentEpubAnchorOffset = 0;
                _currentChapterStartsAtEnd = startAtEnd;
                CurrentParagraphIndex = 0;
                BookLibrary.Instance.SaveDebounced();
            }
            else
            {
                _currentChapterStartsAtEnd = false;
            }
            _nextChapterStartsAtEnd = false;
            OnPropertyChanged(nameof(ChapterPositionText));
            OnPropertyChanged(nameof(ReadingPercentText));
        }
    }

    public bool TryNavigateAdjacentChapter(int direction)
    {
        if (direction != 1 && direction != -1)
        {
            return false;
        }

        var book = BookLibrary.Instance.CurrentBook;
        if (book == null || book.Chapters.Count == 0)
        {
            return false;
        }

        var currentIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
        var targetIndex = currentIndex + direction;
        if (targetIndex < 0 || targetIndex >= book.Chapters.Count)
        {
            return false;
        }

        var target = book.Chapters[targetIndex];
        _nextChapterStartsAtEnd = direction < 0;
        SetProgrammaticSelectedChapter(target);
        _nextChapterStartsAtEnd = false;
        return true;
    }

    public void SyncContinuousTxtLocation(int chapterIndex, int paragraphIndex, double? paragraphOffset)
    {
        var book = BookLibrary.Instance.CurrentBook;
        if (book == null || book.Chapters.Count == 0 || book.Format != BookFormat.Txt)
        {
            return;
        }

        var clampedChapter = Math.Clamp(chapterIndex, 0, book.Chapters.Count - 1);
        var clampedParagraph = Math.Max(0, paragraphIndex);
        var chapterChanged = book.CurrentChapterIndex != clampedChapter;
        book.CurrentChapterIndex = clampedChapter;
        book.CurrentParagraphIndex = clampedParagraph;
        book.CurrentTxtParagraphOffset = paragraphOffset;
        if (chapterChanged)
        {
            var paragraphs = Services.TxtParser.ReadChapterParagraphs(book, clampedChapter);
            Paragraphs.Clear();
            foreach (var paragraph in paragraphs)
            {
                Paragraphs.Add(paragraph);
            }
        }
        CurrentParagraphIndex = clampedParagraph;
        SetProgrammaticSelectedChapter(book.Chapters[clampedChapter]);
        OnPropertyChanged(nameof(ChapterPositionText));
        OnPropertyChanged(nameof(ReadingPercentText));
        BookLibrary.Instance.SaveDebounced();
    }

    public void SyncContinuousEpubLocation(int chapterIndex, double ratio, string anchorPath, double anchorOffset)
    {
        var book = BookLibrary.Instance.CurrentBook;
        if (book == null || book.Chapters.Count == 0 || book.Format != BookFormat.Epub)
        {
            return;
        }

        var clampedChapter = Math.Clamp(chapterIndex, 0, book.Chapters.Count - 1);
        book.CurrentChapterIndex = clampedChapter;
        book.CurrentEpubScrollRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        book.CurrentEpubAnchorPath = anchorPath ?? "";
        book.CurrentEpubAnchorOffset = double.IsFinite(anchorOffset) ? anchorOffset : 0.0;
        SetProgrammaticSelectedChapter(book.Chapters[clampedChapter]);
        OnPropertyChanged(nameof(ChapterPositionText));
        OnPropertyChanged(nameof(ReadingPercentText));
        BookLibrary.Instance.SaveDebounced();
    }

    private void SetProgrammaticSelectedChapter(BookChapter chapter)
    {
        if (ReferenceEquals(SelectedChapter, chapter))
        {
            return;
        }

        IsProgrammaticChapterSelection = true;
        try
        {
            SelectedChapter = chapter;
        }
        finally
        {
            IsProgrammaticChapterSelection = false;
        }
    }

    public bool ConsumeChapterStartAtEnd()
    {
        var startAtEnd = _currentChapterStartsAtEnd;
        _currentChapterStartsAtEnd = false;
        return startAtEnd;
    }

    private void RefreshChapters()
    {
        _allChapters = BookLibrary.Instance.CurrentBook?.Chapters ?? new List<BookChapter>();
        CurrentParagraphIndex = BookLibrary.Instance.CurrentBook?.CurrentParagraphIndex ?? 0;
        ApplyChapterFilter();
    }

    private void ApplyChapterFilter()
    {
        var keyword = SearchText?.Trim() ?? "";
        List<BookChapter> filtered;
        if (keyword.Length > 0)
        {
            filtered = _allChapters
                .Where(c => c.Title.Contains(keyword, StringComparison.CurrentCultureIgnoreCase))
                .ToList();
        }
        else
        {
            filtered = _allChapters;
        }

        if (!Chapters.SequenceEqual(filtered))
        {
            Chapters.Clear();
            foreach (var chapter in filtered)
            {
                Chapters.Add(chapter);
            }
        }

        OnPropertyChanged(nameof(HasChapters));
        OnPropertyChanged(nameof(ShowSidebarEmpty));

        var book = BookLibrary.Instance.CurrentBook;
        BookChapter? current = null;
        if (book != null && book.Chapters.Count > 0)
        {
            var index = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
            current = book.Chapters[index];
        }

        IsProgrammaticChapterSelection = true;
        SelectedChapter = current != null && Chapters.Contains(current) ? current : null;
        IsProgrammaticChapterSelection = false;
    }

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarExpanded = !IsSidebarExpanded;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsOpen = false;
    }

    [RelayCommand]
    private void OpenBooks()
    {
        IsBooksOpen = true;
    }

    [RelayCommand]
    private void CloseBooks()
    {
        IsBooksOpen = false;
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
    }
}
