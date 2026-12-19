using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Pact.Infrastructure.Platform;

/// <summary>Runs only agy's read-only metadata commands, without a shell or interactive input.</summary>
internal static class AgyCli
{
	internal static string ResolveExecutable(string? executable)
	{
		var name = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		return executable is not null && Path.IsPathFullyQualified(executable)
			&& Path.GetFileName(executable).Equals(name, comparison) ? executable : name;
	}

	internal static async Task<string?> ReadAsync(string arguments, CancellationToken cancellationToken, string? executable = null)
	{
		cancellationToken.ThrowIfCancellationRequested();
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(15));
		using Process process = new()
		{
			StartInfo = new(ResolveExecutable(executable), arguments)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				StandardOutputEncoding = Encoding.UTF8,
				RedirectStandardError = true
			}
		};
		try
		{
			process.Start();
			process.StandardInput.Close();
			using var stop = timeout.Token.Register(() =>
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
				{
					// The CLI can exit concurrently with cancellation.
				}
			});
			var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
			var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
			await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			return process.ExitCode == 0 ? await output.ConfigureAwait(false) : null;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return null;
		}
		catch (Exception ex) when (ex is IOException or Win32Exception)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return null;
		}
	}
}
