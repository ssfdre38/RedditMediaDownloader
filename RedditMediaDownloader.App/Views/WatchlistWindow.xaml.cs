using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Views;

public partial class WatchlistWindow : Window
{
    private static readonly RedditSort[] AllSorts = [RedditSort.New, RedditSort.Hot, RedditSort.Top, RedditSort.Rising];

    public sealed class WatchlistRowViewModel
    {
        private readonly Action _onModified;
        private string _limitInput;

        public WatchlistRowViewModel(WatchlistEntry entry, Action onModified)
        {
            Entry = entry;
            _onModified = onModified;
            _limitInput = entry.IsUnlimited ? "0" : entry.Limit.ToString();
        }

        public WatchlistEntry Entry { get; }
        public string Id => Entry.Id;
        public string DisplayLabel => Entry.DisplayLabel;
        public IReadOnlyList<RedditSort> SortOptions => AllSorts;

        public RedditSort Sort
        {
            get => Entry.Sort;
            set
            {
                if (Entry.Sort != value)
                {
                    Entry.Sort = value;
                    _onModified();
                }
            }
        }

        public bool Enabled
        {
            get => Entry.Enabled;
            set
            {
                if (Entry.Enabled != value)
                {
                    Entry.Enabled = value;
                    _onModified();
                }
            }
        }

        public string LimitInput
        {
            get => _limitInput;
            set
            {
                var next = value ?? string.Empty;
                if (_limitInput == next)
                    return;

                _limitInput = next;
                if (int.TryParse(next.Trim(), out var parsed))
                {
                    if (parsed <= 0)
                    {
                        Entry.IsUnlimited = true;
                        Entry.DeepSweep = true;
                    }
                    else
                    {
                        Entry.IsUnlimited = false;
                        Entry.DeepSweep = false;
                        Entry.Limit = Math.Clamp(parsed, 1, 100000);
                    }
                    _onModified();
                }
            }
        }

        public string LastSyncText => Entry.LastSyncedUtc is { } dt
            ? $"{dt.ToLocalTime():g} ({Entry.LastMediaFound} media)"
            : "Never";
    }

    private readonly WatchlistStore _store;
    private readonly ObservableCollection<WatchlistRowViewModel> _rows = [];
    private bool _isDirty;

    public bool SyncRequested { get; private set; }
    public string? SingleSyncEntryId { get; private set; }

    public WatchlistWindow(WatchlistStore store)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _store = store;
        foreach (var entry in _store.Load())
            _rows.Add(new WatchlistRowViewModel(entry, MarkDirty));

        WatchlistBox.ItemsSource = _rows;
        Closing += (_, _) => FlushSaveIfDirty();
    }

    private void MarkDirty() => _isDirty = true;

    private void AddEntry_Click(object sender, RoutedEventArgs e)
    {
        var raw = AddTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var isUser = AddKindCombo.SelectedIndex == 1;
        var mode = isUser ? SourceMode.User : SourceMode.Subreddit;
        var normalized = isUser
            ? RedditUrlParser.NormalizeUsername(raw)
            : RedditUrlParser.NormalizeSubreddit(raw);

        if (string.IsNullOrWhiteSpace(normalized))
            return;

        var parsedLimit = int.TryParse(AddLimitBox.Text.Trim(), out var lim) ? lim : 100;
        var isUnlimited = parsedLimit <= 0;

        if (_rows.Any(r => r.Entry.SourceMode == mode && r.Entry.Target.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            AddTargetBox.Clear();
            return;
        }

        var entry = new WatchlistEntry
        {
            SourceMode = mode,
            Target = normalized,
            Sort = RedditSort.New,
            Limit = isUnlimited ? 100 : Math.Clamp(parsedLimit, 1, 100000),
            IsUnlimited = isUnlimited,
            DeepSweep = isUnlimited,
            Enabled = true
        };

        _rows.Add(new WatchlistRowViewModel(entry, MarkDirty));
        _isDirty = true;
        FlushSaveIfDirty();
        AddTargetBox.Clear();
    }

    private void SyncSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            FlushSaveIfDirty();
            SyncRequested = true;
            SingleSyncEntryId = id;
            DialogResult = true;
            Close();
        }
    }

    private void RemoveEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            var target = _rows.FirstOrDefault(r => r.Id == id);
            if (target is not null)
            {
                _rows.Remove(target);
                _isDirty = true;
                FlushSaveIfDirty();
            }
        }
    }

    private void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        FlushSaveIfDirty();
        SyncRequested = true;
        SingleSyncEntryId = null;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        FlushSaveIfDirty();
        DialogResult = false;
        Close();
    }

    private void FlushSaveIfDirty()
    {
        if (!_isDirty)
            return;

        _isDirty = false;
        _ = _store.SaveAsync(_rows.Select(r => r.Entry));
    }
}
