using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Pact.App.Avalonia.Platform;

/// <summary>Tracks the GTK display clipboard without reading its contents on ordinary clicks.</summary>
internal static partial class GtkClipboardChanges
{
	private static uint ChangeCount;
	private static bool Connected;

	internal static uint Sequence => Volatile.Read(ref ChangeCount);

	internal static unsafe bool TryConnect()
	{
		// WebKitGTK initializes the display and pumps GTK on the Avalonia UI thread.
		// Its display clipboard and the static callback live for the process lifetime.
		if (!OperatingSystem.IsLinux() || !Dispatcher.UIThread.CheckAccess())
		{
			return false;
		}
		if (Connected)
		{
			return true;
		}
		var display = GetDefaultDisplay();
		if (display != 0)
		{
			var clipboard = GetClipboard(display, InternAtom("CLIPBOARD"));
			Connected = clipboard != 0 && Connect(clipboard, "owner-change", &OnOwnerChanged, 0, 0, 0) != 0;
		}
		return Connected;
	}

	[UnmanagedCallersOnly]
	private static void OnOwnerChanged(nint clipboard, nint change, nint data) =>
		Interlocked.Increment(ref ChangeCount);

	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_display_get_default")]
	private static partial nint GetDefaultDisplay();

	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_atom_intern", StringMarshalling = StringMarshalling.Utf8)]
	private static partial nint InternAtom(string name, int onlyIfExists = 0);

	[LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_clipboard_get_for_display")]
	private static partial nint GetClipboard(nint display, nint selection);

	[LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data", StringMarshalling = StringMarshalling.Utf8)]
	private static unsafe partial nuint Connect(nint instance, string signal,
		delegate* unmanaged<nint, nint, nint, void> callback, nint data, nint destroy, int flags);
}
