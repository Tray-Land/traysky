using System;
using System.Collections.Generic;
using Traysky.ViewModels.Items;

namespace Traysky.Services;

public sealed record ImageViewerRequest(IReadOnlyList<EmbedImage> Images, int StartIndex);

/// <summary>
/// Lets any control ask the shell to show a post's images over the popup instead of
/// launching the browser. <see cref="Pages.ShellPage"/> owns the overlay and is the
/// only subscriber; this just decouples <see cref="Controls.EmbedPresenter"/> from it.
/// </summary>
public static class ImageViewerService
{
    public static event EventHandler<ImageViewerRequest>? ImageRequested;

    public static void Show(IReadOnlyList<EmbedImage> images, int startIndex) =>
        ImageRequested?.Invoke(null, new ImageViewerRequest(images, startIndex));
}
