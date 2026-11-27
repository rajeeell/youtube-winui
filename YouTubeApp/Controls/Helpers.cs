using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Windows.Foundation;
using YouTubeApp.Models;

namespace YouTubeApp.Controls;

/// <summary>Lays out its children at a fixed aspect ratio (16:9 by default) of the available width.</summary>
public partial class AspectPanel : Panel
{
    public double Ratio { get; set; } = 16.0 / 9.0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 320 : availableSize.Width;
        var size = new Size(w, w / Ratio);
        foreach (var c in Children) c.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rect = new Rect(0, 0, finalSize.Width, finalSize.Width / Ratio);
        foreach (var c in Children) c.Arrange(rect);
        return new Size(finalSize.Width, rect.Height);
    }
}

/// <summary>Picks the right template for videos / channels / playlists.</summary>
public partial class CardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Video { get; set; }
    public DataTemplate? Channel { get; set; }
    public DataTemplate? Playlist { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        VideoItem => Video,
        ChannelItem => Channel,
        PlaylistCardItem => Playlist,
        _ => Video,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// <summary>Seconds → "1:23" for the seek bar tooltip.</summary>
public partial class TimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is double d ? Services.Fmt.Duration(TimeSpan.FromSeconds(Math.Max(0, d))) : "";

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
