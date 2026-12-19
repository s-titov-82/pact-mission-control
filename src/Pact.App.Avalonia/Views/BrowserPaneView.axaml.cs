using Avalonia.Controls;
using Pact.App.Avalonia.Diagnostics;
using Pact.App.Avalonia.Lifecycle;
using Pact.App.Avalonia.Platform;
using Pact.App.Avalonia.Web;
using Pact.Core.Presentation;
using Pact.Presentation.ViewModels;

namespace Pact.App.Avalonia.Views;

// A Grid attaches its children even when hidden. A templated UserControl delays
// attaching the WebView host until the browser pane is presented for the first time.
internal sealed partial class BrowserPaneView : Grid
{
	public BrowserPaneView()
	{
		InitializeComponent();
		Factory = new AvaloniaWebPageHostFactory(BrowserHost);
	}
	public IWebPageHostFactory Factory { get; }
	internal bool HasNativeInputFocus => OperatingSystem.IsLinux()
		&& BrowserHost.Children.OfType<NativeWebView>().Any(GtkWebViewLayout.HasInputFocus);
	public WebPageViewModel? Page
	{
		get => DataContext as WebPageViewModel;
		set => DataContext = value;
	}

	internal bool IsLoadingSurfaceVisible => LoadingSurface.IsVisible;

	internal void ConfigureEnvironment(string userDataFolder, string? profileName) =>
		((AvaloniaWebPageHostFactory)Factory).ConfigureEnvironment(userDataFolder, profileName);

	internal void ConfigureDiagnosticSink(Action<WebViewDiagnosticEntry> diagnosticSink) =>
		((AvaloniaWebPageHostFactory)Factory).ConfigureDiagnosticSink(diagnosticSink);

	internal void ConfigureNativeInteraction(Action<string>? notify) =>
		((AvaloniaWebPageHostFactory)Factory).NativeInteraction = notify;

	internal void ConfigureProfileHousekeeping(WebViewProfileHousekeeping profileHousekeeping) =>
		((AvaloniaWebPageHostFactory)Factory).ConfigureProfileHousekeeping(profileHousekeeping);

	internal void ConfigureLifecycle(
		ObservedTaskGroup eventTasks,
		IUiTaskDispatcher uiTaskDispatcher) =>
		((AvaloniaWebPageHostFactory)Factory).ConfigureLifecycle(
			eventTasks,
			uiTaskDispatcher);
}
