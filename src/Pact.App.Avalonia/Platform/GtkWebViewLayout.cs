using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Pact.App.Avalonia.Platform;

/// <summary>Keep GTK children drawing inside Avalonia's X11 host on XWayland.</summary>
internal static partial class GtkWebViewLayout
{
	// With X input focus on the parent, keys follow the pointer. A quick action
	// leaves the pointer over its button even after xterm has focused its textarea.
	internal static void FocusTerminal(NativeWebView view)
	{
		if (view.IsEffectivelyVisible && TopLevel.GetTopLevel(view) is Window window)
		{
			MoveFocus(view, window, toTerminal: true);
		}
	}

	internal static bool HasInputFocus(NativeWebView view)
	{
		if (!view.IsEffectivelyVisible || view.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } child)
		{
			return false;
		}
		var display = GetDisplay();
		if (display == 0)
		{
			return false;
		}
		_ = GetInputFocus(GetXDisplay(display), out var current, out _);
		return current != 0 && current == child.Handle;
	}

	internal static void AttachTerminalFocus(NativeWebView view)
	{
		Window? owner = null;
		void Release(object? sender, PointerPressedEventArgs args)
		{
			if (owner is not null)
			{
				MoveFocus(view, owner, toTerminal: false);
			}
		}

		// Avalonia 12 can report a visual root other than the owning Window.
		// Resolve the same top level as FocusTerminal and retain it until detach.
		view.AttachedToVisualTree += (_, _) =>
		{
			owner = TopLevel.GetTopLevel(view) as Window;
			owner?.AddHandler(InputElement.PointerPressedEvent, Release, RoutingStrategies.Tunnel, true);
		};
		view.DetachedFromVisualTree += (_, _) =>
		{
			owner?.RemoveHandler(InputElement.PointerPressedEvent, Release);
			owner = null;
		};
	}

	private static void MoveFocus(NativeWebView view, Window window, bool toTerminal)
	{
		if (view.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } child
			|| window.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } parent)
		{
			return;
		}
		var display = GetDisplay();
		if (display == 0 || Lookup(display, child.Handle) == 0)
		{
			return;
		}
		var xDisplay = GetXDisplay(display);
		_ = GetInputFocus(xDisplay, out var current, out _);
		// Never take focus from another application, modal dialog or popup.
		if (current == (toTerminal ? parent.Handle : child.Handle))
		{
			// A tab can be unmapped before X processes the request (BadMatch).
			TrapErrors(display);
			_ = SetInputFocus(xDisplay, toTerminal ? child.Handle : parent.Handle, 2, 0);
			IgnoreTrappedErrors(display);
			_ = Flush(xDisplay);
		}
	}

	internal static void Attach(NativeWebView view)
	{
		// The embedded child has no window manager to acknowledge GTK frame
		// requests. Disable the handshake before the first frame on XWayland.
		view.AdapterCreated += (_, _) =>
		{
			if (view.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle)
			{
				var display = GetDisplay();
				var window = display == 0 ? 0 : Lookup(display, handle.Handle);
				if (window != 0)
				{
					SetSync(window, 0);
				}
			}
		};
		// GTK may attach at its default 200x200 after the first arrange.
		// Trigger a layout pass once the document has loaded.
		view.NavigationCompleted += (_, args) =>
		{
			if (args.IsSuccess)
			{
				view.Margin = new global::Avalonia.Thickness(0, 0, 1, 0);
				Dispatcher.UIThread.Post(() => view.Margin = default, DispatcherPriority.Background);
			}
		};
	}

	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_display_get_default")]
	private static partial nint GetDisplay();
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_window_lookup_for_display")]
	private static partial nint Lookup(nint display, nint id);
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_window_set_frame_sync_enabled")]
	private static partial void SetSync(nint window, int enabled);
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_display_get_xdisplay")]
	private static partial nint GetXDisplay(nint display);
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_display_error_trap_push")]
	private static partial void TrapErrors(nint display);
	[LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_display_error_trap_pop_ignored")]
	private static partial void IgnoreTrappedErrors(nint display);
	[LibraryImport("libX11.so.6", EntryPoint = "XGetInputFocus")]
	private static partial int GetInputFocus(nint display, out nint window, out int revert);
	[LibraryImport("libX11.so.6", EntryPoint = "XSetInputFocus")]
	private static partial int SetInputFocus(nint display, nint window, int revert, nint time);
	[LibraryImport("libX11.so.6", EntryPoint = "XFlush")]
	private static partial int Flush(nint display);
}
