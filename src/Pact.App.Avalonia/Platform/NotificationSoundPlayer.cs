namespace Pact.App.Avalonia.Platform;

/// <summary>Lets one notification sound finish and coalesces requests that arrive while it plays.</summary>
internal sealed class NotificationSoundPlayer(Func<string, Task> play)
{
	private int _playing;

	internal async Task PlayAsync(string path)
	{
		if (Interlocked.CompareExchange(ref _playing, 1, 0) != 0)
		{
			return;
		}

		try
		{
			await play(path).ConfigureAwait(false);
		}
		finally
		{
			Volatile.Write(ref _playing, 0);
		}
	}
}
