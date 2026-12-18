using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Pact.Core.Agents;
using Pact.Infrastructure.Diagnostics;

namespace Pact.Infrastructure.Sessions;

internal static partial class LiveConversation
{
	internal static Guid Find(AgentKind kind, string home, int processId)
	{
		var processes = new ProcessTreeSnapshotReader().Read(processId).ProcessorTimes.Keys.ToHashSet();
		processes.Add(processId);
		var matches = kind switch
		{
			AgentKind.Claude => ClaudeSessions(home, processes),
			AgentKind.Codex => LockedSessions(home, processes, "thread-writer-locks").Where(id => IsUserThread(home, id)),
			AgentKind.Agy => LockedSessions(home, processes, "presence"),
			_ => throw new InvalidOperationException("Unsupported conversation profile.")
		};
		var ids = matches.Distinct().Take(2).ToArray();
		return ids.Length == 1
			? ids[0]
			: throw new InvalidOperationException("Cannot identify a unique live conversation. Finish the current turn or exit the agent and retry.");
	}

	private static IEnumerable<Guid> ClaudeSessions(string home, HashSet<int> processes)
	{
		foreach (var pid in processes)
		{
			var path = Path.Combine(home, "sessions", $"{pid}.json");
			if (!File.Exists(path))
			{
				continue;
			}

			using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var entry = JsonDocument.Parse(file);
			if (entry.RootElement.TryGetProperty("sessionId", out var value) && value.TryGetGuid(out var id))
			{
				yield return id;
			}
		}
	}

	private static IEnumerable<Guid> LockedSessions(string home, HashSet<int> processes, string directory)
	{
		var folder = Path.Combine(home, directory);
		if (!Directory.Exists(folder))
		{
			yield break;
		}
		foreach (var path in Directory.EnumerateFiles(folder, "*.lock"))
		{
			if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)
				&& HasWriter(path, processes))
			{
				yield return id;
			}
		}
	}

	// With automatic approvals the CLI also holds a writer lock for its guardian.
	// That thread may have no rollout yet, or its source may be a subagent object.
	private static bool IsUserThread(string home, Guid id)
	{
		var path = ConversationTransfer.FindCodexLog(home, id);
		if (path is null)
		{
			return false;
		}

		using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using StreamReader reader = new(file);
		using var meta = JsonDocument.Parse(reader.ReadLine() ?? "{}");
		return meta.RootElement.TryGetProperty("payload", out var payload)
			&& payload.TryGetProperty("source", out var source)
			&& source.ValueKind == JsonValueKind.String && source.GetString() == "cli";
	}

	// Windows FileProcessIdsUsingFileInformation returns a count followed by pointer-sized PIDs.
	// Only a holder from this terminal's process tree can identify the conversation.
	private static unsafe bool HasWriter(string path, HashSet<int> processes)
	{
		try
		{
			using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			const int capacity = 32;
			nint* buffer = stackalloc nint[capacity];
			nint* status = stackalloc nint[2];
			if (NtQueryInformationFile(file, status, buffer, (uint)(capacity * sizeof(nint)), 47) == 0)
			{
				var count = *(uint*)buffer;
				for (var index = 1; index <= count && index < capacity; index++)
				{
					if (processes.Contains((int)buffer[index]))
					{
						return true;
					}
				}
			}
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
			|| (ex is UnauthorizedAccessException or IOException && !File.Exists(path)))
		{
			// A different thread closed while we enumerated the directory.
		}

		return false;
	}

	[LibraryImport("ntdll.dll")]
	private static unsafe partial int NtQueryInformationFile(SafeFileHandle file, nint* status, nint* buffer, uint length, int informationClass);
}
