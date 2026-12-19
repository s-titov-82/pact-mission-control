using System.Text;
using Pact.Core.Terminal;
using Pact.Infrastructure.Terminal;

namespace Pact.Infrastructure.Tests.Terminal;

[TestFixture]
public sealed class LinuxPtyTerminalBackendTests
{
	[Test]
	public async Task StopTerminatesLiveDescendantIgnoringHangup()
	{
		if (!OperatingSystem.IsLinux())
		{
			Assert.Ignore("Requires Linux PTY support.");
			return;
		}
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var token = timeout.Token;
		await using var backend = new LinuxPtyTerminalBackend();
		await backend.StartAsync(new TerminalStartOptions(
			"trap '' HUP; sleep 60 & echo $!; wait", Environment.CurrentDirectory, 80, 24), token);
		var output = new StringBuilder();
		await foreach (var bytes in backend.ReadOutputAsync(token))
		{
			output.Append(Encoding.ASCII.GetString(bytes));
			if (output.ToString().Contains('\n', StringComparison.Ordinal))
			{
				break;
			}
		}
		using var child = System.Diagnostics.Process.GetProcessById(
			int.Parse(output.ToString(), System.Globalization.CultureInfo.InvariantCulture));
		// Neither process reads stdin. Stop while a large write and its successor are pending.
		var pending = backend.WriteAsync(new byte[262144], token);
		var queued = backend.WriteAsync("next"u8.ToArray(), token);
		await backend.StopAsync(token);
		await Task.WhenAll(pending, queued);
		await child.WaitForExitAsync(token);
		child.HasExited.ShouldBeTrue();
	}

	[Test]
	public async Task ConcurrentLargeWritesStayContiguous()
	{
		if (!OperatingSystem.IsLinux())
		{
			Assert.Ignore("Requires Linux PTY support.");
			return;
		}
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var token = timeout.Token;
		await using var backend = new LinuxPtyTerminalBackend();
		await backend.StartAsync(new TerminalStartOptions(
			"stty raw -echo; printf R; head -c 131072", Environment.CurrentDirectory, 80, 24), token);
		var output = new StringBuilder();
		var a = new string('A', 65536);
		var b = new string('B', 65536);
		Task? writes = null;
		await foreach (var bytes in backend.ReadOutputAsync(token))
		{
			output.Append(Encoding.ASCII.GetString(bytes));
			writes ??= Task.WhenAll(backend.WriteAsync(Encoding.ASCII.GetBytes(a), token),
				backend.WriteAsync(Encoding.ASCII.GetBytes(b), token));
		}
		await writes!;
		output.ToString().ShouldBe("R" + a + b);
	}

	[Test]
	public async Task ControllingTerminalAcceptsInputAndReportsResize()
	{
		if (!OperatingSystem.IsLinux())
		{
			Assert.Ignore("Requires Linux PTY support.");
			return;
		}

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var token = timeout.Token;
		await using var backend = new LinuxPtyTerminalBackend("wayland-test");
		await backend.StartAsync(new TerminalStartOptions(
			"test -t 1 && stty size && read -r line </dev/tty && echo \"$WAYLAND_DISPLAY:$PACT_TEST:$line\" && stty size",
			Environment.CurrentDirectory, 80, 24,
			new Dictionary<string, string> { ["PACT_TEST"] = "received" }), token);
		var output = new StringBuilder();
		var sent = false;
		await foreach (var bytes in backend.ReadOutputAsync(token))
		{
			output.Append(Encoding.UTF8.GetString(bytes));
			if (!sent && output.ToString().Contains("24 80", StringComparison.Ordinal))
			{
				await backend.ResizeAsync(100, 30, token);
				await backend.WriteAsync("hello\r"u8.ToArray(), token);
				sent = true;
			}
		}
		output.ToString().ShouldContain("wayland-test:received:hello\r\n30 100");
		await backend.StopAsync(token);
		backend.HasChildExited.ShouldBeTrue();
	}
}
