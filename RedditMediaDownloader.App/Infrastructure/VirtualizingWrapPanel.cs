using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace RedditMediaDownloader.App.Infrastructure;

/// <summary>
/// High-performance virtualizing wrap panel for uniform media cards.
/// Only realizes the ~20-40 cards visible in the viewport regardless of whether the
/// Queue or Downloaded Library holds 500 or 50,000 items.
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(180.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(210.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private Size _extent = new(0, 0);
    private Size _viewport = new(0, 0);
    private Point _offset;
    private int _itemsPerRow = 1;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var itemCount = itemsControl?.Items.Count ?? 0;

        var cellW = Math.Max(40.0, ItemWidth);
        var cellH = Math.Max(40.0, ItemHeight);

        var viewportW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0 ? cellW * 4 : availableSize.Width;
        var viewportH = double.IsInfinity(availableSize.Height) || availableSize.Height <= 0 ? cellH * 3 : availableSize.Height;

        _itemsPerRow = Math.Max(1, (int)Math.Floor(viewportW / cellW));
        var totalRows = itemCount == 0 ? 0 : (int)Math.Ceiling(itemCount / (double)_itemsPerRow);

        UpdateScrollInfo(new Size(viewportW, viewportH), new Size(_itemsPerRow * cellW, totalRows * cellH));

        if (itemCount == 0)
        {
            CleanUpItems(0, -1);
            return new Size(0, 0);
        }

        // Realize visible rows + 1 buffer row above and below for silky scrolling
        var firstVisibleRow = Math.Max(0, (int)Math.Floor(_offset.Y / cellH) - 1);
        var lastVisibleRow = Math.Min(totalRows - 1, (int)Math.Floor((_offset.Y + viewportH) / cellH) + 1);

        var firstIndex = Math.Clamp(firstVisibleRow * _itemsPerRow, 0, itemCount - 1);
        var lastIndex = Math.Clamp((lastVisibleRow + 1) * _itemsPerRow - 1, firstIndex, itemCount - 1);

        // Touch InternalChildren first so ItemContainerGenerator is initialized by WPF
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null)
            return new Size(viewportW, Math.Min(viewportH, _extent.Height));

        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;

        using (generator.StartAt(startPos, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (var itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
            {
                var child = generator.GenerateNext(out var newlyRealized) as UIElement;
                if (child is null)
                    continue;

                if (newlyRealized)
                {
                    if (childIndex >= children.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);

                    generator.PrepareItemContainer(child);
                }

                child.Measure(new Size(cellW, cellH));
            }
        }

        CleanUpItems(firstIndex, lastIndex);

        return new Size(
            double.IsInfinity(availableSize.Width) ? _extent.Width : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? _extent.Height : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        if (generator is null)
            return finalSize;

        var cellW = Math.Max(40.0, ItemWidth);
        var cellH = Math.Max(40.0, ItemHeight);
        var cols = Math.Max(1, _itemsPerRow);

        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0)
                continue;

            var row = itemIndex / cols;
            var col = itemIndex % cols;
            var x = col * cellW - _offset.X;
            var y = row * cellH - _offset.Y;
            child.Arrange(new Rect(x, y, cellW, cellH));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                SetVerticalOffset(0);
                break;
        }

        base.OnItemsChanged(sender, args);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || _itemsPerRow <= 0)
            return;

        var cellH = Math.Max(40.0, ItemHeight);
        var row = index / _itemsPerRow;
        var itemTop = row * cellH;
        var itemBottom = itemTop + cellH;

        if (itemTop < _offset.Y)
            SetVerticalOffset(itemTop);
        else if (itemBottom > _offset.Y + _viewport.Height)
            SetVerticalOffset(itemBottom - _viewport.Height);
    }

    private void CleanUpItems(int minDesiredGenerated, int maxDesiredGenerated)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null)
            return;

        for (var i = children.Count - 1; i >= 0; i--)
        {
            var childGeneratorPos = new GeneratorPosition(i, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(childGeneratorPos);
            if (itemIndex < minDesiredGenerated || itemIndex > maxDesiredGenerated)
            {
                generator.Remove(childGeneratorPos, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        var changed = false;

        if (_viewport != viewport)
        {
            _viewport = viewport;
            changed = true;
        }

        if (_extent != extent)
        {
            _extent = extent;
            changed = true;
        }

        var maxOffsetY = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxOffsetY)
        {
            _offset.Y = maxOffsetY;
            changed = true;
        }

        if (changed)
            ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(_offset.Y - 48);
    public void LineDown() => SetVerticalOffset(_offset.Y + 48);
    public void LineLeft() => SetHorizontalOffset(_offset.X - 48);
    public void LineRight() => SetHorizontalOffset(_offset.X + 48);

    public void PageUp() => SetVerticalOffset(_offset.Y - Math.Max(ItemHeight, _viewport.Height - 40));
    public void PageDown() => SetVerticalOffset(_offset.Y + Math.Max(ItemHeight, _viewport.Height - 40));
    public void PageLeft() => SetHorizontalOffset(_offset.X - _viewport.Width);
    public void PageRight() => SetHorizontalOffset(_offset.X + _viewport.Width);

    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - 126);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + 126);
    public void MouseWheelLeft() => SetHorizontalOffset(_offset.X - 48);
    public void MouseWheelRight() => SetHorizontalOffset(_offset.X + 48);

    public void SetHorizontalOffset(double offset)
    {
        var clamped = Math.Clamp(offset, 0, Math.Max(0, _extent.Width - _viewport.Width));
        if (Math.Abs(clamped - _offset.X) < 0.01)
            return;

        _offset.X = clamped;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        var clamped = Math.Clamp(offset, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (Math.Abs(clamped - _offset.Y) < 0.01)
            return;

        _offset.Y = clamped;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is UIElement el && InternalChildren.Contains(el))
        {
            var generator = ItemContainerGenerator;
            var childIdx = InternalChildren.IndexOf(el);
            if (generator is not null && childIdx >= 0)
            {
                var itemIdx = generator.IndexFromGeneratorPosition(new GeneratorPosition(childIdx, 0));
                if (itemIdx >= 0)
                    BringIndexIntoView(itemIdx);
            }
        }
        return rectangle;
    }
}
