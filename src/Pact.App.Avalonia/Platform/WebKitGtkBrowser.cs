using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Pact.App.Avalonia.Platform;

/// <summary>Configures WebKitGTK 4.1 browser storage and reads the site's native favicon.</summary>
internal static partial class WebKitGtkBrowser
{
	private const string WebKit = "libwebkit2gtk-4.1.so.0";
	private const string GObject = "libgobject-2.0.so.0";
	private const string Cairo = "libcairo.so.2";
	private const int SqliteCookieStorage = 1;

	internal static void Configure(NativeWebView view, string root)
	{
		if (!OperatingSystem.IsLinux())
		{
			return;
		}
		Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		view.EnvironmentRequested += (_, args) =>
		{
			if (args is GtkWebViewEnvironmentRequestedEventArgs gtk)
			{
				gtk.EphemeralDataManager = false;
				gtk.BaseDataDirectory = Path.Combine(root, "Data");
				gtk.BaseCacheDirectory = Path.Combine(root, "Cache");
			}
		};
		view.AdapterCreated += (_, _) =>
		{
			if (view.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle gtk || gtk.WebKitWebView == 0)
			{
				return;
			}
			var context = GetContext(gtk.WebKitWebView);
			// A shared context must be configured only once, before its first navigation.
			if (GetFaviconDirectory(context) == 0)
			{
				SetCookieStorage(GetCookieManager(context), Path.Combine(root, "Cookies.sqlite"), SqliteCookieStorage);
				SetFaviconDirectory(context, Path.Combine(root, "Favicons"));
			}
		};
	}

	private sealed record IconObserver(Action<byte[]?> Publish, int Limit);

	internal static unsafe void ObserveIcon(nint view, Action<byte[]?> publish, int limit)
	{
		if (view == 0)
		{
			return;
		}
		var state = GCHandle.Alloc(new IconObserver(publish, limit));
		if (Connect(view, "notify::favicon", &Changed, GCHandle.ToIntPtr(state), &Released, 0) == 0)
		{
			state.Free();
		}
	}

	[UnmanagedCallersOnly]
	private static void Released(nint data, nint closure) => GCHandle.FromIntPtr(data).Free();

	[UnmanagedCallersOnly]
	private static void Changed(nint view, nint property, nint data)
	{
		try
		{
			var observer = (IconObserver)GCHandle.FromIntPtr(data).Target!;
			var surface = GetFavicon(view);
			// WebKit owns the borrowed Cairo surface. Copy it before leaving this callback.
			var png = surface == 0 ? null : Thumbnail(surface, observer.Limit);
			Dispatcher.UIThread.Post(() => observer.Publish(png));
		}
		catch (Exception ex)
		{
			// No managed exception may escape a GTK signal handler.
			System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
		}
	}

	private static byte[]? Thumbnail(nint surface, int limit)
	{
		var width = Width(surface);
		var height = Height(surface);
		if (width is <= 0 or > 2048 || height is <= 0 or > 2048)
		{
			return null;
		}
		var source = FromSurface(surface, 0, 0, width, height);
		if (source == 0)
		{
			return null;
		}
		nint scaled = 0;
		nint bytes = 0;
		try
		{
			if (Math.Max(width, height) > 48)
			{
				const int bilinear = 2;
				var scale = 48d / Math.Max(width, height);
				scaled = Scale(source, Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)), bilinear);
				if (scaled == 0)
				{
					return null;
				}
			}
			if (Save(scaled != 0 ? scaled : source, out bytes, out var length, "png", 0, 0, 0) == 0
				|| bytes == 0 || length == 0 || length > (nuint)limit)
			{
				return null;
			}
			var png = new byte[(int)length];
			Marshal.Copy(bytes, png, 0, png.Length);
			return png;
		}
		finally
		{
			Free(bytes);
			if (scaled != 0)
			{
				Unref(scaled);
			}
			Unref(source);
		}
	}

	[LibraryImport(WebKit, EntryPoint = "webkit_web_view_get_context")]
	private static partial nint GetContext(nint view);
	[LibraryImport(WebKit, EntryPoint = "webkit_web_context_get_cookie_manager")]
	private static partial nint GetCookieManager(nint context);
	[LibraryImport(WebKit, EntryPoint = "webkit_cookie_manager_set_persistent_storage", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void SetCookieStorage(nint manager, string path, int storage);
	[LibraryImport(WebKit, EntryPoint = "webkit_web_context_get_favicon_database_directory")]
	private static partial nint GetFaviconDirectory(nint context);
	[LibraryImport(WebKit, EntryPoint = "webkit_web_context_set_favicon_database_directory", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void SetFaviconDirectory(nint context, string path);
	[LibraryImport(WebKit, EntryPoint = "webkit_web_view_get_favicon")]
	private static partial nint GetFavicon(nint view);
	[LibraryImport(GObject, EntryPoint = "g_signal_connect_data", StringMarshalling = StringMarshalling.Utf8)]
	private static unsafe partial nuint Connect(nint view, string signal, delegate* unmanaged<nint, nint, nint, void> callback,
		nint data, delegate* unmanaged<nint, nint, void> destroy, int flags);
	[LibraryImport(Cairo, EntryPoint = "cairo_image_surface_get_width")]
	private static partial int Width(nint surface);
	[LibraryImport(Cairo, EntryPoint = "cairo_image_surface_get_height")]
	private static partial int Height(nint surface);
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_pixbuf_get_from_surface")]
	private static partial nint FromSurface(nint surface, int x, int y, int width, int height);
	[LibraryImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_scale_simple")]
	private static partial nint Scale(nint source, int width, int height, int interpolation);
	[LibraryImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_save_to_bufferv", StringMarshalling = StringMarshalling.Utf8)]
	private static partial int Save(nint pixbuf, out nint bytes, out nuint length, string type, nint keys, nint values, nint error);
	[LibraryImport(GObject, EntryPoint = "g_object_unref")]
	private static partial void Unref(nint obj);
	[LibraryImport("libglib-2.0.so.0", EntryPoint = "g_free")]
	private static partial void Free(nint data);
}
