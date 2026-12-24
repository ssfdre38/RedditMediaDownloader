using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Views;

public partial class WatchlistWindow : Window
{
    public sealed class WatchlistRowViewModel
    {
        public WatchlistRowViewModel(WatchlistEntry entry) => Entry = entry;

        public WatchlistEntry Entry { get; }
        public string Id => Entry.Id;
        public string DisplayLabel => Entry.DisplayLabel;
        public RedditSort Sort => Entry.Sort;
        public bool Enabled { get => Entry.Enabled; set => Entry.Enabled = value; }
        public string LimitText => Entry.IsUnlimited ? "Unlimited" : Entry.Limit.ToString("N0");
        public string LastSyncText => Entry.LastSyncedUtc is { } dt
            ? $"{dt.ToLocalTime():g} ({Entry.LastMediaFound} media)"
            : "Never";
    }

    private readonly WatchlistStore _store;
    private readonly ObservableCollection<WatchlistRowViewModel> _rows = [];

    public bool SyncRequested { get; private set; }

    public WatchlistWindow(WatchlistStore store)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _store = store;
        foreach (var entry in _store.Load())
            _rows.Add(new WatchlistRowViewModel(entry));

        WatchlistBox.ItemsSource = _rows;
        Closing += (_, _) => SaveAll();
    }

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

        _rows.Add(new WatchlistRowViewModel(entry));
        SaveAll();
        AddTargetBox.Clear();
    }

    private void RemoveEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            var target = _rows.FirstOrDefault(r => r.Id == id);
            if (target is not null)
            {
                _rows.Remove(target);
                SaveAll();
            }
        }
    }

    private void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        SyncRequested = true;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        SaveAll();
        DialogResult = false;
        Close();
    }

    private void SaveAll()
    {
        _store.Save(_rows.Select(r => r.Entry));
    }
}
