using Avalonia.Controls;
using Avalonia.Labs.Gif;
using Avalonia.Styling;

namespace Pact.App.Avalonia.Views;

/// <summary>Displays the shared PACT:> busy indicator while keeping its prompt stationary.</summary>
internal sealed partial class MissionControlLoader : UserControl
{
	public MissionControlLoader()
	{
		InitializeComponent();
		if (OperatingSystem.IsLinux())
		{
			// The GIF compositor can expose stale pixels on software-rendered XWayland.
			Content = new Image { Source = AppIcon.Value, Width = 96, Height = 96 };
			return;
		}
		ActualThemeVariantChanged += (_, _) => UpdateAnimationSource();
		UpdateAnimationSource();
	}

	private static readonly Lazy<global::Avalonia.Media.Imaging.Bitmap> AppIcon = new(LoadIcon);

	private static global::Avalonia.Media.Imaging.Bitmap LoadIcon()
	{
		using var stream = global::Avalonia.Platform.AssetLoader.Open(new Uri("avares://Pact.App.Avalonia/Assets/AppIcon.png"));
		return new global::Avalonia.Media.Imaging.Bitmap(stream);
	}

	private void UpdateAnimationSource()
	{
		var gifVariant = ActualThemeVariant == ThemeVariant.Dark ? "darktheme" : "lighttheme";

		Animation.Source = GifStreamSource.FromUriString(
			$"avares://Pact.App.Avalonia/Assets/MissionControlLoader_transparent_{gifVariant}.gif");
	}
}
