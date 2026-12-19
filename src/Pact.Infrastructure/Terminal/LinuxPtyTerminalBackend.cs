using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Pact.Core.Terminal;

namespace Pact.Infrastructure.Terminal;

/// <summary>Hosts a Linux process in its own session with a controlling Unix pseudo-terminal.</summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxPtyTerminalBackend : ITerminalBackend
{
	private readonly string? _waylandDisplay;

	/// <summary>Inherit the launching desktop's Wayland socket for native clipboard clients.</summary>
	public LinuxPtyTerminalBackend() : this(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) { }

	/// <summary>Use the desktop socket captured before GTK initialization, or null for X11 only.</summary>
	public LinuxPtyTerminalBackend(string? waylandDisplay)
	{
		_waylandDisplay = waylandDisplay;
	}

	private const int Interrupted = 4;
	private const int TerminalClosed = 5;
	private const int WouldBlock = 11;
	private readonly object _gate = new();
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213",
		Justification = "Writers can still be releasing after stop. No WaitHandle is allocated.")]
	private readonly SemaphoreSlim _writes = new(1, 1);
	private SafeFileHandle? _master;
	private Process? _process;
	private bool _stopped;

	/// <inheritdoc />
	public bool HasChildExited
	{
		get
		{
			lock (_gate)
			{
				return _stopped || _process?.HasExited == true;
			}
		}
	}

	/// <inheritdoc />
	public Task<TerminalSession> StartAsync(TerminalStartOptions options, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(options.CommandLine);
		cancellationToken.ThrowIfCancellationRequested();
		lock (_gate)
		{
			if (_master != null || _stopped)
			{
				throw new InvalidOperationException("The terminal has already been used.");
			}
			// Open the master with O_RDWR | O_NOCTTY | O_NONBLOCK | O_CLOEXEC.
			var fd = OpenMaster(2 | 0x100 | 0x800 | 0x80000);
			ThrowIfFailed(fd);
			_master = new SafeFileHandle(fd, ownsHandle: true);
			try
			{
				var master = _master;
				ThrowIfFailed(Grant(master));
				ThrowIfFailed(Unlock(master));
				ThrowIfFailed(GetNumber(master, 0x80045430, out var number));
				Resize(master, options.Columns, options.Rows);
				// Perform the descriptor setup outside the managed process. The
				// slave becomes stdin/out/err and setsid makes it the controlling tty.
				ProcessStartInfo start = new("/bin/sh")
				{
					UseShellExecute = false,
					WorkingDirectory = options.WorkingDirectory,
					ArgumentList =
					{
						"-c", "exec /usr/bin/setsid --ctty /bin/bash -c \"$1\" <>\"$2\" >&0 2>&0",
						"pact", options.CommandLine, FormattableString.Invariant($"/dev/pts/{number}")
					}
				};
				start.Environment["TERM"] = "xterm-256color";
				if (_waylandDisplay is null)
				{
					start.Environment.Remove("WAYLAND_DISPLAY");
				}
				else
				{
					start.Environment["WAYLAND_DISPLAY"] = _waylandDisplay;
				}
				start.Environment["COLORTERM"] = "truecolor";
				if (options.EnvironmentVariables != null)
				{
					foreach (var pair in options.EnvironmentVariables)
					{
						start.Environment[pair.Key] = pair.Value;
					}
				}
				_process = Process.Start(start) ?? throw new InvalidOperationException("Could not start terminal.");
				return Task.FromResult(new TerminalSession(Guid.NewGuid().ToString("N"), _process.Id, options.Columns, options.Rows));
			}
			catch
			{
				_master.Dispose();
				_master = null;
				throw;
			}
		}
	}

	/// <inheritdoc />
	public async Task WriteAsync(byte[] input, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(input);
		await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await WriteBufferAsync(input, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_writes.Release();
		}
	}

	private async Task WriteBufferAsync(byte[] input, CancellationToken cancellationToken)
	{
		var offset = 0;
		while (offset < input.Length)
		{
			cancellationToken.ThrowIfCancellationRequested();
			lock (_gate)
			{
				if (_stopped || _process?.HasExited == true)
				{
					return;
				}
				var count = WriteChunk(Master, input.AsSpan(offset));
				if (count < 0 && Marshal.GetLastPInvokeError() == TerminalClosed)
				{
					return;
				}
				if (count > 0)
				{
					offset += count;
					continue;
				}
			}
			await Task.Delay(10, cancellationToken).ConfigureAwait(false);
		}
	}

	private SafeFileHandle Master => _master ?? throw new InvalidOperationException("No live terminal.");

	private static unsafe int WriteChunk(SafeFileHandle master, ReadOnlySpan<byte> bytes)
	{
		fixed (byte* buffer = bytes)
		{
			var count = (int)Write(master, buffer, (nuint)bytes.Length);
			if (count < 0 && Marshal.GetLastPInvokeError() is not (Interrupted or WouldBlock or TerminalClosed))
			{
				ThrowIfFailed(count);
			}
			return count;
		}
	}

	/// <inheritdoc />
	public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		lock (_gate)
		{
			Resize(Master, columns, rows);
		}
		return Task.CompletedTask;
	}

	private static void Resize(SafeFileHandle master, int columns, int rows)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
		WindowSize size = new() { Rows = checked((ushort)rows), Columns = checked((ushort)columns) };
		ThrowIfFailed(SetSize(master, 0x5414, ref size));
	}

	/// <inheritdoc />
	public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken)
	{
		var buffer = new byte[16384];
		while (!cancellationToken.IsCancellationRequested)
		{
			int count;
			lock (_gate)
			{
				if (_stopped)
				{
					yield break;
				}
				// Sample before reading so the final bytes are drained even after exit.
				var exited = _process?.HasExited == true;
				count = (int)Read(Master, buffer, (nuint)buffer.Length);
				if (count < 0)
				{
					var error = Marshal.GetLastPInvokeError();
					if (error == TerminalClosed || (error == WouldBlock && exited))
					{
						yield break;
					}
					if (error is not (Interrupted or WouldBlock))
					{
						throw new Win32Exception(error);
					}
				}
			}
			if (count == 0)
			{
				yield break;
			}
			if (count > 0)
			{
				yield return buffer[..count];
			}
			else
			{
				await Task.Delay(15, cancellationToken).ConfigureAwait(false);
			}
		}
	}

	/// <inheritdoc />
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		Process? child;
		SafeFileHandle? master;
		lock (_gate)
		{
			if (_stopped)
			{
				return;
			}
			_stopped = true;
			child = _process;
			_process = null;
			master = _master;
			_master = null;
		}
		// Closing the master sends SIGHUP and can orphan descendants before Kill enumerates them.
		using (master)
		using (child)
		{
			if (child is { HasExited: false })
			{
				try
				{
					child.Kill(entireProcessTree: true);
				}
				catch (InvalidOperationException) when (child.HasExited)
				{
					// The leader exited independently.
				}
				await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
			}
		}
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

	private static void ThrowIfFailed(int result)
	{
		if (result < 0)
		{
			throw new Win32Exception(Marshal.GetLastPInvokeError());
		}
	}

	[StructLayout(LayoutKind.Sequential, Size = 8)]
	private struct WindowSize
	{
		internal ushort Rows;
		internal ushort Columns;
	}

	[LibraryImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
	private static partial int OpenMaster(int flags);

	[LibraryImport("libc", EntryPoint = "grantpt", SetLastError = true)]
	private static partial int Grant(SafeFileHandle master);

	[LibraryImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
	private static partial int Unlock(SafeFileHandle master);

	[LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
	private static partial int GetNumber(SafeFileHandle master, nuint request, out int number);

	[LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
	private static partial int SetSize(SafeFileHandle master, nuint request, ref WindowSize size);

	[LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
	private static partial nint Read(SafeFileHandle master, [Out] byte[] bytes, nuint length);

	[LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
	private static unsafe partial nint Write(SafeFileHandle master, byte* bytes, nuint length);
}
