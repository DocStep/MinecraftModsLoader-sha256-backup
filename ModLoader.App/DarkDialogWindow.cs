using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ModLoader.App;

public sealed class DarkDialogWindow : Window
{
    public DarkDialogWindow()
    {
        DarkTitleBar.Attach(this);
        using var iconStream = AssetLoader.Open(new Uri("avares://ModLoader/Assets/icon.ico"));
        Icon = new WindowIcon(iconStream);
    }
}
