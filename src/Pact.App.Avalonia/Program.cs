using System.Runtime.InteropServices;
using Avalonia;
using Pact.App.Avalonia.Diagnostics;
using Pact.Infrastructure.Storage;

namespace Pact.App.Avalonia;

internal static partial class Program
{
	// GTK can replace WAYLAND_DISPLAY with a sentinel when hosting X11 windows.
	internal static string? DesktopWaylandDisplay { get; private set; }

	[STAThread]
	public static int Main(string[] args)
	{
		DesktopWaylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
#if WINDOWS
		// COM appends -Embedding to the notification toolkit's registered launch command.
		if (args.Contains("-ToastActivated", StringComparer.Ordinal))
		{
			return Task.Run(Platform.WindowsNotificationActivation.ForwardActivation).GetAwaiter().GetResult();
		}
#endif
		var options = AppLaunchOptions.Parse(args);
		var profile = options.Profile;
		var probeRunner = EngineProbeRunner.TryCreate(
			options.EngineProbeOutputPath,
			profile);
		if (!AppDataProcessLease.TryAcquire(profile.RootDirectory, out var lease))
		{
			var message = AppProfileDefaults.DataRootInUseMessage(profile);
			if (OperatingSystem.IsWindows())
			{
				_ = MessageBoxW(IntPtr.Zero, message, AppProfileDefaults.ProductTitle, 0x30);
			}
			else
			{
				Console.Error.WriteLine(message);
			}
			return 2;
		}

		AppBootstrap bootstrap = new(options, lease!, probeRunner);
		App.Bootstrap = bootstrap;
		try
		{
			return BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
		}
		catch (Exception exception)
		{
			AppLog.AppendAsync(profile.RootDirectory, "Startup failed", exception)
				.GetAwaiter().GetResult();
			return 1;
		}
		finally
		{
			try
			{
				bootstrap.Dispose();
			}
			catch (Exception exception)
			{
				AppLog.AppendAsync(profile.RootDirectory, "Shutdown failed", exception)
					.GetAwaiter().GetResult();
			}
		}
	}

	public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
		.UsePlatformDetect()
		.LogToTrace();

	[LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
	private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
