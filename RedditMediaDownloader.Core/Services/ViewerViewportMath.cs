namespace RedditMediaDownloader.Core.Services;

public enum ViewerFitMode
{
    FitScreen,
    ActualPixels,
    FitWidth,
    FitHeight
}

public readonly record struct ExifOrientationTransform(int RotationDegrees, bool FlipHorizontal, bool FlipVertical)
{
    public bool IsIdentity => RotationDegrees == 0 && !FlipHorizontal && !FlipVertical;
}

public readonly record struct MinimapViewportRect(double Left, double Top, double Width, double Height, bool IsVisible);

/// <summary>
/// Pure, deterministic viewport math and media format utilities for the built-in viewer.
/// </summary>
public static class ViewerViewportMath
{
    public const double MinScale = 0.05;
    public const double MaxScale = 16.0;

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".webp", ".tif", ".tiff", ".avif", ".heic", ".heif", ".ico"
    };

    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mov", ".m4v", ".mkv"
    };

    public static bool IsSupportedLocalImageExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && SupportedImageExtensions.Contains(extension);

    public static bool IsSupportedLocalVideoExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && SupportedVideoExtensions.Contains(extension);

    public static int NormalizeRotation(int degrees)
    {
        var mod = degrees % 360;
        if (mod < 0) mod += 360;
        return mod;
    }

    public static (double Width, double Height) GetEffectiveDimensions(double imageWidth, double imageHeight, int rotationDegrees)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
            return (0, 0);

        var rot = NormalizeRotation(rotationDegrees);
        return rot is 90 or 270
            ? (imageHeight, imageWidth)
            : (imageWidth, imageHeight);
    }

    public static double ComputeFitScale(
        double imageWidth,
        double imageHeight,
        double stageWidth,
        double stageHeight,
        int rotationDegrees,
        ViewerFitMode mode)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || stageWidth <= 0 || stageHeight <= 0)
            return 1.0;

        if (mode == ViewerFitMode.ActualPixels)
            return 1.0;

        var (effW, effH) = GetEffectiveDimensions(imageWidth, imageHeight, rotationDegrees);
        if (effW <= 0 || effH <= 0)
            return 1.0;

        var scaleX = stageWidth / effW;
        var scaleY = stageHeight / effH;

        var raw = mode switch
        {
            ViewerFitMode.FitWidth => scaleX,
            ViewerFitMode.FitHeight => scaleY,
            _ => Math.Min(scaleX, scaleY)
        };

        return Math.Clamp(raw, MinScale, MaxScale);
    }

    /// <summary>
    /// Computes the new pan offset so the exact image pixel under the cursor remains stationary
    /// when zooming from currentScale to targetScale. Valid for any rotation/flip when the
    /// transform order is Flip -> Rotate -> Scale -> Translate around stage center.
    /// </summary>
    public static (double Scale, double PanX, double PanY) ComputeZoomToPoint(
        double currentScale,
        double targetScale,
        double panX,
        double panY,
        double cursorX,
        double cursorY,
        double stageWidth,
        double stageHeight)
    {
        var clampedTarget = Math.Clamp(targetScale, MinScale, MaxScale);
        if (currentScale <= 0 || stageWidth <= 0 || stageHeight <= 0)
            return (clampedTarget, panX, panY);

        var centerX = stageWidth / 2.0;
        var centerY = stageHeight / 2.0;
        var dx = cursorX - centerX - panX;
        var dy = cursorY - centerY - panY;
        var ratio = clampedTarget / currentScale;

        var newPanX = panX - dx * (ratio - 1.0);
        var newPanY = panY - dy * (ratio - 1.0);
        return (clampedTarget, newPanX, newPanY);
    }

    /// <summary>
    /// Clamps pan so the image can be dragged cleanly to every edge/corner without ever getting lost off-screen.
    /// Axes where the scaled image fits within the stage snap cleanly to 0 (centered).
    /// </summary>
    public static (double PanX, double PanY) ClampPan(
        double panX,
        double panY,
        double imageWidth,
        double imageHeight,
        int rotationDegrees,
        double scale,
        double stageWidth,
        double stageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || stageWidth <= 0 || stageHeight <= 0 || scale <= 0)
            return (0, 0);

        var (effW, effH) = GetEffectiveDimensions(imageWidth, imageHeight, rotationDegrees);
        var renderedW = effW * scale;
        var renderedH = effH * scale;

        var clampedX = renderedW <= stageWidth
            ? 0.0
            : Math.Clamp(panX, -(renderedW - stageWidth) / 2.0, (renderedW - stageWidth) / 2.0);

        var clampedY = renderedH <= stageHeight
            ? 0.0
            : Math.Clamp(panY, -(renderedH - stageHeight) / 2.0, (renderedH - stageHeight) / 2.0);

        return (clampedX, clampedY);
    }

    /// <summary>
    /// Computes the viewport indicator rectangle inside a zoom minimap thumbnail.
    /// Returns IsVisible = false when the entire image already fits inside the stage.
    /// </summary>
    public static MinimapViewportRect ComputeMinimapRect(
        double panX,
        double panY,
        double imageWidth,
        double imageHeight,
        int rotationDegrees,
        double scale,
        double stageWidth,
        double stageHeight,
        double minimapWidth,
        double minimapHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || stageWidth <= 0 || stageHeight <= 0 || scale <= 0 || minimapWidth <= 0 || minimapHeight <= 0)
            return new MinimapViewportRect(0, 0, 0, 0, false);

        var (effW, effH) = GetEffectiveDimensions(imageWidth, imageHeight, rotationDegrees);
        var renderedW = effW * scale;
        var renderedH = effH * scale;

        if (renderedW <= stageWidth + 2 && renderedH <= stageHeight + 2)
            return new MinimapViewportRect(0, 0, minimapWidth, minimapHeight, false);

        var visFracW = Math.Clamp(stageWidth / renderedW, 0.05, 1.0);
        var visFracH = Math.Clamp(stageHeight / renderedH, 0.05, 1.0);

        // Top-left of stage in rendered-image coordinates (0..renderedW)
        var leftInImg = (renderedW - stageWidth) / 2.0 - panX;
        var topInImg = (renderedH - stageHeight) / 2.0 - panY;

        var leftFrac = renderedW > stageWidth ? Math.Clamp(leftInImg / renderedW, 0.0, 1.0 - visFracW) : 0.0;
        var topFrac = renderedH > stageHeight ? Math.Clamp(topInImg / renderedH, 0.0, 1.0 - visFracH) : 0.0;

        return new MinimapViewportRect(
            Left: leftFrac * minimapWidth,
            Top: topFrac * minimapHeight,
            Width: visFracW * minimapWidth,
            Height: visFracH * minimapHeight,
            IsVisible: true);
    }

    /// <summary>
    /// Translates an EXIF Orientation tag (1..8) into flips (applied first) and clockwise rotation (applied second)
    /// to restore the image upright in screen coordinates (+X right, +Y down).
    /// </summary>
    public static ExifOrientationTransform ResolveExifTransform(ushort orientation) => orientation switch
    {
        2 => new ExifOrientationTransform(0, FlipHorizontal: true, FlipVertical: false),
        3 => new ExifOrientationTransform(180, FlipHorizontal: false, FlipVertical: false),
        4 => new ExifOrientationTransform(0, FlipHorizontal: false, FlipVertical: true),
        5 => new ExifOrientationTransform(270, FlipHorizontal: true, FlipVertical: false),
        6 => new ExifOrientationTransform(90, FlipHorizontal: false, FlipVertical: false),
        7 => new ExifOrientationTransform(90, FlipHorizontal: true, FlipVertical: false),
        8 => new ExifOrientationTransform(270, FlipHorizontal: false, FlipVertical: false),
        _ => new ExifOrientationTransform(0, FlipHorizontal: false, FlipVertical: false)
    };

    /// <summary>
    /// Computes an inclusive [Start, End] index window around currentIndex for bounded filmstrip rendering.
    /// </summary>
    public static (int Start, int End) GetFilmstripWindowRange(int totalCount, int currentIndex, int maxItems = 41)
    {
        if (totalCount <= 0)
            return (0, -1);

        maxItems = Math.Max(1, maxItems);
        if (totalCount <= maxItems)
            return (0, totalCount - 1);

        var clamped = Math.Clamp(currentIndex, 0, totalCount - 1);
        var half = maxItems / 2;
        var start = clamped - half;
        var end = start + maxItems - 1;

        if (start < 0)
        {
            start = 0;
            end = maxItems - 1;
        }
        else if (end >= totalCount)
        {
            end = totalCount - 1;
            start = Math.Max(0, end - maxItems + 1);
        }

        return (start, end);
    }
}
